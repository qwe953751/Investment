using System.Net;
using System.Text;
using System.Text.Json;
using Invest.Web.Domain.Stocks;
using Invest.Web.Infrastructure.MarketData.Intraday;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Invest.Web.Tests;

/// <summary>
/// MIS 的查詢字串有長度上限：實測 ex_ch 1998 字元可以、2003 字元起一律回 rtmessage「參數不足」。
/// 舊版固定 150 檔一批，四碼個股剛好在上限內，但 ETF 多是五、六碼，一批約 2100 字元整批被拒，
/// 而被拒的批次只記一行警告就略過——2026-09-15 ETF 盤中上線以來，
/// 355 檔 ETF 只有最後一批的 58 檔上櫃債券 ETF 收得到，0050、0056、00878 從來沒有盤中報價。
/// </summary>
public class MisIntradayBatchingTests
{
    /// <summary>實測的 MIS 上限：ex_ch 超過這個長度就回「參數不足」。</summary>
    private const int ObservedMisLimit = 2000;

    [Fact]
    public void ETF一批的查詢字串不會超過MIS上限()
    {
        var etfs = MixedEtfUniverse();

        var batches = MisIntradayClient.BuildBatches(etfs, includeMarketIndices: false);

        Assert.True(batches.Count > 1);
        Assert.All(batches, batch => Assert.True(
            ChannelLength(batch, includeIndices: false) <= MisIntradayClient.MaxChannelLength,
            $"批次長度 {ChannelLength(batch, includeIndices: false)} 超過 {MisIntradayClient.MaxChannelLength}"));
        Assert.True(MisIntradayClient.MaxChannelLength < ObservedMisLimit);
    }

    [Fact]
    public void 切批後每一檔剛好出現一次而且順序不變()
    {
        var etfs = MixedEtfUniverse();

        var flattened = MisIntradayClient.BuildBatches(etfs, includeMarketIndices: false)
            .SelectMany(batch => batch)
            .ToArray();

        Assert.Equal(etfs, flattened);
    }

    [Fact]
    public void 第一批要把指數頻道的長度算進去()
    {
        var stocks = StockUniverse(1981);

        var batches = MisIntradayClient.BuildBatches(stocks, includeMarketIndices: true);

        Assert.True(ChannelLength(batches[0], includeIndices: true) <= MisIntradayClient.MaxChannelLength);
        Assert.Equal(stocks, batches.SelectMany(batch => batch).ToArray());
    }

    /// <summary>四碼個股只受檔數上限限制（長度上限遠用不到），每批剛好 <see cref="MisIntradayClient.BatchSize"/> 檔。</summary>
    [Fact]
    public void 四碼個股依檔數上限切批()
    {
        var stocks = StockUniverse(1981);

        var batches = MisIntradayClient.BuildBatches(stocks, includeMarketIndices: true);

        Assert.Equal((int)Math.Ceiling(stocks.Length / (double)MisIntradayClient.BatchSize), batches.Count);
        Assert.All(batches, batch => Assert.True(batch.Length <= MisIntradayClient.BatchSize));
    }

    /// <summary>
    /// 2026-12-18：MIS 一個請求內逐檔處理，開盤後一輪逐批送要 6～22 分鐘。
    /// 全市場必須以小批次、有上限地並行送出，結果仍依原本順序合併。
    /// </summary>
    [Fact]
    public async Task 全市場以小批次並行送出而且結果順序不變()
    {
        var stocks = StockUniverse(600);
        var handler = new ConcurrencyTrackingHandler();
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance) { MinRequestSpacing = TimeSpan.Zero };

        var snapshot = await client.GetQuotesAsync(stocks);

