using System.Net;
using System.Text;
using Invest.Web.Domain.Stocks;
using Invest.Web.Infrastructure.MarketData.UsStocks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Invest.Web.Tests;

public sealed class YahooFinanceDailyQuoteClientTests
{
    [Fact]
    public async Task 每日行情會解析開高低收與成交量並估算成交值()
    {
        var client = new YahooFinanceDailyQuoteClient(
            new HttpClient(new CannedResponseHandler(HttpStatusCode.OK, """
                {"chart":{"result":[{
                    "meta":{"exchangeTimezoneName":"America/New_York"},
                    "timestamp":[1755518400],
                    "indicators":{"quote":[{
                        "open":[228.01],
                        "high":[230.50],
                        "low":[227.10],
                        "close":[229.35],
                        "volume":[50000000]
                    }]}
                }],"error":null}}
                """)),
            NullLogger<YahooFinanceDailyQuoteClient>.Instance);

        var series = await client.GetDailyTimeSeriesAsync("AAPL", "Apple Inc.");
        var (date, quote) = Assert.Single(series);

        Assert.Equal(new DateOnly(2025, 8, 18), date);
        Assert.Equal(Market.Us, quote.Market);
        Assert.Equal("AAPL", quote.Ticker);
        Assert.Equal("Apple Inc.", quote.Name);
        Assert.Equal(228.01m, quote.OpenPrice);
        Assert.Equal(230.50m, quote.HighPrice);
        Assert.Equal(227.10m, quote.LowPrice);
        Assert.Equal(229.35m, quote.ClosePrice);
        Assert.Equal(50000000m, quote.TradingVolume);
        // 成交值沒有官方揭露，做法跟 AlphaVantageDailyQuoteClient 一致：收盤價 × 成交量估算。
        Assert.Equal(decimal.Round(229.35m * 50000000m, 0), quote.TradingValue);
    }

    [Fact]
    public async Task 當天無成交量時該筆會被跳過()
    {
        var client = new YahooFinanceDailyQuoteClient(
            new HttpClient(new CannedResponseHandler(HttpStatusCode.OK, """
                {"chart":{"result":[{
                    "meta":{"exchangeTimezoneName":"America/New_York"},
                    "timestamp":[1755518400,1755604800],
                    "indicators":{"quote":[{
                        "open":[228.01,null],
                        "high":[230.50,null],
                        "low":[227.10,null],
                        "close":[229.35,null],
                        "volume":[50000000,null]
                    }]}
                }],"error":null}}
                """)),
            NullLogger<YahooFinanceDailyQuoteClient>.Instance);

        var series = await client.GetDailyTimeSeriesAsync("AAPL", "Apple Inc.");

        Assert.Single(series);
    }

    // 2026-12-22（二）09:30 ET＝1797949800、16:00 ET＝1797973200；12-23 各加 86400；12-21 各減 86400。
    private const long Open22 = 1797949800, Close22 = 1797973200, Day = 86400;

    private static string Chart(string bars, long periodStart, long periodEnd, long regularTime, decimal regularPrice,
        decimal previousClose = 1m) => $$$"""
        {"chart":{"result":[{"meta":{"exchangeTimezoneName":"America/New_York",
            "regularMarketTime":{{{regularTime}}},"regularMarketPrice":{{{regularPrice}}},"chartPreviousClose":{{{previousClose}}},
            "currentTradingPeriod":{"regular":{"start":{{{periodStart}}},"end":{{{periodEnd}}} } } },{{{bars}}} }],"error":null} }
        """;

    private const string TwoBarsMissingLastClose = """
        "timestamp":[1797863400,1797949800],"indicators":{"quote":[{
            "open":[140,138],"high":[142,139],"low":[139,134],"close":[141.44,null],"volume":[100,200]}]}
        """;

    private static YahooFinanceDailyQuoteClient Client(long now, params string[] bodies) => new(
        new HttpClient(new SequenceHandler(bodies)),
        NullLogger<YahooFinanceDailyQuoteClient>.Instance,
        new FixedClock(DateTimeOffset.FromUnixTimeSeconds(now)));

