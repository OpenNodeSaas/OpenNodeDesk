using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using OpenNodeDesk.Models;

namespace OpenNodeDesk.Services;

public enum RdpLaunchDecision
{
    Allow,
    TooSoon,
    Confirm
}

public static class RdpLauncher
{
    private static readonly char[] DangerousChars = ['\r', '\n'];

    // 防止短时间内反复拉起 mstsc 提交认证：失败登录会在目标机记 4625/Schannel 异常，可能触发 IP 封禁
    private const int RepeatDedupSeconds = 15;
    private const int RepeatWindowMinutes = 5;
    private const int ConfirmFromCount = 3;

    private static readonly object LaunchHistoryLock = new();
    private static readonly Dictionary<string, List<DateTime>> LaunchHistory = new(StringComparer.OrdinalIgnoreCase);

    public static RdpLaunchDecision CheckLaunch(ServerAsset asset, DateTime? now = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var key = BuildHistoryKey(asset);
        var current = now ?? DateTime.UtcNow;
        lock (LaunchHistoryLock)
        {
            if (!LaunchHistory.TryGetValue(key, out var times))
            {
                return RdpLaunchDecision.Allow;
            }
            times.RemoveAll(t => current - t > TimeSpan.FromMinutes(RepeatWindowMinutes));
            if (times.Count == 0)
            {
                return RdpLaunchDecision.Allow;
            }
            if (current - times[^1] < TimeSpan.FromSeconds(RepeatDedupSeconds))
            {
                return RdpLaunchDecision.TooSoon;
            }
            return times.Count + 1 >= ConfirmFromCount ? RdpLaunchDecision.Confirm : RdpLaunchDecision.Allow;
        }
    }

    public static void RecordLaunch(ServerAsset asset, DateTime? now = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var key = BuildHistoryKey(asset);
        var current = now ?? DateTime.UtcNow;
        lock (LaunchHistoryLock)
        {
            if (!LaunchHistory.TryGetValue(key, out var times))
            {
                times = [];
                LaunchHistory[key] = times;
            }
            times.Add(current);
        }
    }

    private static string BuildHistoryKey(ServerAsset asset)
    {
        int port = asset.Port > 0 ? asset.Port : 3389;
        return $"{asset.Host}:{port}";
    }

    public static string SanitizeRdpValue(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return "";
        }

        if (input.IndexOfAny(DangerousChars) >= 0)
        {
            throw new ArgumentException("RDP configuration injection detected: CR/LF characters are not allowed in RDP parameters.", nameof(input));
        }

