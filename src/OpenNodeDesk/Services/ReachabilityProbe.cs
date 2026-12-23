using System.Net.Sockets;
using System.Diagnostics;
using OpenNodeDesk.Models;

namespace OpenNodeDesk.Services;

public sealed class ReachabilityProbe
{
    /// <summary>周期探测的最小间隔（分钟，10 分钟 = 600 秒）：过于频繁会被目标网络拉黑。</summary>
    public const int MinIntervalMinutes = 10;

    /// <summary>
    /// 探测失败（仅超时）后的重试等待时间（毫秒）。
    /// 与 RDP 登录失败重试的 2–3 秒特征错开，便于在目标机日志中区分探测与登录。
    /// </summary>
    public const int RetryDelayMs = 5000;

    /// <summary>
    /// 单次连接超时（毫秒）。经网络层端口转发/中继的慢链路，TCP 握手可能要数秒，
    /// 3 秒会把这些实际可用的服务器误判为离线，故放宽到 8 秒。
    /// </summary>
    public const int DefaultTimeoutMs = 8000;

    private Timer? _probeTimer;
    private readonly SemaphoreSlim _batchSemaphore;
    public event EventHandler<List<ServerAsset>>? ProbeCompleted;

    public ReachabilityProbe(int maxConcurrency = 10)
    {
        _batchSemaphore = new SemaphoreSlim(maxConcurrency > 0 ? maxConcurrency : 10);
    }

    /// <summary>
    /// 与 mstsc 首个数据包完全一致的 X.224 连接请求（带 RDP 协商请求，声明 SSL/HYBRID/HYBRID_EX）。
    /// 用它探测，流量外观就是正常 RDP 客户端建连握手；
    /// 而「只连上端口就断」的裸 TCP 连接会被安全组/IPS 判为端口扫描或 RDP 爆破探测，从而拉黑来源 IP。
    /// </summary>
    private static readonly byte[] RdpX224ConnectionRequest =
    [
        0x03, 0x00, 0x00, 0x13,                         // TPKT：version 3，包总长 19
        0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00,       // X.224 CR：LI=14，CDT=0xE0
        0x01, 0x00, 0x08, 0x00, 0x0B, 0x00, 0x00, 0x00  // RDP 协商请求：type=1，请求协议 0x0B
    ];

    /// <summary>RDP 探测收尾用的 X.224 断开请求，模拟正常客户端的优雅断开。</summary>
    private static readonly byte[] RdpX224DisconnectRequest =
    [
        0x03, 0x00, 0x00, 0x0B,                         // TPKT：包总长 11
        0x06, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00        // X.224 DR：LI=6，CDT=0x80
    ];

