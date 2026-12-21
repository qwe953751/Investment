using Invest.Web.Domain.Stocks;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.MarketData.Intraday;
using Microsoft.Extensions.Configuration;
using Xunit.Abstractions;

namespace Invest.Web.Tests;

/// <summary>
/// 分層抓取（2026-12-18 使用者定案）：熱門個股前 300、ETF 前 100、六碼 TDR、所有使用者持倉、
/// 大漲大跌與可能停牌的代號每輪都問；冷門股輪流問，任何一檔不得超過 20 分鐘沒問到（2026-12-21 由 15 改 20）。
/// MIS 慢到做不到時熱門層優先、不再整輪全問（2026-12-21）。
/// </summary>
public class IntradayRefreshPlannerTests(ITestOutputHelper output)
{
    private static readonly DateOnly Day = new(2026, 12, 21);
    private static readonly TimeSpan Taipei = TimeSpan.FromHours(8);

    private static DateTimeOffset At(int hour, int minute, int second = 0)
        => new(2026, 12, 21, hour, minute, second, Taipei);

    private static readonly (Market Market, string Ticker)[] Stocks =
        [.. Enumerable.Range(0, 2000).Select(i => (i % 2 == 0 ? Market.Twse : Market.Tpex, (1000 + i).ToString()))];

    private static readonly (Market Market, string Ticker)[] Etfs =
        [.. Enumerable.Range(0, 300).Select(i => (Market.Twse, $"00{600 + i}"))];

    private static readonly (Market Market, string Ticker)[] Tdrs =
        [.. Enumerable.Range(0, 6).Select(i => (Market.Twse, $"91{i:0000}"))];

    private static readonly IReadOnlySet<string> NoHoldings = new HashSet<string>();

    [Theory]
    [InlineData(8, 58)]
    [InlineData(13, 30)]
    [InlineData(13, 33)]
    public void 盤前與收盤一律全市場都問(int hour, int minute)
    {
        var planner = Warmed();

        var plan = planner.Plan(At(hour, minute), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.True(plan.Full);
        Assert.Equal(Stocks.Length + Etfs.Length + Tdrs.Length, plan.Total);
    }

    [Fact]
    public void 關閉分層時每輪全市場都問()
    {
        var planner = new IntradayRefreshPlanner(enabled: false);

        var plan = planner.Plan(At(10, 0), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.True(plan.Full);
        Assert.Equal("分層抓取已關閉", plan.Reason);
    }

    /// <summary>每一棒的第一輪（換棒重啟）手上沒有任何報價，所有代號都沒問過，一律全問。</summary>
    [Fact]
    public void 從來沒問過的代號一律排入所以換棒後第一輪全問()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);

        var plan = planner.Plan(At(10, 30), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.True(plan.Full);
        Assert.Equal(Stocks.Length, plan.Stocks.Count);
        Assert.Null(plan.RequestedStocks(Stocks));
    }

    [Fact]
    public void 熱門層是成交值前段與六碼TDR而且排在最前面()
    {
        var planner = Warmed();

        var plan = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.False(plan.Full);
        // 測試資料的成交值依代號遞減：前 300 檔個股、前 100 檔 ETF 是熱門。
        Assert.Equal(IntradayRefreshPlanner.HotStockCount, plan.StockHotCount);
        Assert.Equal(
            Stocks.Take(IntradayRefreshPlanner.HotStockCount).Select(item => item.Ticker).ToHashSet(),
            plan.Stocks.Take(plan.StockHotCount).Select(item => item.Ticker).ToHashSet());
        Assert.Equal(
            Etfs.Take(IntradayRefreshPlanner.HotEtfCount).Select(item => item.Ticker),
            plan.Etfs.Take(IntradayRefreshPlanner.HotEtfCount).Select(item => item.Ticker));
        Assert.Equal(Tdrs.Length, plan.Tdrs.Count);
        Assert.Equal(IntradayRefreshPlanner.HotStockCount + IntradayRefreshPlanner.HotEtfCount + Tdrs.Length, plan.HotCount);
        Assert.True(plan.SkippedCount > 0);
        Assert.NotNull(plan.RequestedStocks(Stocks));
    }

    /// <summary>使用者要求：所有資產持有的標的每一輪都要問，不論成交值排第幾。</summary>
    [Fact]
    public void 使用者持倉不論名次每一輪都問()
    {
        var planner = Warmed();
        var holdings = new HashSet<string> { "2999", "1999", "00899" };
        var now = At(9, 2);

        for (var round = 0; round < 20; round++)
        {
            var plan = planner.Plan(now, Stocks, Etfs, Tdrs, holdings);
            var hot = plan.Stocks.Take(plan.StockHotCount).Concat(plan.Etfs).Select(item => item.Ticker).ToHashSet();

            Assert.Contains("2999", hot);
            Assert.Contains("1999", hot);
            Assert.Contains("00899", plan.Etfs.Take(IntradayRefreshPlanner.HotEtfCount + 1).Select(item => item.Ticker));
            Assert.Equal(3, plan.HoldingCount);

            Serve(planner, plan, now);
            now = now.AddMinutes(2);
        }
    }

    [Fact]
    public void 漲跌幅達五趴的冷門股升到熱門層()
    {
        var planner = Warmed(changeOf: ticker => ticker == "2900" ? -6.2m : ticker == "2901" ? 4.9m : 0m);

        var plan = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);
        var hot = plan.Stocks.Take(plan.StockHotCount).Select(item => item.Ticker).ToHashSet();

        Assert.Contains("2900", hot);
        Assert.DoesNotContain("2901", hot);
    }