    [Fact]
    public async Task 收盤後日K缺收盤價時改用同一天的正式收盤()
    {
        var client = Client(Close22 + 3600, Chart(TwoBarsMissingLastClose, Open22, Close22, Close22, 134.93m));

        var series = await client.GetDailyTimeSeriesAsync("NVDA", "NVIDIA");

        Assert.Equal(134.93m, series[new DateOnly(2026, 12, 22)].ClosePrice);
        Assert.Equal(134m, series[new DateOnly(2026, 12, 22)].LowPrice);
        Assert.Equal(141.44m, series[new DateOnly(2026, 12, 21)].ClosePrice);
    }

    [Fact]
    public async Task 半日市提早收盤也能補()
    {
        var earlyClose = Close22 - 3 * 3600;
        var client = Client(earlyClose + 60, Chart(TwoBarsMissingLastClose, Open22, earlyClose, earlyClose, 134.93m));

        Assert.Contains(new DateOnly(2026, 12, 22), await client.GetDailyTimeSeriesAsync("NVDA", "NVIDIA"));
    }

    [Theory]
    [InlineData(-3600, -3600, 134.93)] // 還在交易
    [InlineData(3600, -86400, 134.93)] // 最新價是前一天的
    [InlineData(3600, 0, 150.00)]      // 不在當天高低價之間
    public async Task 不能確認是當天正式收盤時維持缺漏(long nowOffset, long timeOffset, decimal price)
    {
        var client = Client(Close22 + nowOffset,
            Chart(TwoBarsMissingLastClose, Open22, Close22, Close22 + timeOffset, price));

        Assert.DoesNotContain(new DateOnly(2026, 12, 22), await client.GetDailyTimeSeriesAsync("NVDA", "NVIDIA"));
    }

    [Fact]
    public async Task 隔了一個交易日仍缺收盤時用一日區間的前日收盤補()
    {
        const string threeBars = """
            "timestamp":[1797863400,1797949800,1798036200],"indicators":{"quote":[{
                "open":[140,138,135],"high":[142,139,137],"low":[139,134,134],"close":[141.44,null,136],"volume":[100,200,300]}]}
            """;
        const string oneBar = """
            "timestamp":[1798036200],"indicators":{"quote":[{"open":[135],"high":[137],"low":[134],"close":[136],"volume":[300]}]}
            """;
        var client = Client(Close22 + Day + 60,
            Chart(threeBars, Open22 + Day, Close22 + Day, Close22 + Day, 136m, previousClose: 90m),
            Chart(oneBar, Open22 + Day, Close22 + Day, Close22 + Day, 136m, previousClose: 134.93m));

        var series = await client.GetDailyTimeSeriesAsync("NVDA", "NVIDIA");

        Assert.Equal(134.93m, series[new DateOnly(2026, 12, 22)].ClosePrice);
        Assert.Equal(136m, series[new DateOnly(2026, 12, 23)].ClosePrice);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 休市日：30 分鐘線也沒有那一天
    public async Task 前一天整列被清空時由三十分鐘線還原(bool traded)
    {
        const string threeBars = """
            "timestamp":[1797863400,1797949800,1798036200],"indicators":{"quote":[{
                "open":[140,null,135],"high":[142,null,137],"low":[139,null,134],"close":[141.44,null,136],"volume":[100,null,300]}]}
            """;
        const string oneBar = """
            "timestamp":[1798036200],"indicators":{"quote":[{"open":[135],"high":[137],"low":[134],"close":[136],"volume":[300]}]}
            """;
        var intraday = traded
            ? """
              "timestamp":[1797865200,1797949800,1797951600,1797953400,1798036200],"indicators":{"quote":[{
                  "open":[1,134.91,135,null,135],"high":[999,136,136.45,null,137],"low":[1,134,133.89,null,134],"close":[141,135,134.91,null,136],"volume":[9,20,30,null,9]}]}
              """
            : oneBar;
        var client = Client(Close22 + Day + 60,
            Chart(threeBars, Open22 + Day, Close22 + Day, Close22 + Day, 136m, previousClose: 90m),
            Chart(oneBar, Open22 + Day, Close22 + Day, Close22 + Day, 136m, previousClose: 134.93m),
            Chart(intraday, Open22 + Day, Close22 + Day, Close22 + Day, 136m));

        var series = await client.GetDailyTimeSeriesAsync("NVDA", "NVIDIA");

        Assert.Equal(traded, series.TryGetValue(new DateOnly(2026, 12, 22), out var quote));
        if (traded)
        {
            Assert.Equal((134.91m, 136.45m, 133.89m, 134.93m, 50m),
                (quote!.OpenPrice, quote.HighPrice, quote.LowPrice, quote.ClosePrice, quote.TradingVolume));
        }
    }

    [Fact]
    public async Task 只要已收盤資料時不回傳交易中的當天()
    {
        const string bars = """
            "timestamp":[1797863400,1797949800],"indicators":{"quote":[{
                "open":[140,138],"high":[142,139],"low":[139,134],"close":[141.44,135],"volume":[100,200]}]}
            """;
        var open = Client(Close22 - 60, Chart(bars, Open22, Close22, Close22 - 60, 135m));
        var closed = Client(Close22, Chart(bars, Open22, Close22, Close22, 135m));

        Assert.Single(await open.GetDailyTimeSeriesAsync("NVDA", "NVIDIA", "1mo", completedOnly: true));
        Assert.Equal(2, (await closed.GetDailyTimeSeriesAsync("NVDA", "NVIDIA", "1mo", completedOnly: true)).Count);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class SequenceHandler(string[] bodies) : HttpMessageHandler
    {
        private int next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(bodies[next++], Encoding.UTF8, "application/json")
            });
    }

