using System.Net;
using System.Net.Sockets;
using Invest.Web.Infrastructure.MarketData.Intraday;
using Microsoft.Extensions.Logging.Abstractions;

namespace Invest.Web.Tests;

/// <summary>
/// 2026-12-18 GitHub runner 實測：mis.twse.com.tw 的 TTL 只有 29 秒，系統解析器常回「Name or service not known」。
/// 小批次並行之後每輪要開更多連線，DNS 一失敗就讓整批白白重試，所以 MIS 連線自己快取並備援。
/// </summary>
public class MisAddressCacheTests
{
    private static readonly IPAddress First = IPAddress.Parse("122.147.34.179");
    private static readonly IPAddress Second = IPAddress.Parse("117.56.218.179");

    [Fact]
    public async Task 從沒解析成功過時MIS主機用已知位址()
    {
        var cache = NewCache((_, _) => throw new SocketException((int)SocketError.HostNotFound), new ManualTime());

        var addresses = await cache.ResolveAsync("mis.twse.com.tw", CancellationToken.None);

        Assert.Equal(
            MisAddressCache.KnownMisAddresses.Order(AddressComparer.Instance),
            addresses.Order(AddressComparer.Instance));
    }

    [Fact]
    public async Task 新鮮的結果不再重查_過期後查不到就沿用舊位址()
    {
        var time = new ManualTime();
        var calls = 0;
        var fail = false;
        var cache = NewCache((_, _) =>
        {
            calls++;
            return fail
                ? throw new SocketException((int)SocketError.TryAgain)
                : Task.FromResult(new[] { calls == 1 ? First : Second });
        }, time);

        Assert.Equal([First], await cache.ResolveAsync("mis.twse.com.tw", CancellationToken.None));
        await cache.ResolveAsync("mis.twse.com.tw", CancellationToken.None);
        Assert.Equal(1, calls);

        // 過期後重查，新舊位址都記著，用來分散連線。
        time.Advance(MisAddressCache.FreshFor + TimeSpan.FromSeconds(1));
        var merged = await cache.ResolveAsync("mis.twse.com.tw", CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Equal(new[] { First, Second }.Order(AddressComparer.Instance), merged.Order(AddressComparer.Instance));

        // 再過期而且查不到：沿用上次的位址，不丟例外。
        time.Advance(MisAddressCache.FreshFor + TimeSpan.FromSeconds(1));
        fail = true;
        var stale = await cache.ResolveAsync("mis.twse.com.tw", CancellationToken.None);
        Assert.Equal(3, calls);
        Assert.Equal(new[] { First, Second }.Order(AddressComparer.Instance), stale.Order(AddressComparer.Instance));
    }

    [Fact]
    public async Task 每次回傳的順序輪替讓新連線分散到各個位址()
    {
        var cache = NewCache((_, _) => throw new SocketException((int)SocketError.HostNotFound), new ManualTime());

        var firstChoices = new HashSet<IPAddress>();
        for (var i = 0; i < MisAddressCache.KnownMisAddresses.Length; i++)
        {
            firstChoices.Add((await cache.ResolveAsync("mis.twse.com.tw", CancellationToken.None))[0]);
        }

        Assert.Equal(MisAddressCache.KnownMisAddresses.Length, firstChoices.Count);
    }

    [Fact]
    public async Task 其他主機查不到又沒有舊位址時照實失敗()
    {
        var cache = NewCache((_, _) => throw new SocketException((int)SocketError.HostNotFound), new ManualTime());

        await Assert.ThrowsAsync<HttpRequestException>(
            () => cache.ResolveAsync("example.invalid", CancellationToken.None));
    }

    private static MisAddressCache NewCache(
        Func<string, CancellationToken, Task<IPAddress[]>> lookup,
        TimeProvider time)
        => new(lookup, time, NullLogger.Instance);

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class AddressComparer : IComparer<IPAddress>
    {
        public static readonly AddressComparer Instance = new();

        public int Compare(IPAddress? x, IPAddress? y)
            => string.CompareOrdinal(x?.ToString(), y?.ToString());
    }
}