    /// <summary>問了卻沒有報價（多半停牌）的代號每輪都問，停牌名單才不會在沒問到的輪次消失。</summary>
    [Fact]
    public void 問了卻沒有報價的代號之後每輪都問()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        var t0 = At(8, 58);
        var quotes = Stocks.Where(item => item.Ticker != "2950").Select(item => Quote(item.Ticker)).ToArray();
        planner.Observe(Day, t0, Stocks, quotes, []);

        var plan = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.Contains("2950", plan.Stocks.Take(plan.StockHotCount).Select(item => item.Ticker));
    }

    /// <summary>整批失敗不算問過：下一輪照年齡排，不能因為失敗就被當成剛更新。</summary>
    [Fact]
    public void 整批失敗的代號不算問過()
    {
        var planner = Warmed();
        var now = At(9, 2);
        var plan = planner.Plan(now, Stocks, Etfs, Tdrs, NoHoldings);
        var cold = plan.Stocks.Skip(plan.StockHotCount).ToArray();
        Assert.NotEmpty(cold);

        planner.Observe(Day, now, plan.Stocks, [], cold);

        var next = planner.Plan(now.AddMinutes(2), Stocks, Etfs, Tdrs, NoHoldings);
        // 失敗的那些仍是最久沒更新的，下一輪排在冷門最前面。
        Assert.Equal(
            cold.Select(item => item.Ticker).Take(10),
            next.Stocks.Skip(next.StockHotCount).Select(item => item.Ticker).Take(10));
    }

    [Fact]
    public void 盤前的全市場輪次不拿來估開盤後的速度()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);

        planner.RecordRound(At(8, 58), 2300, TimeSpan.FromSeconds(50));
        Assert.Equal(IntradayRefreshPlanner.InitialSymbolsPerSecond, planner.SymbolsPerSecond);

        planner.RecordRound(At(9, 10), 1000, TimeSpan.FromSeconds(200));
        Assert.Equal((IntradayRefreshPlanner.InitialSymbolsPerSecond + 5) / 2, planner.SymbolsPerSecond);
    }

    /// <summary>09:00 那輪常在 08:59:59.98 醒來，今天的成交值也全是 0：仍要分層，並用前一日成交值排熱門。</summary>
    [Fact]
    public void 開盤那輪用前一交易日的成交值決定熱門()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        var quotes = Stocks.Concat(Etfs).Concat(Tdrs)
            .Select(item => Quote(item.Ticker) with { EstimatedTradingValue = 0m }).ToArray();
        planner.Observe(Day, At(8, 58), [.. Stocks, .. Etfs, .. Tdrs], quotes, []);
        planner.RecordRound(At(9, 0), 1000, TimeSpan.FromSeconds(50));
        planner.SeedPreviousDay(Stocks.Select((item, index) => (item.Ticker, Value: (decimal)index))
            .ToDictionary(item => item.Ticker, item => item.Value));

        var plan = planner.Plan(At(8, 59, 59).AddMilliseconds(980), Stocks, Etfs, Tdrs, NoHoldings);
        Assert.False(plan.Full);
        Assert.Equal(IntradayRefreshPlanner.HotStockCount, plan.StockHotCount);
        Assert.Equal(Stocks[^1].Ticker, plan.Stocks[plan.StockHotCount - 1].Ticker);

        // 09:30 起只看今天的成交值。
        Assert.Equal(0, planner.Plan(At(9, 30), Stocks, Etfs, Tdrs, NoHoldings).StockHotCount);
    }

    /// <summary>來得及就照 2 分鐘格子，超時只等到下一個整分鐘；盤前維持原本的規則。</summary>
    [Fact]
    public void 超時的輪次等下一個整分鐘而不是下一個兩分鐘格子()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        var early = At(9, 59, 59).AddMilliseconds(970);

        Assert.Equal(At(10, 2), planner.NextRound(early, At(10, 0, 40)));
        Assert.Equal(At(10, 5), planner.NextRound(early, At(10, 4, 10)));
        Assert.Equal(At(8, 44), planner.NextRound(At(8, 40), At(8, 42, 10)));
        Assert.Equal(At(10, 6), new IntradayRefreshPlanner(enabled: false).NextRound(early, At(10, 4, 10)));
    }

    /// <summary>MIS 整輪失敗時沒有記到 MIS 時間，不能把失敗等待算成「其他工作」，否則之後會排得太少。</summary>
    [Fact]
    public void MIS整輪失敗不影響其他工作的估計()
    {
        var planner = Warmed();
        planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);
        planner.RecordRoundEnd(At(9, 5));

        Assert.Equal(TimeSpan.Zero, planner.Overhead);
    }

    /// <summary>
    /// 2026-12-21 使用者定案：MIS 慢到冷門股排不進 20 分鐘時，不再整輪全問（舊版那天一輪拖到 21 分鐘），
    /// 熱門層照問，冷門股只問 10 分鐘內排得下的最舊那些。
    /// </summary>
    [Fact]
    public void MIS慢到冷門股排不完時熱門層優先而不是整輪全問()
    {
        var planner = Warmed();
        var holdings = new HashSet<string> { "2999" };
        for (var i = 0; i < 6; i++)
        {
            planner.RecordRound(At(9, 0), 1000, TimeSpan.FromSeconds(500));
        }

        var plan = planner.Plan(At(9, 6), Stocks, Etfs, Tdrs, holdings);

        Assert.False(plan.Full);
        Assert.True(plan.Slow);
        Assert.Contains("熱門層優先", plan.Reason);
        var asked = plan.Stocks.Select(item => item.Ticker).ToHashSet();
        Assert.True(Stocks.Take(IntradayRefreshPlanner.HotStockCount).All(item => asked.Contains(item.Ticker)));
        Assert.Contains("2999", asked);
        Assert.True(plan.SkippedCount > 0);
        // 每秒約 2 檔：10 分鐘的一輪排得下約 1,080 檔，扣掉熱門層之後才給冷門股。
        Assert.InRange(plan.Total, plan.HotCount, (int)(planner.SymbolsPerSecond * IntradayRefreshPlanner.MaxTieredGap.TotalSeconds) + 1);
    }

    /// <summary>再慢也一樣：換棒後第一輪手上沒有任何報價，從沒問過的代號一律問，第一輪仍是全市場。</summary>
    [Fact]
    public void MIS很慢時從來沒問過的代號仍然一律問()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        for (var i = 0; i < 6; i++)
        {
            planner.RecordRound(At(9, 0), 1000, TimeSpan.FromSeconds(1000));
        }

        var plan = planner.Plan(At(10, 30), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.True(plan.Full);
        Assert.False(plan.Slow);
        Assert.Equal(Stocks.Length + Etfs.Length + Tdrs.Length, plan.Total);
    }

    /// <summary>分層輪的發布分母就是這輪每一檔都問了的核心熱門個股（成交值前段與持倉），不含冷門股。</summary>
    [Fact]
    public void 分層輪的發布門檻只看核心熱門個股()
    {
        var planner = Warmed();
        var holdings = new HashSet<string> { "2999" };

        var plan = planner.Plan(At(10, 0), Stocks, Etfs, Tdrs, holdings);
        var gate = planner.PublishGateStocks(plan, At(10, 0), Stocks, holdings);

        Assert.False(plan.Full);
        Assert.Equal(IntradayRefreshPlanner.HotStockCount + 1, gate.Count);
        Assert.Contains("2999", gate);
        Assert.DoesNotContain(Stocks[IntradayRefreshPlanner.HotStockCount].Ticker, gate);
        var askedHot = plan.Stocks.Take(plan.StockHotCount).Select(item => item.Ticker).ToHashSet();
        Assert.True(gate.All(askedHot.Contains));
    }

    /// <summary>
    /// 全問的輪次（換棒後第一輪）收到報價後才排得出今天的名次；另加前一交易日的前段，
    /// 這樣即使大型股那一批整批失敗、今天排不到名，仍在分母裡而看得到缺漏。
    /// </summary>
    [Fact]
    public void 全問輪次的發布門檻加上前一交易日的前段()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        planner.SeedPreviousDay(Stocks.Take(IntradayRefreshPlanner.HotStockCount)
            .ToDictionary(item => item.Ticker, item => 1_000m));
        var plan = planner.Plan(At(10, 30), Stocks, Etfs, Tdrs, NoHoldings);
        Assert.True(plan.Full);

        // 前 50 檔整批失敗：今天的名次裡沒有它們。
        var failed = plan.Stocks.Take(50).ToArray();
        var received = plan.Stocks.Skip(50).ToArray();
        planner.Observe(Day, At(10, 30), plan.Stocks, [.. received.Select(item => Quote(item.Ticker))], failed);

        var gate = planner.PublishGateStocks(plan, At(10, 30), Stocks, NoHoldings);

        Assert.True(failed.All(item => gate.Contains(item.Ticker)));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    public void 沒有設定時預設開啟分層(string? value, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["IntradayTiering:Enabled"] = value })
            .Build();

        Assert.Equal(expected, IntradayRefreshPlanner.IsEnabled(configuration));
    }

    /// <summary>
    /// 一整個交易時段的模擬：MIS 每秒只答 <paramref name="symbolsPerSecond"/> 檔（12/18 上午最慢約 4 檔、
    /// 12/21 慢的 runner 約 2 檔），另有 5 秒其他工作，輪次照實際的時鐘規則走。熱門股每輪都要問到，
    /// 平均間隔不超過 <paramref name="maxHotGapMinutes"/>；<paramref name="coldWithinLimit"/> 時任何一檔兩次問到之間
    /// 不得超過 20 分鐘（以輪次開始時間計）。每秒 2 檔時物理上做不到，熱門層優先，冷門股可能超過上限。
    /// </summary>
    [Theory]
    [InlineData(2.0, 10.5, false)]
    [InlineData(3.0, 10.0, true)]
    [InlineData(4.0, 6.0, true)]
    [InlineData(5.0, 4.0, true)]
    [InlineData(9.0, 2.0, true)]
    public void 整個交易時段熱門股每輪都問而且MIS夠快時冷門股都在二十分鐘內輪到(
        double symbolsPerSecond, double maxHotGapMinutes, bool coldWithinLimit)
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        var lastServed = new Dictionary<string, DateTimeOffset>();
        var maxGap = TimeSpan.Zero;
        var hotGaps = new List<TimeSpan>();
        DateTimeOffset? previousRound = null;
        var now = At(8, 58);

        while (TimeOnly.FromDateTime(now.DateTime) < IntradayRefreshPlanner.TieredUntil)
        {
            var plan = planner.Plan(now, Stocks, Etfs, Tdrs, NoHoldings);
            var asked = plan.Stocks.Concat(plan.Etfs).Concat(plan.Tdrs).ToArray();

            foreach (var (_, ticker) in asked)
            {
                if (lastServed.TryGetValue(ticker, out var previous) && now - previous > maxGap)
                {
                    maxGap = now - previous;
                }

                lastServed[ticker] = now;
            }

            // 熱門的前 300 檔每輪都問。
            Assert.Contains(Stocks[0].Ticker, asked.Select(item => item.Ticker));
            Assert.Contains(Stocks[299].Ticker, asked.Select(item => item.Ticker));

            if (previousRound is { } before && TimeOnly.FromDateTime(before.DateTime) >= IntradayRefreshPlanner.TieredFrom)
            {
                hotGaps.Add(now - before);
            }

            Serve(planner, plan, now);
            // 盤前沒有成交，全市場一輪實測約 50 秒；開盤後才照 MIS 的速度算。
            var elapsed = plan.Reason == "盤前"
                ? TimeSpan.FromSeconds(50)
                : TimeSpan.FromSeconds(asked.Length / symbolsPerSecond);
            planner.RecordRound(now, asked.Length, elapsed);
            var finished = now + elapsed + TimeSpan.FromSeconds(5);
            planner.RecordRoundEnd(finished);
            previousRound = now;
            now = planner.NextRound(now, finished);
        }

        Assert.Equal(Stocks.Length + Etfs.Length + Tdrs.Length, lastServed.Count);
        output.WriteLine(
            $"每秒 {symbolsPerSecond:0.0} 檔：熱門股平均 {hotGaps.Skip(5).Average(gap => gap.TotalMinutes):0.0} 分鐘一次、"
            + $"任何一檔最久 {maxGap.TotalMinutes:0.0} 分鐘。");
        if (coldWithinLimit)
        {
            Assert.True(maxGap <= IntradayCarryForward.MaxAge, $"最久 {maxGap.TotalMinutes:0.0} 分鐘才再問到。");
        }
        Assert.True(
            hotGaps.Skip(5).Average(gap => gap.TotalMinutes) <= maxHotGapMinutes,
            $"熱門股平均 {hotGaps.Skip(5).Average(gap => gap.TotalMinutes):0.0} 分鐘問一次。");
    }

    [Fact]
    public void 持倉讀取只取代號不讀股數成本或帳戶()
    {
        Assert.DoesNotContain("quantity", IntradayHoldingTickers.Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cost", IntradayHoldingTickers.Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("account", IntradayHoldingTickers.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ticker", IntradayHoldingTickers.Query, StringComparison.Ordinal);
    }

    /// <summary>盤前全問一輪：建立名次與每一檔的最後問到時間。成交值依清單順序遞減。</summary>
    private static IntradayRefreshPlanner Warmed(Func<string, decimal>? changeOf = null)
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        var t0 = At(8, 58);
        var plan = planner.Plan(t0, Stocks, Etfs, Tdrs, NoHoldings);
        Serve(planner, plan, t0, changeOf);
        return planner;
    }

    private static void Serve(
        IntradayRefreshPlanner planner,
        IntradayRefreshPlan plan,
        DateTimeOffset at,
        Func<string, decimal>? changeOf = null)
    {
        foreach (var list in new[] { plan.Stocks, plan.Etfs, plan.Tdrs })
        {
            planner.Observe(Day, at, list, [.. list.Select(item => Quote(item.Ticker, changeOf?.Invoke(item.Ticker)))], []);
        }
    }

    private static IntradayQuote Quote(string ticker, decimal? change = 0m)
    {
        var rank = Array.FindIndex(Stocks, item => item.Ticker == ticker);
        if (rank < 0)
        {
            rank = Array.FindIndex(Etfs, item => item.Ticker == ticker);
        }

        return new IntradayQuote
        {
            Market = Market.Twse,
            Ticker = ticker,
            Name = ticker,
            Price = 10m,
            PriceSource = IntradayPriceSource.LastTrade,
            TradingVolume = 1000m,
            EstimatedTradingValue = rank < 0 ? 1m : 1_000_000m - rank,
            ChangePercent = change
        };
    }
}