    [Fact]
    public async Task indicators或quote缺漏時回傳空字典而不拋例外()
    {
        var client = new YahooFinanceDailyQuoteClient(
            new HttpClient(new CannedResponseHandler(HttpStatusCode.OK, """
                {"chart":{"result":[{
                    "meta":{"exchangeTimezoneName":"America/New_York"},
                    "timestamp":[1755518400],
                    "indicators":{"quote":[]}
                }],"error":null}}
                """)),
            NullLogger<YahooFinanceDailyQuoteClient>.Instance);

        var series = await client.GetDailyTimeSeriesAsync("WEIRD", "格式異常代號");

        Assert.Empty(series);
    }

    [Fact]
    public async Task 查無代號時404回傳空字典而不中止()
    {
        var client = new YahooFinanceDailyQuoteClient(
            new HttpClient(new CannedResponseHandler(HttpStatusCode.NotFound, """
                {"chart":{"result":null,"error":{"code":"Not Found","description":"No data found, symbol may be delisted"}}}
                """)),
            NullLogger<YahooFinanceDailyQuoteClient>.Instance);

        var series = await client.GetDailyTimeSeriesAsync("BADTICKER", "無效代號");

        Assert.Empty(series);
    }

    [Fact]
    public async Task 回應帶error物件時回傳空字典而不中止()
    {
        var client = new YahooFinanceDailyQuoteClient(
            new HttpClient(new CannedResponseHandler(HttpStatusCode.OK, """
                {"chart":{"result":null,"error":{"code":"Not Found","description":"No data found, symbol may be delisted"}}}
                """)),
            NullLogger<YahooFinanceDailyQuoteClient>.Instance);

        var series = await client.GetDailyTimeSeriesAsync("BADTICKER", "無效代號");

        Assert.Empty(series);
    }

    [Fact]
    public async Task 收到429時拋出限流例外()
    {
        var client = new YahooFinanceDailyQuoteClient(
            new HttpClient(new CannedResponseHandler(HttpStatusCode.TooManyRequests, "{}")),
            NullLogger<YahooFinanceDailyQuoteClient>.Instance);

        await Assert.ThrowsAsync<YahooFinanceRateLimitedException>(
            () => client.GetDailyTimeSeriesAsync("AAPL", "Apple Inc."));
    }

    private sealed class CannedResponseHandler(HttpStatusCode statusCode, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