        Assert.Equal(stocks.Select(stock => stock.Ticker), snapshot.Quotes.Select(quote => quote.Ticker));
        Assert.Equal(2, snapshot.MarketIndices.Count);
        Assert.Empty(snapshot.MissingTickers);
        Assert.True(handler.MaxInFlight > 1, $"同時在途的請求只有 {handler.MaxInFlight} 個，沒有並行");
        Assert.True(handler.MaxInFlight <= MisIntradayClient.MaxConcurrentRequests,
            $"同時在途 {handler.MaxInFlight} 個，超過上限 {MisIntradayClient.MaxConcurrentRequests}");
        Assert.All(handler.ChannelCounts, count => Assert.True(count <= MisIntradayClient.BatchSize + 2));
    }

    /// <summary>
    /// 2026-12-18 本機每秒約 20 個請求連打後，證交所對該 IP 直接斷線數分鐘以上。
    /// 並行時任兩個請求的開始時間仍要相隔 <see cref="MisIntradayClient.MinRequestSpacing"/>。
    /// </summary>
    [Fact]
    public async Task 並行時請求開始時間仍保持最小間隔()
    {
        var stocks = StockUniverse(MisIntradayClient.BatchSize * 6);
        var spacing = TimeSpan.FromMilliseconds(60);
        var client = new MisIntradayClient(new HttpClient(new ConcurrencyTrackingHandler()), NullLogger<MisIntradayClient>.Instance)
        {
            MinRequestSpacing = spacing
        };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var snapshot = await client.GetQuotesAsync(stocks);

        Assert.Equal(stocks.Length, snapshot.Quotes.Count);
        // 6 個請求之間有 5 段間隔；留兩成給計時器誤差。
        Assert.True(stopwatch.Elapsed >= spacing * 5 * 0.8, $"只花了 {stopwatch.Elapsed.TotalMilliseconds:0} 毫秒");
    }

    [Fact]
    public async Task 真實長度的ETF清單全部讀得到而且沒有任何請求被MIS拒絕()
    {
        var etfs = MixedEtfUniverse();
        var handler = new LimitedMisHandler(ObservedMisLimit);
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance) { MinRequestSpacing = TimeSpan.Zero };

        var snapshot = await client.GetEtfQuotesAsync(etfs);

        Assert.Equal(etfs.Length, snapshot.Quotes.Count);
        Assert.Equal(0, handler.RejectedCount);
        Assert.All(snapshot.Quotes, quote => Assert.Equal(StockKind.Etf, quote.Kind));
        Assert.Equal(
            etfs.Select(etf => etf.Ticker).Order(StringComparer.Ordinal),
            snapshot.Quotes.Select(quote => quote.Ticker).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// 上限是實測出來的、不是文件承諾的。萬一 MIS 把它調小，被拒的批次要拆半重送，
    /// 而不是整批默默略過。
    /// </summary>
    [Fact]
    public async Task 上限變小時被拒的批次會拆半重送而不是整批略過()
    {
        var etfs = MixedEtfUniverse();
        var handler = new LimitedMisHandler(100);
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance) { MinRequestSpacing = TimeSpan.Zero };

        var snapshot = await client.GetEtfQuotesAsync(etfs);

        Assert.True(handler.RejectedCount > 0, "這個測試要真的走到拆批路徑");
        Assert.Equal(etfs.Length, snapshot.Quotes.Count);
        Assert.Equal(
            etfs.Select(etf => etf.Ticker).Order(StringComparer.Ordinal),
            snapshot.Quotes.Select(quote => quote.Ticker).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task 拆批時指數只會讀一次()
    {
        var stocks = StockUniverse(600);
        var handler = new LimitedMisHandler(100);
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance) { MinRequestSpacing = TimeSpan.Zero };

        var snapshot = await client.GetQuotesAsync(stocks);

        Assert.True(handler.RejectedCount > 0);
        Assert.Equal(stocks.Length, snapshot.Quotes.Count);
        Assert.Equal(2, snapshot.MarketIndices.Count);
    }

    /// <summary>單一代號都被拒就沒得拆了，當成這一輪沒有任何可用報價，不能無限遞迴。</summary>
    [Fact]
    public async Task 單一代號仍被拒時不會無限拆下去()
    {
        var client = new MisIntradayClient(
            new HttpClient(new LimitedMisHandler(5)),
            NullLogger<MisIntradayClient>.Instance) { MinRequestSpacing = TimeSpan.Zero };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetQuotesAsync(StockUniverse(10)));
    }

    private static int ChannelLength((Market Market, string Ticker)[] batch, bool includeIndices)
    {
        var channels = batch.Select(item => ChannelOf(item.Market, item.Ticker)).ToList();

        if (includeIndices)
        {
            channels.Insert(0, "tse_t00.tw|otc_o00.tw");
        }

        return string.Join('|', channels).Length;
    }

    private static string ChannelOf(Market market, string ticker)
        => (market == Market.Twse ? "tse_" : "otc_") + ticker + ".tw";

    /// <summary>
    /// 仿照官方名冊的長度分布：四碼少數、五碼與六碼（00981A、00679B、009806）佔多數，
    /// 上市與上櫃都有。總數與 2026-10-05 的 359 檔相同。
    /// </summary>
    private static (Market Market, string Ticker)[] MixedEtfUniverse()
    {
        var result = new List<(Market, string)>();

        for (var i = 0; i < 8; i++)
        {
            result.Add((Market.Twse, $"00{50 + i}"));
        }

        for (var i = 0; i < 104; i++)
        {
            result.Add((Market.Twse, $"00{600 + i}"));
        }

        for (var i = 0; i < 123; i++)
        {
            result.Add((Market.Twse, $"00{100 + i}{(char)('A' + i % 4)}"));
        }

        for (var i = 0; i < 124; i++)
        {
            result.Add((Market.Tpex, $"00{300 + i}B"));
        }

        return [.. result];
    }

    private static (Market Market, string Ticker)[] StockUniverse(int count)
        => [.. Enumerable.Range(0, count)
            .Select(i => (i % 3 == 0 ? Market.Tpex : Market.Twse, (1101 + i).ToString()))];

    /// <summary>
    /// 仿 MIS：ex_ch 超過上限就回沒有 msgArray 的「參數不足」，否則每個頻道回一筆報價
    /// （指數頻道 t00／o00 回指數）。
    /// </summary>
    private sealed class LimitedMisHandler(int limit) : HttpMessageHandler
    {
        private int rejectedCount;

        // 請求會並行送出，計數要用 Interlocked。
        public int RejectedCount => Volatile.Read(ref rejectedCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var exCh = query["ex_ch"] ?? string.Empty;

            if (exCh.Length > limit)
            {
                Interlocked.Increment(ref rejectedCount);
                return Task.FromResult(Json("""{"queryTime":{},"rtmessage":"參數不足","rtcode":"5001"}"""));
            }

            return Task.FromResult(Json(MisReply.Quotes(exCh)));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    /// <summary>記錄同時在途的最大請求數與每個請求的頻道數；每個請求稍等一下，讓並行看得出來。</summary>
    private sealed class ConcurrencyTrackingHandler : HttpMessageHandler
    {
        private readonly Lock gate = new();
        private readonly List<int> channelCounts = [];
        private int inFlight;
        private int maxInFlight;

        public int MaxInFlight => Volatile.Read(ref maxInFlight);

        public IReadOnlyList<int> ChannelCounts
        {
            get
            {
                lock (gate)
                {
                    return [.. channelCounts];
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var exCh = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["ex_ch"] ?? string.Empty;
            lock (gate)
            {
                channelCounts.Add(exCh.Split('|', StringSplitOptions.RemoveEmptyEntries).Length);
            }

            var now = Interlocked.Increment(ref inFlight);
            int seen;
            while ((seen = Volatile.Read(ref maxInFlight)) < now
                && Interlocked.CompareExchange(ref maxInFlight, now, seen) != seen)
            {
            }

            try
            {
                await Task.Delay(20, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(MisReply.Quotes(exCh), Encoding.UTF8, "application/json")
                };
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }
    }

    /// <summary>仿 MIS 的正常回應：每個頻道回一筆報價（指數頻道 t00／o00 回指數）。</summary>
    private static class MisReply
    {
        public static string Quotes(string exCh)
        {
            var items = exCh.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(channel =>
            {
                var exchange = channel[..3];
                var code = channel[4..^3];

                return code is "t00" or "o00"
                    ? new Dictionary<string, string>
                    {
                        ["c"] = code, ["ex"] = exchange, ["d"] = "20261006",
                        ["z"] = "100.00", ["y"] = "99.00", ["o"] = "99.50", ["h"] = "101.00", ["l"] = "98.00"
                    }
                    : new Dictionary<string, string>
                    {
                        ["c"] = code, ["n"] = $"名稱{code}", ["ex"] = exchange, ["d"] = "20261006",
                        ["z"] = "10.00", ["y"] = "9.80", ["o"] = "9.90", ["h"] = "10.10", ["l"] = "9.70", ["v"] = "100"
                    };
            }).ToArray();

            return JsonSerializer.Serialize(new
            {
                msgArray = items,
                rtmessage = "OK",
                rtcode = "0000"
            });
        }
    }
}

/// <summary>
/// 2026-10-05 實測：單批在三次重試後仍失敗的機率約 2%，十四批一輪就有約四分之一的機率整輪作廢。
/// 失敗的批次現在記為缺席、其他批次照常收，由呼叫端沿用上一輪報價補洞；
/// 大量缺漏會交給收集器告警，仍回傳已取得的行情。
/// </summary>
public class MisIntradayFailureToleranceTests
{
    /// <summary>MIS 內部失敗時回的是 200 加一串空白行，沒有任何 JSON。</summary>
    private static readonly string BlankBody = string.Concat(Enumerable.Repeat("\r\n", 20));

    [Fact]
    public async Task 單批重試用盡仍失敗時記為缺席而不是讓整輪失敗()
    {
        var universe = StockUniverse(600);
        var batches = MisIntradayClient.BuildBatches(universe, includeMarketIndices: true);
        var failing = batches[2].Select(item => item.Ticker).ToHashSet();
        var handler = new ScriptedHandler(exCh => exCh.Split('|').Any(c => failing.Any(t => c.Contains(t)))
            ? Reply.Blank
            : Reply.Ok);
        var client = NewClient(handler);

        var snapshot = await client.GetQuotesAsync(universe);

        Assert.Equal(batches[2].Length, snapshot.MissingTickers.Count);
        Assert.Equal(failing, snapshot.MissingTickers.Select(item => item.Ticker).ToHashSet());
        Assert.Equal(universe.Length - batches[2].Length, snapshot.Quotes.Count);
        // 失敗的批次試了三次，其他批次各一次。
        Assert.Equal(3, handler.CallsFor(exCh => failing.Any(t => exCh.Contains(t))));
    }

    [Fact]
    public async Task 失敗的批次在重試成功後不會被記為缺席()
    {
        var universe = StockUniverse(600);
        var first = 1;
        // 整輪只有第一個請求回空白，重試就好了（請求並行送出，用 Interlocked 判斷誰是第一個）。
        var handler = new ScriptedHandler(_ => Interlocked.Exchange(ref first, 0) == 1 ? Reply.Blank : Reply.Ok);

        var snapshot = await NewClient(handler).GetQuotesAsync(universe);

        Assert.Empty(snapshot.MissingTickers);
        Assert.Equal(universe.Length, snapshot.Quotes.Count);
    }

    [Fact]
    public async Task 缺席超過兩成五仍回傳已取得的報價供收集器告警()
    {
        var universe = StockUniverse(600);
        var batches = MisIntradayClient.BuildBatches(universe, includeMarketIndices: true);
        var failing = batches[1].Concat(batches[3]).Select(item => item.Ticker).ToHashSet();
        var handler = new ScriptedHandler(exCh => failing.Any(t => exCh.Contains(t)) ? Reply.Blank : Reply.Ok);

        var snapshot = await NewClient(handler).GetQuotesAsync(universe);

        Assert.Equal(failing, snapshot.MissingTickers.Select(item => item.Ticker).ToHashSet());
        Assert.Equal(universe.Length - failing.Count, snapshot.Quotes.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task 復原模式只列出失敗的那幾批且其餘報價順序不變(int failedBatchOffset)
    {
        var universe = StockUniverse(100);
        // 連續兩批失敗（40 檔，超過兩成五所以不補抓），其他批次照常收下。
        var failed = universe.Skip(failedBatchOffset * MisIntradayClient.BatchSize)
            .Take(MisIntradayClient.BatchSize * 2)
            .ToHashSet();
        var handler = new ScriptedHandler(channels =>
            failed.Any(item => channels.Contains(item.Ticker, StringComparison.Ordinal)) ? Reply.Blank : Reply.Ok);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntradayMis:Recovery"] = "true"
        }).Build();
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance, config)
        {
            RetryDelayUnit = TimeSpan.Zero,
            MinRequestSpacing = TimeSpan.Zero
        };

        var snapshot = await client.GetQuotesAsync(universe);

        Assert.Equal(failed, snapshot.MissingTickers.ToHashSet());
        Assert.Equal(universe.Where(item => !failed.Contains(item)).Select(item => item.Ticker),
            snapshot.Quotes.Select(quote => quote.Ticker));
    }

    [Theory]
    [InlineData(25, 25, 100, false, true)]
    [InlineData(30, 30, 100, true, true)]
    [InlineData(30, 0, 70, true, false)]
    [InlineData(10, 0, 90, true, false)]
    public void 兩成五門檻只決定告警_發布依覆蓋率與補足品質(
        int missing, int carried, int available, bool shouldWarn, bool canPublish)
    {
        var coverage = new IntradayStockCoverage(100, available,
            new IntradayCarryForward.CarryReport(missing, carried, 0, 0));

        Assert.Equal(shouldWarn, coverage.NeedsWarning);
        Assert.Equal(canPublish, coverage.CanPublish);
    }

    [Fact]
    public async Task ETF有一批失敗時照樣回傳其他批並列出缺席的代號()
    {
        var etfs = Enumerable.Range(0, 300).Select(i => (Market.Twse, $"00{100 + i}A")).ToArray();
        var batches = MisIntradayClient.BuildBatches(etfs, includeMarketIndices: false);
        var failing = batches[0].Select(item => item.Ticker).ToHashSet();
        var handler = new ScriptedHandler(exCh => failing.Any(t => exCh.Contains(t)) ? Reply.Blank : Reply.Ok);

        var snapshot = await NewClient(handler).GetEtfQuotesAsync(etfs);

        Assert.Equal(batches[0].Length, snapshot.MissingTickers.Count);
        Assert.Equal(etfs.Length - batches[0].Length, snapshot.Quotes.Count);
    }

    [Fact]
    public async Task 所有批次都失敗時沒有任何報價可用要丟例外()
    {
        var etfs = Enumerable.Range(0, 300).Select(i => (Market.Twse, $"00{100 + i}A")).ToArray();
        var handler = new ScriptedHandler(_ => Reply.Blank);

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewClient(handler).GetEtfQuotesAsync(etfs));
    }

    [Fact]
    public async Task 第一批失敗時這一輪沒有指數()
    {
        var universe = StockUniverse(600);
        var batches = MisIntradayClient.BuildBatches(universe, includeMarketIndices: true);
        var failing = batches[0].Select(item => item.Ticker).ToHashSet();
        var handler = new ScriptedHandler(exCh => failing.Any(t => exCh.Contains(t)) ? Reply.Blank : Reply.Ok);

        var snapshot = await NewClient(handler).GetQuotesAsync(universe);

        Assert.Empty(snapshot.MarketIndices);
        Assert.Equal(batches[0].Length, snapshot.MissingTickers.Count);
    }

    [Fact]
    public async Task 復原模式補抓少量缺席代號後全市場驗證資料仍完整()
    {
        var universe = StockUniverse(200);
        var flaky = universe[57].Ticker;
        var failuresLeft = 3;
        var handler = new ScriptedHandler(channels =>
            channels.Contains(flaky, StringComparison.Ordinal) && Interlocked.Decrement(ref failuresLeft) >= 0
                ? Reply.Blank
                : Reply.Ok);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntradayMis:Recovery"] = "true"
        }).Build();
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance, config)
        {
            RetryDelayUnit = TimeSpan.Zero,
            MinRequestSpacing = TimeSpan.Zero
        };

        var snapshot = await client.GetQuotesAsync(universe);

        Assert.Empty(snapshot.MissingTickers);
        Assert.Equal(2, snapshot.MarketIndices.Count);
        Assert.Equal(universe.Select(item => item.Ticker).Order(), snapshot.Quotes.Select(quote => quote.Ticker).Order());
        // 主要一輪三次都失敗，補抓再問一次才成功。
        Assert.Equal(4, handler.CallsFor(channels => channels.Contains(flaky, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task 復原模式只補抓同輪未成功且已恢復的批次()
    {
        var universe = StockUniverse(400);
        var firstTicker = universe[0].Ticker;
        var othersStarted = false;
        var handler = new ScriptedHandler(channels =>
        {
            if (channels.Contains(universe[100].Ticker, StringComparison.Ordinal)) othersStarted = true;
            return !othersStarted && channels.Contains(firstTicker, StringComparison.Ordinal) ? Reply.Blank : Reply.Ok;
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntradayMis:Recovery"] = "true"
        }).Build();
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance, config)
        {
            RetryDelayUnit = TimeSpan.Zero,
            MinRequestSpacing = TimeSpan.Zero
        };

        var snapshot = await client.GetQuotesAsync(universe);

        Assert.Empty(snapshot.MissingTickers);
        Assert.Equal(2, snapshot.MarketIndices.Count);
        Assert.Equal(universe.Select(item => item.Ticker).Order(), snapshot.Quotes.Select(quote => quote.Ticker).Order());
        Assert.Equal(1, handler.CallsFor(channels => channels.Contains(universe[100].Ticker, StringComparison.Ordinal)));
    }

    private static MisIntradayClient NewClient(HttpMessageHandler handler) => new(
        new HttpClient(handler),
        NullLogger<MisIntradayClient>.Instance)
    {
        RetryDelayUnit = TimeSpan.Zero,
            MinRequestSpacing = TimeSpan.Zero
    };

    private static (Market Market, string Ticker)[] StockUniverse(int count)
        => [.. Enumerable.Range(0, count)
            .Select(i => (i % 3 == 0 ? Market.Tpex : Market.Twse, (1101 + i).ToString()))];

    private enum Reply
    {
        Ok,
        Blank
    }

    /// <summary>依 ex_ch 內容決定這個請求回正常報價還是一串空白行，並記錄每個請求。</summary>
    private sealed class ScriptedHandler(Func<string, Reply> decide) : HttpMessageHandler
    {
        // 請求會並行送出，紀錄要上鎖。
        private readonly Lock gate = new();
        private readonly List<string> requests = [];

        public int CallsFor(Func<string, bool> predicate)
        {
            lock (gate)
            {
                return requests.Count(predicate);
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var exCh = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["ex_ch"] ?? string.Empty;
            lock (gate)
            {
                requests.Add(exCh);
            }

            if (decide(exCh) == Reply.Blank)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BlankBody, Encoding.UTF8, "application/json")
                });
            }

            var items = exCh.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(channel =>
            {
                var exchange = channel[..3];
                var code = channel[4..^3];

                return code is "t00" or "o00"
                    ? new Dictionary<string, string>
                    {
                        ["c"] = code, ["ex"] = exchange, ["d"] = "20261006",
                        ["z"] = "100.00", ["y"] = "99.00"
                    }
                    : new Dictionary<string, string>
                    {
                        ["c"] = code, ["n"] = $"名稱{code}", ["ex"] = exchange, ["d"] = "20261006",
                        ["z"] = "10.00", ["y"] = "9.80", ["v"] = "100"
                    };
            }).ToArray();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { msgArray = items, rtmessage = "OK", rtcode = "0000" }),
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }
}

public class StockUniverseExclusionTests
{
    [Fact]
    public void 剔除指定代號而且順序不變()
    {
        (Market Market, string Ticker)[] universe =
        [
            (Market.Twse, "1101"), (Market.Tpex, "1260"), (Market.Tpex, "3105"), (Market.Tpex, "6770")
        ];

        var result = StockUniverseClient.ExcludeTickers(
            universe, new HashSet<string>(["1260", "6770"], StringComparer.Ordinal));

        Assert.Equal([(Market.Twse, "1101"), (Market.Tpex, "3105")], result);
    }

    [Fact]
    public void 沒有要剔除的代號時原樣回傳()
    {
        (Market Market, string Ticker)[] universe = [(Market.Twse, "1101")];

        var result = StockUniverseClient.ExcludeTickers(universe, new HashSet<string>(StringComparer.Ordinal));

        Assert.Same(universe, result);
    }
}
