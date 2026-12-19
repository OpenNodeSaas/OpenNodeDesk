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

    public async Task<int?> ProbeSingleAsync(string host, int port, int timeoutMs = DefaultTimeoutMs, CancellationToken cancellationToken = default, int retryCount = 0)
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
                if (completedTask != delayTask)
                {
                    // Await connectTask to throw if connection failed
                    await connectTask.ConfigureAwait(false);
                    stopwatch.Stop();
                    return (int)stopwatch.ElapsedMilliseconds;
                }
                timedOut = true;
            }
            catch
            {
                // 连接被拒绝/主机不可达等确定性失败直接判离线；重试只用于超时场景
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
                var latency = await ProbeSingleAsync(asset.Host, asset.Port, timeoutMs, cancellationToken, retryCount).ConfigureAwait(false);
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
