using System.Net;
using System.Net.Sockets;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// MIS 專用的連線建立方式：自己快取 DNS 結果，查不到時沿用上次的位址或已知位址。
///
/// <para>
/// 2026-12-18 GitHub runner 實測：<c>mis.twse.com.tw</c> 的 A 記錄 TTL 只有 29 秒、一次只回一個 IP
/// （先後看到 122.147.34.179、117.56.218.179、163.29.17.179、61.57.47.179、210.65.84.179），
/// runner 的系統解析器常回「Name or service not known」，同時查四次曾經四次全失敗。
/// 12/17 一個交易日的收集日誌有 39 次這種錯誤，每次都讓一批報價白白重試。
/// 改成小批次並行後，每輪要開更多連線、查更多次 DNS，所以由這裡統一快取。
/// </para>
/// </summary>
public static class MisConnectionFactory
{
    internal const string MisHost = "mis.twse.com.tw";

    /// <summary>單一位址的 TCP 連線上限；連不上就換下一個位址，不讓一個不通的 IP 吃掉整次請求的時間。</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public static SocketsHttpHandler CreatePrimaryHandler(IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MisConnectionFactory));
        var cache = new MisAddressCache(
            (host, cancellationToken) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken),
            TimeProvider.System,
            logger);

        return new SocketsHttpHandler
        {
            // 一輪約兩分鐘；預設閒置一分鐘就關，下一輪又要重新查 DNS、重新握手。
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            ConnectCallback = (context, cancellationToken) =>
                ConnectAsync(cache, context.DnsEndPoint, logger, cancellationToken)
        };
    }

    private static async ValueTask<Stream> ConnectAsync(
        MisAddressCache cache,
        DnsEndPoint endPoint,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var addresses = await cache.ResolveAsync(endPoint.Host, cancellationToken);
        Exception? lastError = null;

        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);

            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endPoint.Port), timeout.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && exception is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                lastError = exception;
                logger.LogWarning("MIS 位址 {Address} 連線失敗（{Message}），改試下一個位址。", address, exception.Message);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException($"{endPoint.Host} 的 {addresses.Length} 個位址都連不上。", lastError);
    }
}

/// <summary>
/// DNS 結果快取。新鮮的結果直接用、不再查；過期才查，查不到就沿用舊結果，
/// 連一次都沒查到過的 MIS 主機則用已知位址。每次回傳的順序輪替，讓新連線分散到各個位址。
/// </summary>
internal sealed class MisAddressCache(
    Func<string, CancellationToken, Task<IPAddress[]>> lookup,
    TimeProvider timeProvider,
    ILogger logger)
{
    /// <summary>MIS 的 TTL 是 29 秒，但位址很少變；5 分鐘內不重查，查不到時舊位址也還能用。</summary>
    internal static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);

    /// <summary>同一主機最多記幾個位址（每次 DNS 只回一個，累積起來才能分散連線）。</summary>
    private const int MaxRemembered = 8;

    /// <summary>2026-12-18 實際觀察到的 MIS 位址。只在從沒解析成功過時使用。</summary>
    internal static readonly IPAddress[] KnownMisAddresses =
    [
        IPAddress.Parse("122.147.34.179"),
        IPAddress.Parse("117.56.218.179"),
        IPAddress.Parse("163.29.17.179"),
        IPAddress.Parse("61.57.47.179"),
        IPAddress.Parse("210.65.84.179")
    ];

    private readonly Lock gate = new();
    private readonly Dictionary<string, (IPAddress[] Addresses, DateTimeOffset ResolvedAt)> entries =
        new(StringComparer.OrdinalIgnoreCase);
    private int rotation;

    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (entries.TryGetValue(host, out var entry)
                && timeProvider.GetUtcNow() - entry.ResolvedAt < FreshFor)
            {
                return Rotate(entry.Addresses);
            }
        }

        try
        {
            var resolved = (await lookup(host, cancellationToken))
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
                .ToArray();

            if (resolved.Length > 0)
            {
                lock (gate)
                {
                    var previous = entries.TryGetValue(host, out var old) ? old.Addresses : [];
                    var merged = resolved.Concat(previous).Distinct().Take(MaxRemembered).ToArray();
                    entries[host] = (merged, timeProvider.GetUtcNow());
                    return Rotate(merged);
                }
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is SocketException or OperationCanceledException or ArgumentException)
        {
            logger.LogWarning("解析 {Host} 失敗（{Message}），沿用先前的位址。", host, exception.Message);
        }

        lock (gate)
        {
            if (entries.TryGetValue(host, out var stale))
            {
                return Rotate(stale.Addresses);
            }
        }

        if (string.Equals(host, MisConnectionFactory.MisHost, StringComparison.OrdinalIgnoreCase))
        {
            return Rotate(KnownMisAddresses);
        }

        throw new HttpRequestException($"無法解析 {host}，也沒有先前的位址可用。");
    }

    private IPAddress[] Rotate(IPAddress[] addresses)
    {
        if (addresses.Length <= 1)
        {
            return addresses;
        }

        var start = (int)((uint)Interlocked.Increment(ref rotation) % (uint)addresses.Length);
        return [.. addresses[start..], .. addresses[..start]];
    }
}
