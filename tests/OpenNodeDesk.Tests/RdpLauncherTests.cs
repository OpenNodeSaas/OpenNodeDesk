using System;
using System.IO;
using System.Text;
using OpenNodeDesk.Models;
using OpenNodeDesk.Services;
using Xunit;

namespace OpenNodeDesk.Tests;

public class RdpLauncherTests
{
    private static ServerAsset SampleAsset(string host = "10.0.0.1") => new()
    {
        Name = "srv-a",
        Host = host,
        Port = 3389,
        Username = "admin",
        Protocol = "rdp"
    };

    [Fact]
    public void RedirectDrives_Enabled_WritesDriveStoreRedirectAll()
    {
        var asset = SampleAsset() with { RedirectDrives = true };

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.Contains("drivestoredirect:s:*", content);
    }

    [Fact]
    public void RedirectDrives_Disabled_OmitsKey()
    {
        var asset = SampleAsset() with { RedirectDrives = false };

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.DoesNotContain("drivestoredirect", content);
    }

    [Fact]
    public void RedirectAudio_Enabled_UsesAudioModeZero()
    {
        var asset = SampleAsset() with { RedirectAudio = true };

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.Contains("audiomode:i:0", content);
    }

    [Fact]
    public void RedirectAudio_Disabled_UsesAudioModeTwo()
    {
        var asset = SampleAsset() with { RedirectAudio = false };

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.Contains("audiomode:i:2", content);
    }

    [Fact]
    public void RedirectClipboard_Enabled_UsesOne()
    {
        var asset = SampleAsset() with { RedirectClipboard = true };

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.Contains("redirectclipboard:i:1", content);
    }

    [Fact]
    public void RedirectClipboard_Disabled_UsesZero()
    {
        var asset = SampleAsset() with { RedirectClipboard = false };

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.Contains("redirectclipboard:i:0", content);
    }