    public async Task<int?> ProbeSingleAsync(string host, int port, string? protocol, int timeoutMs = DefaultTimeoutMs, CancellationToken cancellationToken = default, int retryCount = 0)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0 || port > 65535)
        {
            return null;
        }

        for (var attempt = 0; ; attempt++)
        {
            var stopwatch = Stopwatch.StartNew();
            var timedOut = false;
            try
            {
                using var tcpClient = new TcpClient();
                var connectTask = tcpClient.ConnectAsync(host, port);
                var delayTask = Task.Delay(timeoutMs, cancellationToken);

                var completedTask = await Task.WhenAny(connectTask, delayTask).ConfigureAwait(false);
                if (completedTask == delayTask)
                {
                    timedOut = true;
                }
                else
                {
                    // Await connectTask to throw if connection failed
                    await connectTask.ConfigureAwait(false);
                    stopwatch.Stop();

                    // TCP 已连通后继续做协议级握手校验：确认对端确实是对应服务，
                    // 同时让探测流量与真实客户端一致，避免被判为扫描探测。
                    return await VerifyProtocolAsync(tcpClient, protocol, timeoutMs, cancellationToken).ConfigureAwait(false)
                        ? (int)stopwatch.ElapsedMilliseconds
                        : null;
                }
            }
            catch
            {
                // 连接被拒绝/主机不可达/协议不符等确定性失败直接判离线；重试只用于超时场景
                return null;
            }

            if (!timedOut || attempt >= retryCount)
            {
                return null;
            }

            try
            {
                await Task.Delay(RetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 按协议确认对端是目标服务，而非仅端口开着：
    /// rdp → 发 X.224 协商请求并校验连接确认；ssh → 校验标识串；vnc → 校验 RFB 版本串；其它协议 → 连通即可。
    /// </summary>
    private static async Task<bool> VerifyProtocolAsync(TcpClient tcpClient, string? protocol, int timeoutMs, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        var token = timeoutCts.Token;
        var stream = tcpClient.GetStream();

        switch ((protocol ?? "").Trim().ToLowerInvariant())
        {
            case "rdp":
            {
                await stream.WriteAsync(RdpX224ConnectionRequest, token).ConfigureAwait(false);
                var buffer = new byte[64];
                var read = await ReadAtLeastAsync(stream, buffer, 11, token).ConfigureAwait(false);
                // 期望 X.224 连接确认：TPKT=0x03，CDT=0xD0（位于偏移 5）
                var confirmed = read >= 11 && buffer[0] == 0x03 && buffer[5] == 0xD0;
                if (confirmed)
                {
                    try
                    {
                        await stream.WriteAsync(RdpX224DisconnectRequest, token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 断开包尽力而为，发送失败不影响可达判定
                    }
                }
                return confirmed;
            }
            case "ssh":
            {
                var buffer = new byte[64];
                var read = await ReadAtLeastAsync(stream, buffer, 4, token).ConfigureAwait(false);
                return read >= 4 && buffer[0] == (byte)'S' && buffer[1] == (byte)'S'
                    && buffer[2] == (byte)'H' && buffer[3] == (byte)'-';
            }
            case "vnc":
            {
                var buffer = new byte[64];
                var read = await ReadAtLeastAsync(stream, buffer, 4, token).ConfigureAwait(false);
                return read >= 4 && buffer[0] == (byte)'R' && buffer[1] == (byte)'F' && buffer[2] == (byte)'B';
            }
            default:
                return true;
        }
    }

    /// <summary>从流中至少读取 minBytes 个字节；对端提前关闭时返回实际读到的字节数。</summary>
    private static async Task<int> ReadAtLeastAsync(NetworkStream stream, byte[] buffer, int minBytes, CancellationToken token)
    {
        var total = 0;
        while (total < minBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }

    public async Task<Dictionary<Guid, int?>> ProbeBatchAsync(IEnumerable<ServerAsset> assets, int timeoutMs = DefaultTimeoutMs, CancellationToken cancellationToken = default, int retryCount = 0)
    {
        var results = new Dictionary<Guid, int?>();
        var assetList = assets?.ToList() ?? [];
        if (assetList.Count == 0)
        {
            return results;
        }

        var tasks = assetList.Select(async asset =>
        {
            await _batchSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var latency = await ProbeSingleAsync(asset.Host, asset.Port, asset.Protocol, timeoutMs, cancellationToken, retryCount).ConfigureAwait(false);
                lock (results)
                {
                    results[asset.Id] = latency;
                }
            }
            finally
            {
                _batchSemaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    public void StartPeriodicProbe(int intervalMinutes, IEnumerable<ServerAsset> assets, AssetStore? assetStore = null, int timeoutMs = DefaultTimeoutMs)
    {
        StopPeriodicProbe();

        if (intervalMinutes < MinIntervalMinutes)
        {
            return;
        }

        var assetList = assets?.ToList() ?? [];
        if (assetList.Count == 0)
        {
            return;
        }

        var intervalTimeSpan = TimeSpan.FromMinutes(intervalMinutes);
        _probeTimer = new Timer(async _ =>
        {
            try
            {
                var results = await ProbeBatchAsync(assetList, timeoutMs, retryCount: 1).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;
                
                var updatedAssets = new List<ServerAsset>();
                foreach (var asset in assetList)
                {
                    if (results.TryGetValue(asset.Id, out var latency))
                    {
                        var updated = asset with
                        {
                            LastProbeAt = now,
                            LastProbeReachable = latency.HasValue
                        };
                        updatedAssets.Add(updated);
                    }
                    else
                    {
                        updatedAssets.Add(asset);
                    }
                }

                if (assetStore != null)
                {
                    try
                    {
                        var storeData = assetStore.Load();
                        // Update existing assets matching IDs
                        var updatedDict = updatedAssets.ToDictionary(a => a.Id);
                        var newAssetList = storeData.Assets.Select(a => updatedDict.TryGetValue(a.Id, out var up) ? up : a).ToList();
                        
                        // Also handle case where storeData might have assets not in the periodic probe list
                        assetStore.Save(storeData with { Assets = newAssetList });
                    }
                    catch
                    {
                        // Ignore persistence errors during background check
                    }
                }

                ProbeCompleted?.Invoke(this, updatedAssets);
            }
            catch
            {
                // Suppress background exceptions
            }
        }, null, intervalTimeSpan, intervalTimeSpan);
    }

    public void StopPeriodicProbe()
    {
        _probeTimer?.Dispose();
        _probeTimer = null;
    }
}
