using System.Net;
using System.Text;
using System.Text.Json;
using Invest.Web.Domain.Stocks;
using Invest.Web.Infrastructure.MarketData;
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

    /// <summary>四碼個股的批次數維持不變，切批方式的改動不能拖慢原本就正常的個股那一路。</summary>
    [Fact]
    public void 四碼個股的批次數與原本相同()
    {
        var stocks = StockUniverse(1981);

        var batches = MisIntradayClient.BuildBatches(stocks, includeMarketIndices: true);

        Assert.Equal((int)Math.Ceiling(stocks.Length / 150d), batches.Count);
        Assert.All(batches, batch => Assert.True(batch.Length <= 150));
    }

    [Fact]
    public async Task 真實長度的ETF清單全部讀得到而且沒有任何請求被MIS拒絕()
    {
        var etfs = MixedEtfUniverse();
        var handler = new LimitedMisHandler(ObservedMisLimit);
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance);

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
        var handler = new LimitedMisHandler(700);
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance);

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
        var handler = new LimitedMisHandler(700);
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance);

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
            NullLogger<MisIntradayClient>.Instance);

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
        public int RejectedCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var exCh = query["ex_ch"] ?? string.Empty;

            if (exCh.Length > limit)
            {
                RejectedCount++;
                return Task.FromResult(Json("""{"queryTime":{},"rtmessage":"參數不足","rtcode":"5001"}"""));
            }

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

            return Task.FromResult(Json(JsonSerializer.Serialize(new
            {
                msgArray = items,
                rtmessage = "OK",
                rtcode = "0000"
            })));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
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
        var first = true;
        var handler = new ScriptedHandler(_ =>
        {
            // 整輪只有第一個請求回空白，重試就好了。
            if (first)
            {
                first = false;
                return Reply.Blank;
            }

            return Reply.Ok;
        });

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
    [InlineData(50)]
    public async Task 復原拆成兩半時只列出失敗的半批(int failedOffset)
    {
        var universe = StockUniverse(100);
        var failed = universe.Skip(failedOffset).Take(50).ToHashSet();
        var handler = new ScriptedHandler(channels =>
            failed.Any(item => channels.Contains(item.Ticker, StringComparison.Ordinal)) ? Reply.Blank : Reply.Ok);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntradayMis:Recovery"] = "true"
        }).Build();
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance, config)
        {
            RetryDelayUnit = TimeSpan.Zero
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
    public async Task 復原模式一開始就送五十檔一批_不先送大批再逾時拆半()
    {
        // 2026-12-21：MIS 回 100 檔要 40 秒、逾時是 35 秒，先送 100 檔等於每批白丟 35 秒。
        // 大批一律回空白來模擬「大批必定失敗」：復原模式不應該送出任何大批。
        var universe = StockUniverse(200);
        var handler = new ScriptedHandler(channels => channels.Split('|').Length > 52 ? Reply.Blank : Reply.Ok);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntradayMis:Recovery"] = "true"
        }).Build();
        var client = new MisIntradayClient(new HttpClient(handler), NullLogger<MisIntradayClient>.Instance, config)
        {
            RetryDelayUnit = TimeSpan.Zero
        };

        var snapshot = await client.GetQuotesAsync(universe);

        Assert.Equal(universe.Select(item => item.Ticker), snapshot.Quotes.Select(quote => quote.Ticker));
        Assert.Empty(snapshot.MissingTickers);
        Assert.Equal(0, handler.CallsFor(channels => channels.Split('|').Length > 52));
        Assert.Equal(4, handler.CallsFor(channels => channels.Split('|').Length <= 52));
    }

    [Theory]
    [InlineData("true", 60, 50)]
    [InlineData("false", 15, 15)]
    public void 復原模式等得到慢回應_冷門股單批不能占滿整個冷門階段(string recovery, int attemptSeconds, int coldSeconds)
    {
        // 2026-12-23 10:30：MIS 回 50 檔要 38～48 秒，逾時 35 秒等於快回來時就丟掉重問。
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IntradayMis:Recovery"] = recovery
        }).Build();
        var client = new MisIntradayClient(new HttpClient(), NullLogger<MisIntradayClient>.Instance, config);

        Assert.Equal(TimeSpan.FromSeconds(attemptSeconds), client.AttemptTimeout);
        Assert.Equal(TimeSpan.FromSeconds(coldSeconds), client.ColdAttemptTimeout);
        Assert.True(client.ColdAttemptTimeout < CollectionSchedule.MinimumColdPhase);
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
            RetryDelayUnit = TimeSpan.Zero
        };

        var snapshot = await client.GetQuotesAsync(universe);

        Assert.Empty(snapshot.MissingTickers);
        Assert.Equal(2, snapshot.MarketIndices.Count);
        Assert.Equal(universe.Select(item => item.Ticker).Order(), snapshot.Quotes.Select(quote => quote.Ticker).Order());
        Assert.Equal(1, handler.CallsFor(channels => channels.Contains(universe[100].Ticker, StringComparison.Ordinal)));
    }

    // ───────── 2026-12-22：熱門股最多重試一次；冷門股在發布後問，到點就停 ─────────

    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    private static IntradayColdTicker[] HotUniverse(int count) =>
    [
        new(Market.Twse, "0050", StockKind.Etf),
        .. StockUniverse(count).Select(item => new IntradayColdTicker(item.Market, item.Ticker, StockKind.CommonStock)),
        new(Market.Twse, "910322", StockKind.Tdr)
    ];

    [Fact]
    public async Task 熱門股混在一起依序問_失敗的批次排到最後再試一次()
    {
        var hot = HotUniverse(900);
        var target = hot[1].Ticker;
        var order = new List<string>();
        var handler = new ScriptedHandler(channels =>
        {
            order.Add(channels);
            return channels.Contains($"_{target}.", StringComparison.Ordinal) ? Reply.Blank : Reply.Ok;
        });

        var round = await NewClient(handler).CollectHotAsync(hot, Plenty, Plenty);

        var tries = order.Select((channels, index) => (channels, index))
            .Where(item => item.channels.Contains($"_{target}.", StringComparison.Ordinal)).Select(item => item.index).ToArray();
        Assert.Equal([1, order.Count - 1], tries);
        Assert.Contains("0050", order[0], StringComparison.Ordinal);
        Assert.Contains(round.Stocks.MissingTickers, item => item.Ticker == target);
        Assert.Equal(900, round.Stocks.Quotes.Count + round.Stocks.MissingTickers.Count);
        Assert.Equal("0050", Assert.Single(round.Etfs.Quotes).Ticker);
        Assert.Equal("910322", Assert.Single(round.Tdrs.Quotes).Ticker);
        Assert.Equal(2, round.Stocks.MarketIndices.Count);
        Assert.Empty(round.Unasked);
    }

    [Fact]
    public async Task 熱門股暫時失敗的批次重試成功就不算缺席()
    {
        var calls = 0;
        var round = await NewClient(new ScriptedHandler(_ => ++calls == 1 ? Reply.Blank : Reply.Ok))
            .CollectHotAsync(HotUniverse(300), Plenty, Plenty);

        Assert.Equal(300, round.Stocks.Quotes.Count);
        Assert.Empty(round.Stocks.MissingTickers);
    }

    /// <summary>2026-12-24 09:15：三批各等 60 秒才逾時，整輪問了 361 秒。時間到就要先回傳已經收到的。</summary>
    [Fact]
    public async Task 熱門股時間到就先回傳已收到的_沒問到的不算失敗()
    {
        var hot = HotUniverse(900);
        var calls = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var round = await NewClient(new StuckHandler(new ScriptedHandler(_ => Reply.Ok), () => ++calls > 3))
            .CollectHotAsync(hot, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(1.2));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"花了 {watch.Elapsed.TotalSeconds:0.0} 秒才停。");
        Assert.NotEmpty(round.Stocks.Quotes);
        Assert.Empty(round.Stocks.MissingTickers);
        Assert.Contains("910322", round.Unasked);
        Assert.Equal(hot.Length, round.Unasked.Count + round.Stocks.Quotes.Count + round.Etfs.Quotes.Count + round.Tdrs.Quotes.Count);
    }

    [Fact]
    public async Task 熱門股失敗過又來不及重試的算沒問完()
    {
        var hot = HotUniverse(900);
        var calls = 0;
        var round = await NewClient(new StuckHandler(new ScriptedHandler(_ => calls == 2 ? Reply.Blank : Reply.Ok), () => ++calls > 3))
            .CollectHotAsync(hot, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(1.2));

        Assert.Empty(round.Stocks.MissingTickers);
        Assert.Contains(hot[1].Ticker, round.Unasked);
    }

    /// <summary>2026-12-24 12:03：SSL 連線一分多鐘都建立不起來，六批各試兩次就全部放棄，整輪沒有發布。</summary>
    [Fact]
    public async Task 熱門股連不上時留在最前面等一下再試_不記成失敗()
    {
        var hot = HotUniverse(300);
        var calls = 0;
        var round = await NewClient(new ScriptedHandler(_ => ++calls switch
        {
            <= 4 => Reply.ConnectFailure,
            5 => Reply.NameFailure,
            _ => Reply.Ok
        })).CollectHotAsync(hot, Plenty, Plenty);

        Assert.Equal(300, round.Stocks.Quotes.Count);
        Assert.Empty(round.Stocks.MissingTickers);
        Assert.Empty(round.Unasked);

        // 整段都連不上：沒有交易日可以判斷，整輪算失敗，而且準時停。
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MisIntradayClient(
                new HttpClient(new ScriptedHandler(_ => Reply.ConnectFailure)), NullLogger<MisIntradayClient>.Instance)
        {
            ConnectRetryDelays = [TimeSpan.FromMilliseconds(20)]
        }.CollectHotAsync(hot, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task 熱門股單一代號被拒時只少那一檔()
    {
        var hot = HotUniverse(300);
        var broken = hot[40].Ticker;
        var round = await NewClient(new ScriptedHandler(
                channels => channels.Contains($"_{broken}.", StringComparison.Ordinal) ? Reply.Rejected : Reply.Ok))
            .CollectHotAsync(hot, Plenty, Plenty);

        Assert.Equal(299, round.Stocks.Quotes.Count);
        Assert.DoesNotContain(broken, round.Stocks.Quotes.Select(quote => quote.Ticker));
        Assert.Empty(round.Stocks.MissingTickers);
    }

    [Fact]
    public void 熱門股的時間上限()
    {
        Assert.Equal(TimeSpan.FromSeconds(150), CollectionSchedule.HotPhaseLastStart);
        Assert.Equal(TimeSpan.FromSeconds(200), CollectionSchedule.HotPhaseLimit);
    }

    [Fact]
    public async Task 冷門股依序問完_失敗的批次只試一次並交給之後的輪次()
    {
        var stocks = StockUniverse(300).Select(item => new IntradayColdTicker(item.Market, item.Ticker, StockKind.CommonStock));
        IntradayColdTicker[] cold = [new(Market.Twse, "0050", StockKind.Etf), .. stocks];
        var target = cold[1].Ticker;
        var handler = new ScriptedHandler(channels => channels.Contains(target, StringComparison.Ordinal) ? Reply.Blank : Reply.Ok);
        var batches = new List<IntradayColdBatch>();

        var left = await NewClient(handler).CollectColdAsync(cold, TimeSpan.FromSeconds(30), batches.Add);

        Assert.Equal(0, left);
        Assert.Equal([StockKind.Etf, StockKind.CommonStock, StockKind.CommonStock], batches.Select(batch => batch.Kind));
        Assert.Equal(cold.Select(item => item.Ticker), batches.SelectMany(batch => batch.Asked).Select(item => item.Ticker));
        Assert.Equal(1, handler.CallsFor(channels => channels.Contains(target, StringComparison.Ordinal)));
        Assert.Null(batches[1].TradeDate);
        Assert.Empty(batches[1].Quotes);
        Assert.Equal(new DateOnly(2026, 10, 6), batches[2].TradeDate);
        Assert.Equal(StockKind.Etf, Assert.Single(batches[0].Quotes).Kind);
    }

    /// <summary>MIS 卡住時，冷門階段到點就要取消正在等的請求，不能拖到下一輪熱門股。</summary>
    [Fact]
    public async Task 冷門股到點就中斷_還在等的那批留到下一輪()
    {
        var cold = StockUniverse(300)
            .Select(item => new IntradayColdTicker(item.Market, item.Ticker, StockKind.CommonStock)).ToArray();
        var batches = new List<IntradayColdBatch>();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var left = await NewClient(new StuckHandler()).CollectColdAsync(cold, TimeSpan.FromMilliseconds(200), batches.Add);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"花了 {watch.Elapsed.TotalSeconds:0.0} 秒才停。");
        Assert.Equal(cold.Length, left);
        Assert.Empty(batches);
    }

    [Fact]
    public async Task 沒有剩餘時間時一批都不送()
    {
        var handler = new ScriptedHandler(_ => Reply.Ok);
        IntradayColdTicker[] cold = [new(Market.Twse, "1101", StockKind.CommonStock)];

        Assert.Equal(1, await NewClient(handler).CollectColdAsync(cold, TimeSpan.Zero, _ => { }));
        Assert.Equal(0, handler.CallsFor(_ => true));
    }

    /// <summary>12/23：37 批失敗有 19 批是查不到 MIS 的網址，舊版隔 2 秒試一次就放棄整批。</summary>
    [Fact]
    public async Task 查不到網址時另外多試三次_不占一般重試次數()
    {
        var calls = 0;
        var handler = new ScriptedHandler(_ => ++calls switch
        {
            1 => Reply.NameFailure,
            2 => Reply.TemporaryNameFailure,
            3 => Reply.Blank,
            4 => Reply.Blank,
            5 => Reply.ConnectFailure,
            _ => Reply.Ok
        });

        var snapshot = await NewClient(handler).GetQuotesAsync(StockUniverse(50));

        Assert.Equal(50, snapshot.Quotes.Count);
        Assert.Empty(snapshot.MissingTickers);
        Assert.Equal(6, calls);
    }

    [Fact]
    public async Task 一直查不到網址時仍會放棄_不會卡住整輪()
    {
        var universe = StockUniverse(300);
        var broken = universe[200].Ticker;
        var handler = new ScriptedHandler(exCh => exCh.Contains($"_{broken}.", StringComparison.Ordinal) ? Reply.NameFailure : Reply.Ok);

        var snapshot = await NewClient(handler).GetQuotesAsync(universe);

        Assert.Contains(broken, snapshot.MissingTickers.Select(item => item.Ticker));
        Assert.Equal(6, handler.CallsFor(exCh => exCh.Contains($"_{broken}.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task 冷門股查不到網址時留在最前面重試_不記成失敗()
    {
        var cold = StockUniverse(300).Select(item => new IntradayColdTicker(item.Market, item.Ticker, StockKind.CommonStock)).ToArray();
        var calls = 0;
        var batches = new List<IntradayColdBatch>();

        var left = await NewClient(new ScriptedHandler(_ => ++calls <= 5 ? Reply.NameFailure : Reply.Ok))
            .CollectColdAsync(cold, TimeSpan.FromSeconds(30), batches.Add);

        Assert.Equal(0, left);
        Assert.Equal(300, batches.Sum(batch => batch.Quotes.Count));
        Assert.Equal(cold[0].Ticker, batches[0].Asked[0].Ticker);

        // 整段都查不到：到點就停，全部留給下一輪，沒有一批被記成失敗。
        batches.Clear();
        var client = new MisIntradayClient(new HttpClient(new ScriptedHandler(_ => Reply.NameFailure)), NullLogger<MisIntradayClient>.Instance)
        {
            ConnectRetryDelays = [TimeSpan.FromMilliseconds(20)]
        };
        Assert.Equal(300, await client.CollectColdAsync(cold, TimeSpan.FromMilliseconds(200), batches.Add));
        Assert.Empty(batches);
    }

    /// <summary>卡住不回應；有給 <paramref name="inner"/> 時，<paramref name="stuck"/> 為 true 的請求才卡住。</summary>
    private sealed class StuckHandler(HttpMessageHandler? inner = null, Func<bool>? stuck = null)
        : DelegatingHandler(inner ?? new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (stuck is not null && !stuck())
            {
                return await base.SendAsync(request, cancellationToken);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("不會走到這裡。");
        }
    }

    private static MisIntradayClient NewClient(HttpMessageHandler handler) => new(
        new HttpClient(handler),
        NullLogger<MisIntradayClient>.Instance)
    {
        RetryDelayUnit = TimeSpan.Zero,
        ConnectRetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero]
    };

    private static (Market Market, string Ticker)[] StockUniverse(int count)
        => [.. Enumerable.Range(0, count)
            .Select(i => (i % 3 == 0 ? Market.Tpex : Market.Twse, (1101 + i).ToString()))];

    private enum Reply
    {
        Ok,
        NameFailure,
        TemporaryNameFailure,
        ConnectFailure,
        Rejected,
        Blank
    }

    /// <summary>依 ex_ch 內容決定這個請求回正常報價還是一串空白行，並記錄每個請求。</summary>
    private sealed class ScriptedHandler(Func<string, Reply> decide) : HttpMessageHandler
    {
        private readonly List<string> requests = [];

        public int CallsFor(Func<string, bool> predicate) => requests.Count(predicate);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var exCh = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["ex_ch"] ?? string.Empty;
            requests.Add(exCh);

            var reply = decide(exCh);

            if (reply == Reply.NameFailure)
            {
                throw new HttpRequestException(HttpRequestError.NameResolutionError, "Name or service not known");
            }

            if (reply == Reply.ConnectFailure)
            {
                throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established");
            }

            if (reply == Reply.Rejected)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"rtmessage":"參數不足","rtcode":"9999"}""", Encoding.UTF8, "application/json")
                });
            }

            if (reply == Reply.TemporaryNameFailure)
            {
                throw new HttpRequestException("Resource temporarily unavailable",
                    new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TryAgain));
            }

            if (reply == Reply.Blank)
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
                        ["c"] = code, ["n"] = code.StartsWith("91", StringComparison.Ordinal) ? "名稱-DR" : $"名稱{code}", ["ex"] = exchange, ["d"] = "20261006",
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