        return input;
    }

    /// <summary>把明文密码转成 mstsc 能识别的 DPAPI 密文（password 51:b 字段）。</summary>
    private static string ProtectForRdp(string password)
    {
        var bytes = ProtectedData.Protect(Encoding.Unicode.GetBytes(password), null, DataProtectionScope.CurrentUser);
        return Convert.ToHexString(bytes);
    }

    public static string GenerateRdpContent(ServerAsset asset, ConnectionTemplate? template = null, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(asset);

        // Merge configuration: asset takes precedence or fallback to template/defaults
        string host = SanitizeRdpValue(asset.Host);
        int port = asset.Port > 0 ? asset.Port : (template?.Port > 0 ? template.Port : 3389);
        string username = SanitizeRdpValue(!string.IsNullOrEmpty(asset.Username) ? asset.Username : (template?.Username ?? ""));
        
        int width = asset.RdpWidth ?? template?.RdpWidth ?? 1600;
        int height = asset.RdpHeight ?? template?.RdpHeight ?? 900;
        int colorDepth = asset.RdpColorDepth ?? template?.RdpColorDepth ?? 32;

        bool redirectDrives = asset.RedirectDrives ?? template?.RedirectDrives ?? false;
        bool redirectAudio = asset.RedirectAudio ?? template?.RedirectAudio ?? true;
        bool redirectClipboard = asset.RedirectClipboard ?? template?.RedirectClipboard ?? true;

        // screen mode id: 1 for windowed, 2 for full screen. Default 1 (windowed with width/height)
        int screenModeId = 1;

        // audiomode: 0 = bring to this computer, 1 = leave at remote computer, 2 = do not play
        int audioModeInt = redirectAudio ? 0 : 2;
        // redirectclipboard: i:1 enabled, i:0 disabled
        int redirectClipboardInt = redirectClipboard ? 1 : 0;

        var sb = new StringBuilder();
        sb.AppendLine($"full address:s:{host}:{port}");
        sb.AppendLine($"server port:i:{port}");
        if (!string.IsNullOrEmpty(username))
        {
            sb.AppendLine($"username:s:{username}");
        }
        sb.AppendLine($"screen mode id:i:{screenModeId}");
        sb.AppendLine($"desktopwidth:i:{width}");
        sb.AppendLine($"desktopheight:i:{height}");
        sb.AppendLine($"session bpp:i:{colorDepth}");
        // 允许 mstsc 断线后自动重连：客户端到部分目标的链路（VPN/中继）偶发 TLS 握手失败，
        // 关闭自动重连会把一次可自愈的瞬时失败变成「会话已结束」弹窗；networkautodetect 恢复默认以配合自动重连，仅关闭带宽探测降低持续访问
        sb.AppendLine("autoreconnection enabled:i:1");
        sb.AppendLine("networkautodetect:i:1");
        sb.AppendLine("bandwidthautodetect:i:0");

        // 设备重定向：显式输出所有相关键，避免 mstsc 用默认值覆盖
        sb.AppendLine($"redirectclipboard:i:{redirectClipboardInt}");
        if (redirectDrives)
        {
            sb.AppendLine("drivestoredirect:s:*");
        }
        // 其他设备默认不重定向，显式写出防止 mstsc 沿用上次连接的缓存
        sb.AppendLine("redirectcomports:i:0");
        sb.AppendLine("redirectprinters:i:0");
        sb.AppendLine("redirectsmartcards:i:0");
        sb.AppendLine("redirectposdevices:i:0");

        sb.AppendLine($"audiomode:i:{audioModeInt}");
        sb.AppendLine("audiocapturemode:i:0");
        // 有记住的密码时直接写入 .rdp 并关闭凭据提示，实现免输入登录
        if (!string.IsNullOrEmpty(password))
        {
            sb.AppendLine($"password 51:b:{ProtectForRdp(password)}");
            sb.AppendLine("prompt for credentials:i:0");
        }
        else
        {
            sb.AppendLine("prompt for credentials:i:1");
        }

        // Ensure gateway if present in template
        if (template != null && !string.IsNullOrEmpty(template.RdpGateway))
        {
            string gateway = SanitizeRdpValue(template.RdpGateway);
            sb.AppendLine($"gatewayhostname:s:{gateway}");
            sb.AppendLine("gatewayusagemethod:i:1");
            sb.AppendLine("gatewaycredentialssource:i:4");
        }

        return sb.ToString();
    }

    /// <summary>mstsc 窗口标题取自 .rdp 文件名，这里生成「资产名称 (主机地址).rdp」。</summary>
    private static string BuildRdpFileName(ServerAsset asset)
    {
        var name = StripInvalidFileNameChars(asset.Name);
        var host = StripInvalidFileNameChars(asset.Host);
        var label = name.Length == 0 || name == host ? host : $"{name} ({host})";
        return $"{label}.rdp";
    }

    private static string StripInvalidFileNameChars(string input)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
        {
            if (Array.IndexOf(invalid, ch) < 0) sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string CreateTempRdpFile(ServerAsset asset, ConnectionTemplate? template = null, string? password = null)
    {
        var content = GenerateRdpContent(asset, template, password);
        // 每次连接使用独立子目录：文件名保持可读，同时不覆盖上一次可能仍被 mstsc 占用的文件
        var dir = Path.Combine(Path.GetTempPath(), "OpenNodeDesk", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var tempFilePath = Path.Combine(dir, BuildRdpFileName(asset));
        // mstsc 原生以 UTF-16LE（含 BOM）读写 .rdp，用 UTF-8 会导致中文主机名在标题栏乱码
        File.WriteAllText(tempFilePath, content, Encoding.Unicode);
        return tempFilePath;
    }

    /// <summary>
    /// 清理 %TEMP%\OpenNodeDesk 下历史残留的临时 .rdp 目录/文件。
    /// 只删除超过保留期的旧条目，避免影响仍在运行的 mstsc；每次连接都会新建 GUID 子目录，旧条目不会再被使用。
    /// </summary>
    public static int CleanupTempRdpFiles(string? rootDirectory = null, TimeSpan? maxAge = null)
    {
        var root = rootDirectory ?? Path.Combine(Path.GetTempPath(), "OpenNodeDesk");
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(24));
        var removed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            try
            {
                var isDirectory = Directory.Exists(entry);
                var lastWrite = isDirectory ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                if (lastWrite > cutoff)
                {
                    continue;
                }

                if (isDirectory)
                {
                    Directory.Delete(entry, recursive: true);
                }
                else
                {
                    File.Delete(entry);
                }
                removed++;
            }
            catch
            {
                // 条目可能仍被 mstsc 占用或无权限，跳过即可
            }
        }
        return removed;
    }

    public static Process? Launch(ServerAsset asset, out string tempFilePath, ConnectionTemplate? template = null, string? password = null)
    {
        tempFilePath = CreateTempRdpFile(asset, template, password);
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "mstsc.exe",
                ArgumentList = { tempFilePath },
                UseShellExecute = true
            };

            var process = Process.Start(startInfo);
            return process;
        }
        catch
        {
            try { Directory.Delete(Path.GetDirectoryName(tempFilePath)!, true); } catch { }
            throw;
        }
    }
}