    [Fact]
    public void TempRdpFile_WrittenAsUtf16Le_WithBom()
    {
        var asset = SampleAsset();
        var path = RdpLauncher.CreateTempRdpFile(asset);
        try
        {
            var bytes = File.ReadAllBytes(path);

            Assert.True(bytes.Length >= 2);
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xFE, bytes[1]);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void TempRdpFile_NamedAfterAssetNameAndHost_WithInvalidCharsStripped()
    {
        var asset = SampleAsset("10.0.0.9") with { Name = "测试:服务器/1" };
        var path = RdpLauncher.CreateTempRdpFile(asset);
        try
        {
            Assert.Equal("测试服务器1 (10.0.0.9).rdp", Path.GetFileName(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void TempRdpFile_ChineseHost_PreservedAfterReRead()
    {
        const string host = "中文服务器.example.com";
        var asset = SampleAsset(host) with { Port = 3389 };
        var path = RdpLauncher.CreateTempRdpFile(asset);
        try
        {
            var content = File.ReadAllText(path, Encoding.Unicode);

            Assert.Contains($"full address:s:{host}:3389", content);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void RedirectClipboard_UnsetAndNoTemplate_DefaultsToOne()
    {
        var asset = SampleAsset();

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.Contains("redirectclipboard:i:1", content);
    }

    [Fact]
    public void RedirectClipboard_UnsetButTemplateEnabled_UsesTemplateValue()
    {
        var asset = SampleAsset();
        var template = new ConnectionTemplate { RedirectClipboard = true };

        var content = RdpLauncher.GenerateRdpContent(asset, template);

        Assert.Contains("redirectclipboard:i:1", content);
    }

    [Fact]
    public void RedirectClipboard_AssetDisabledOverridesEnabledTemplate()
    {
        var asset = SampleAsset() with { RedirectClipboard = false };
        var template = new ConnectionTemplate { RedirectClipboard = true };

        var content = RdpLauncher.GenerateRdpContent(asset, template);

        Assert.Contains("redirectclipboard:i:0", content);
    }

    [Fact]
    public void RedirectClipboard_AssetEnabledOverridesDisabledTemplate()
    {
        var asset = SampleAsset() with { RedirectClipboard = true };
        var template = new ConnectionTemplate { RedirectClipboard = false };

        var content = RdpLauncher.GenerateRdpContent(asset, template);

        Assert.Contains("redirectclipboard:i:1", content);
    }

    [Fact]
    public void RedirectDrives_UnsetAndNoTemplate_OmitsKey()
    {
        var asset = SampleAsset();

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.DoesNotContain("drivestoredirect", content);
    }

    [Fact]
    public void RedirectAudio_UnsetAndNoTemplate_DefaultsToEnabled()
    {
        var asset = SampleAsset();

        var content = RdpLauncher.GenerateRdpContent(asset);

        Assert.Contains("audiomode:i:0", content);
    }

    [Fact]
    public void LaunchGate_WithinDedupWindow_ReturnsTooSoon()
    {
        var asset = SampleAsset("10.10.0.1");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(RdpLaunchDecision.Allow, RdpLauncher.CheckLaunch(asset, t0));
        RdpLauncher.RecordLaunch(asset, t0);

        Assert.Equal(RdpLaunchDecision.TooSoon, RdpLauncher.CheckLaunch(asset, t0.AddSeconds(5)));
        Assert.Equal(RdpLaunchDecision.Allow, RdpLauncher.CheckLaunch(asset, t0.AddSeconds(20)));
    }

    [Fact]
    public void LaunchGate_ThirdLaunchInWindow_ReturnsConfirm()
    {
        var asset = SampleAsset("10.10.0.2");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        RdpLauncher.RecordLaunch(asset, t0);
        RdpLauncher.RecordLaunch(asset, t0.AddMinutes(1));

        Assert.Equal(RdpLaunchDecision.Confirm, RdpLauncher.CheckLaunch(asset, t0.AddMinutes(2)));
    }

    [Fact]
    public void LaunchGate_HistoryExpiresAfterWindow()
    {
        var asset = SampleAsset("10.10.0.3");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        RdpLauncher.RecordLaunch(asset, t0);
        RdpLauncher.RecordLaunch(asset, t0.AddMinutes(1));

        Assert.Equal(RdpLaunchDecision.Allow, RdpLauncher.CheckLaunch(asset, t0.AddMinutes(6)));
    }

    [Fact]
    public void GenerateRdpContent_DisablesAutoReconnectAndNetworkAutodetect()
    {
        var content = RdpLauncher.GenerateRdpContent(SampleAsset());

        Assert.Contains("autoreconnection enabled:i:0", content);
        Assert.Contains("networkautodetect:i:0", content);
        Assert.Contains("bandwidthautodetect:i:0", content);
    }

    [Fact]
    public void CleanupTempRdpFiles_RemovesStaleEntries_KeepsRecent()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenNodeDeskTests", Guid.NewGuid().ToString("N"));
        try
        {
            var oldDir = Path.Combine(root, "old");
            Directory.CreateDirectory(oldDir);
            File.WriteAllText(Path.Combine(oldDir, "a.rdp"), "x");
            Directory.SetLastWriteTimeUtc(oldDir, DateTime.UtcNow.AddDays(-3));

            var recentDir = Path.Combine(root, "recent");
            Directory.CreateDirectory(recentDir);
            File.WriteAllText(Path.Combine(recentDir, "b.rdp"), "x");

            var oldFile = Path.Combine(root, "legacy.rdp");
            File.WriteAllText(oldFile, "x");
            File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-3));

            var removed = RdpLauncher.CleanupTempRdpFiles(root, TimeSpan.FromHours(24));

            Assert.Equal(2, removed);
            Assert.False(Directory.Exists(oldDir));
            Assert.False(File.Exists(oldFile));
            Assert.True(Directory.Exists(recentDir));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
