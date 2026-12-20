using System.Net;
using Invest.Web.Infrastructure.MarketData.Turnover;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Invest.Web.Tests;

/// <summary>
/// 2026-09-19 事故：手動在週六觸發收集，把週五收盤資料標成週六日期寫進 data 分支與
/// Storage。盤中收集在週末或假日直接略過，且完全不會呼叫 Yahoo screener 或任何寫入／發布動作
/// （用會丟例外的假依賴證明沒被呼叫到）；盤後收集則一律歸到最近一個已收盤的交易日。
/// </summary>
public sealed class MarketTurnoverCollectorTests
{
    [Fact]
    public async Task 交易日落在週六時略過不呼叫任何來源或寫入()
    {
        var collector = CreateCollector();
        // 2026-09-19 是週六（Asia/Tokyo、Asia/Seoul 皆同日）。
        var saturdayUtc = new DateTimeOffset(2026, 9, 19, 3, 0, 0, TimeSpan.Zero);

        var report = await collector.CollectAsync(["jp"], isFinal: false, now: saturdayUtc);

        Assert.Empty(report.Snapshots);
        Assert.Equal(["jp"], report.SkippedMarkets);
        Assert.Contains(report.Warnings, warning => warning.Contains("週末非交易日", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 交易日落在週日時略過()
    {
        var collector = CreateCollector();
        var sundayUtc = new DateTimeOffset(2026, 9, 20, 3, 0, 0, TimeSpan.Zero);

        var report = await collector.CollectAsync(["kr"], isFinal: false, now: sundayUtc);

        Assert.Empty(report.Snapshots);
        Assert.Equal(["kr"], report.SkippedMarkets);
    }

    [Fact]
    public async Task 日本國定假日略過且不呼叫來源()
    {
        var calls = 0;
        var collector = CreateCollector(() => calls++);
        // 2026-09-22 03:00 UTC = 東京 12:00；JPX 於 9/22 為國定假日休市。
        var holidayUtc = new DateTimeOffset(2026, 9, 22, 3, 0, 0, TimeSpan.Zero);

        var report = await collector.CollectAsync(["jp"], isFinal: false, now: holidayUtc);

        Assert.Empty(report.Snapshots);
        Assert.Equal(["jp"], report.SkippedMarkets);
        Assert.Equal(0, calls);
        Assert.Contains(report.Warnings, warning => warning.Contains("國定假日", StringComparison.Ordinal));
    }

    [Theory]
    // 2026-12-08 16:20 台北＝紐約 03:20：排程晚到，實際漏收的那一輪。
    [InlineData("us", "2026-12-08T08:20:00Z", "2026-12-07")]
    // 2026-12-12 週六：要補的是週五。
    [InlineData("us", "2026-12-12T12:21:00Z", "2026-12-11")]
    // 台北 10:30＝紐約 21:30，準時執行。
    [InlineData("us", "2026-12-18T02:30:00Z", "2026-12-17")]
    // 紐約盤中與剛收盤都還不能算當天完成。
    [InlineData("us", "2026-12-17T20:00:00Z", "2026-12-16")]
    [InlineData("us", "2026-12-17T21:10:00Z", "2026-12-16")]
    [InlineData("us", "2026-12-17T21:30:00Z", "2026-12-17")]
    // 感恩節隔天清晨：11/26 休市，最近完成的是 11/25。
    [InlineData("us", "2026-11-27T09:00:00Z", "2026-11-25")]
    // 台北 17:30 準時；台北隔天清晨晚到；週一開盤前屬於上週五。
    [InlineData("jp", "2026-12-16T09:30:00Z", "2026-12-16")]
    [InlineData("kr", "2026-12-15T19:49:00Z", "2026-12-15")]
    [InlineData("jp", "2026-12-20T22:00:00Z", "2026-12-18")]
    // 日本 9/21～9/23 連假。
    [InlineData("jp", "2026-09-22T09:30:00Z", "2026-09-18")]
    public void 盤後排行歸到最近一個已收盤的交易日(string market, string now, string expected)
        => Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            MarketTurnoverTradingDates.LatestCompleted(market, DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    private static MarketTurnoverCollector CreateCollector(Action? onRequest = null)
    {
        var yahooClient = new YahooScreenerMarketTurnoverClient(
            new ThrowingHttpClientFactory(onRequest),
            Options.Create(new YahooScreenerMarketDataOptions()),
            NullLogger<YahooScreenerMarketTurnoverClient>.Instance);
        var store = new MarketTurnoverStore(
            new FakeHostEnvironment(),
            NullLogger<MarketTurnoverStore>.Instance);
        var publisher = new MarketTurnoverSnapshotPublisher(
            new ConfigurationBuilder().Build(),
            new HttpClient(new ThrowingHandler()),
            NullLogger<MarketTurnoverSnapshotPublisher>.Instance);

        return new MarketTurnoverCollector(yahooClient, store, publisher, NullLogger<MarketTurnoverCollector>.Instance);
    }

    private sealed class ThrowingHttpClientFactory(Action? onRequest = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ThrowingHandler(onRequest));
    }

    private sealed class ThrowingHandler(Action? onRequest = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest?.Invoke();
            return Task.FromException<HttpResponseMessage>(
                new InvalidOperationException("非交易日略過時不應該發出任何 HTTP 請求。"));
        }
    }

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Invest.Web.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
