using Invest.Web.Domain.Stocks;
using Invest.Web.Features.TradingValueRanking.Services;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.MarketData.Intraday;
using Microsoft.Extensions.Configuration;
using Xunit.Abstractions;

namespace Invest.Web.Tests;

/// <summary>
/// 分層抓取（2026-12-22 使用者定案）：熱門個股前 300、ETF 前 100、六碼 TDR、所有使用者持倉、
/// 大漲大跌與可能停牌的代號每輪都在發布前問；冷門股在發布之後才問、到點就停，不能卡住熱門股。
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

    private static readonly Dictionary<string, int> Ranks = Stocks.Select((item, index) => (item.Ticker, index))
        .Concat(Etfs.Select((item, index) => (item.Ticker, index)))
        .ToDictionary(item => item.Ticker, item => item.index);

    private static readonly IReadOnlySet<string> NoHoldings = new HashSet<string>();

    [Fact]
    public void 盤前一律全市場都問()
    {
        var planner = Warmed();

        var plan = planner.Plan(At(8, 58), Stocks, Etfs, Tdrs, NoHoldings);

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

    /// <summary>換棒後又讀不到今天已發布的快照：手上沒有東西可以沿用，只能先問完全市場。</summary>
    [Fact]
    public void 手上沒有任何報價可以沿用時第一輪全問()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);

        var plan = planner.Plan(At(10, 30), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.True(plan.Full);
        Assert.Equal(Stocks.Length, plan.Stocks.Count);
        Assert.Empty(plan.Cold);
        Assert.Null(plan.Requested(plan.Stocks));
    }

    [Fact]
    public void 熱門層是成交值前段與六碼TDR而且排在最前面()
    {
        var planner = Warmed();

        var plan = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.False(plan.Full);
        // 測試資料的成交值依代號遞減：前 300 檔個股、前 100 檔 ETF 是熱門。
        Assert.Equal(Stocks.Take(IntradayRefreshPlanner.HotStockCount), plan.Stocks);
        Assert.Equal(Etfs.Take(IntradayRefreshPlanner.HotEtfCount), plan.Etfs);
        Assert.Equal(Tdrs, plan.Tdrs);
        Assert.NotNull(plan.Requested(plan.Stocks));

        // 冷門股一檔都不在發布前的清單裡，全部排在發布之後。
        Assert.Equal(Stocks.Length + Etfs.Length + Tdrs.Length - plan.Total, plan.Cold.Count);
        var hot = plan.Stocks.Concat(plan.Etfs).Concat(plan.Tdrs).Select(item => item.Ticker).ToHashSet();
        Assert.DoesNotContain(plan.Cold, item => hot.Contains(item.Ticker));
    }

    /// <summary>發布前要問的檔數不能隨冷門股變舊而增加——12/22 就是因此排到 1,432 檔、拖了 11 分半。</summary>
    [Fact]
    public void 冷門股再舊也不會加進發布前要問的清單()
    {
        var planner = Warmed();
        var now = At(9, 2);
        var expected = planner.Plan(now, Stocks, Etfs, Tdrs, NoHoldings).Total;

        for (var round = 0; round < 12; round++)
        {
            var plan = planner.Plan(now, Stocks, Etfs, Tdrs, NoHoldings);
            Assert.False(plan.Full);
            Assert.Equal(expected, plan.Total);
            ServeHot(planner, plan, now);
            now = now.AddMinutes(5);
        }
    }

    [Fact]
    public void 沒問完的冷門股下一輪從最久沒更新的接著問()
    {
        var planner = Warmed();
        var first = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);
        var asked = first.Cold.Take(100).ToArray();
        ServeCold(planner, asked, At(9, 3));

        var second = planner.Plan(At(9, 4), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.Equal(first.Cold.Skip(100).Take(100), second.Cold.Take(100));
        Assert.Equal(asked, second.Cold.TakeLast(100));
    }

    /// <summary>失敗的不算問過，但要讓其他冷門股先問，不能每輪都卡在同一批。</summary>
    [Fact]
    public void 讀取失敗的冷門股排到其他冷門股後面()
    {
        var planner = Warmed();
        var first = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);
        var failed = first.Cold.Take(50).ToArray();
        var asked = failed.Select(item => (item.Market, item.Ticker)).ToArray();
        planner.ObserveCold(Day, At(9, 3), asked, [], asked);

        var second = planner.Plan(At(9, 4), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.Equal(failed.ToHashSet(), second.Cold.TakeLast(50).ToHashSet());
        Assert.Equal(At(9, 4) - At(8, 58), second.OldestColdAge);
    }

    /// <summary>12/23：失敗的冷門股一律排到最後，要再等一整圈，最久 111 分鐘沒更新。</summary>
    [Fact]
    public void 失敗的冷門股十分鐘後回到最前面()
    {
        var planner = Warmed();
        var failed = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings).Cold.Take(50).ToArray();
        var asked = failed.Select(item => (item.Market, item.Ticker)).ToArray();
        planner.ObserveCold(Day, At(9, 3), asked, [], asked);
        ServeCold(planner, planner.Plan(At(9, 4), Stocks, Etfs, Tdrs, NoHoldings).Cold.Take(200), At(9, 5));

        Assert.DoesNotContain(planner.Plan(At(9, 12), Stocks, Etfs, Tdrs, NoHoldings).Cold.Take(50), failed.Contains);
        Assert.Equal(failed.ToHashSet(), planner.Plan(At(9, 13), Stocks, Etfs, Tdrs, NoHoldings).Cold
            .Where(failed.Contains).Take(50).ToHashSet());
        Assert.All(planner.Plan(At(9, 13), Stocks, Etfs, Tdrs, NoHoldings).Cold.TakeLast(200), item => Assert.DoesNotContain(item, failed));
    }

    // ───────── MIS 變慢時縮小熱門層 ─────────

    [Fact]
    public void MIS變慢時只問前段與持倉再加輪流的一份_恢復後才放大()
    {
        var planner = Warmed(ticker => ticker == "2900" ? 9m : 0m);
        IReadOnlySet<string> holdings = new HashSet<string> { "2950", "00890" };
        IntradayRefreshPlan Next(int minute) => planner.Plan(At(10, minute), Stocks, Etfs, Tdrs, holdings);

        Assert.True(Next(0).Total > 400);

        planner.ObserveSpeed(500, TimeSpan.FromSeconds(250)); // 每秒 2 檔
        var slow = Next(4);

        // 個股 250 檔、ETF 50 檔；持倉算在名額內，但輪流的那一份每種至少 50 檔。六碼 TDR 與大漲股改由冷門輪流問。
        Assert.Equal(250, slow.Stocks.Count);
        Assert.InRange(slow.Etfs.Count, 50, 200);
        Assert.Equal(2, slow.HoldingCount);
        Assert.Empty(slow.Tdrs);
        Assert.Contains("2950", slow.Stocks.Select(item => item.Ticker));
        Assert.Contains("00890", slow.Etfs.Select(item => item.Ticker));
        Assert.Contains("MIS 變慢", slow.Reason, StringComparison.Ordinal);
        Assert.Equal(Stocks.Length + Etfs.Length + Tdrs.Length, slow.Total + slow.Cold.Count);

        // 發布門檻的分母只能是這一輪真的有問的個股。
        Assert.Equal(slow.Stocks.Select(item => item.Ticker).ToHashSet(), slow.CoreStocks!.ToHashSet());

        // 每秒 3 檔還不夠快，維持縮小；熱門快、冷門慢時以慢的為準；都到 3.5 檔以上才恢復。
        planner.ObserveSpeed(300, TimeSpan.FromSeconds(100));
        Assert.Equal(slow.Total, Next(8).Total);
        planner.ObserveSpeed(300, TimeSpan.FromSeconds(30));
        planner.ObserveSpeed(50, TimeSpan.FromSeconds(60));
        Assert.Equal(slow.Total, Next(10).Total);
        Assert.Equal(slow.Total, Next(12).Total);
        planner.ObserveSpeed(300, TimeSpan.FromSeconds(60));
        Assert.True(Next(14).Total > 400);
    }

    /// <summary>
    /// 2026-12-24：縮小後被丟進冷門隊伍的 24 檔個股與 75 檔 ETF 最久 62 分鐘沒更新。
    /// 改成輪流後，平常每輪都問的每一檔都要在幾輪內輪到，前段則每輪都在。
    /// </summary>
    [Fact]
    public void MIS變慢時其他熱門股輪流問_幾輪內每一檔都輪得到()
    {
        var planner = Warmed();
        var seen = new HashSet<string>();
        HashSet<string>? every = null;

        for (var round = 0; round < 4; round++)
        {
            planner.ObserveSpeed(300, TimeSpan.FromSeconds(150));
            var plan = planner.Plan(At(10, round * 5), Stocks, Etfs, Tdrs, NoHoldings);
            var asked = plan.Hot.Select(item => item.Ticker).ToHashSet();
            Assert.Equal(plan.Total, asked.Count);
            Assert.Empty(asked.Intersect(plan.Cold.Select(item => item.Ticker)));
            seen.UnionWith(asked);
            every = every is null ? asked : [.. every.Intersect(asked)];
            ServeHot(planner, plan, At(10, round * 5));
        }

        Assert.Superset(Stocks.Take(300).Concat(Etfs.Take(100)).Select(item => item.Ticker).ToHashSet(), seen);
        Assert.True(every!.Count >= IntradayRefreshPlanner.SlowEveryRoundCount);
    }

    /// <summary>
    /// 2026-12-24 使用者定案：09:30 後要重新決定誰是熱門股。沒問過的今天成交值是 0、選不進來，
    /// 所以開盤後第一圈照前一交易日的名次問；舊版照代號，新變熱門的最久一小時才被發現。
    /// </summary>
    [Fact]
    public void 開盤後第一圈照前一交易日名次問_九點半起只看今天重選熱門()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        // 昨天的名次跟代號順序相反：代號最大的最熱門。
        planner.SeedPreviousDay(Stocks.Concat(Etfs).ToDictionary(
            item => item.Ticker, item => 1_000_000m + Ranks[item.Ticker]));
        foreach (var list in new[] { Stocks, Etfs, Tdrs })
        {
            planner.Observe(Day, At(8, 58), list, [.. list.Select(item => Turnover(item.Ticker, 0m))], []);
        }

        var first = planner.Plan(At(9, 0), Stocks, Etfs, Tdrs, NoHoldings);
        var asked = first.Cold.Take(400).ToArray();

        // 緊接在昨天前 300 名、前 100 名之後的先問，個股與 ETF 依比例穿插。
        Assert.Equal("2699", asked.First(item => item.Kind == StockKind.CommonStock).Ticker);
        Assert.Equal("00799", asked.First(item => item.Kind == StockKind.Etf).Ticker);
        Assert.Equal(300, asked.Count(item => item.Kind == StockKind.CommonStock));
        Assert.Equal(100, asked.Count(item => item.Kind == StockKind.Etf));

        // 昨天第 400 名（2600）今天爆量；昨天第一名（2999）今天幾乎沒有成交。
        ServeHot(planner, first, At(9, 0));
        planner.Observe(Day, At(9, 10), [(Market.Twse, "2600"), (Market.Tpex, "2999")],
            [Turnover("2600", 9_000_000m), Turnover("2999", 0m)], []);

        Assert.Contains("2999", planner.Plan(At(9, 28), Stocks, Etfs, Tdrs, NoHoldings).Stocks.Select(item => item.Ticker));
        var after = planner.Plan(At(9, 30), Stocks, Etfs, Tdrs, NoHoldings).Stocks.Select(item => item.Ticker).ToArray();
        Assert.Contains("2600", after);
        Assert.DoesNotContain("2999", after);
    }

    /// <summary>不同時間問到的累計成交值要換算到同一基準，否則越久沒問的名次越低、越輪不到。</summary>
    [Fact]
    public void 較早問到的成交值換算後才跟較晚問到的比()
    {
        var planner = Warmed();
        // 09:15 已經 100（約全天 22.5%），比 10:00 的 150（約 45.3%）更熱門。
        planner.Observe(Day, At(9, 15), [(Market.Twse, "2900")], [Turnover("2900", 100m)], []);
        planner.Observe(Day, At(10, 0), [(Market.Twse, "2902")], [Turnover("2902", 150m)], []);

        Assert.True(planner.TurnoverWeight("2900") > planner.TurnoverWeight("2902"));
    }

    /// <summary>名次剛好在熱門外面、15 分鐘沒更新的先補，後來才升上來的不必等一整圈冷門股。</summary>
    [Fact]
    public void 九點半後快要變熱門的超過十五分鐘就先補問()
    {
        var planner = Warmed();
        var first = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);
        ServeHot(planner, first, At(10, 0));
        ServeCold(planner, first.Cold.Where(item => Ranks[item.Ticker] < 1000), At(10, 0));
        ServeCold(planner, first.Cold.Where(item => Ranks[item.Ticker] >= 1000), At(9, 40));
        var near = Stocks.Skip(300).Take(100).Concat(Etfs.Skip(100).Take(50)).Select(item => item.Ticker).ToHashSet();

        Assert.DoesNotContain(planner.Plan(At(10, 14), Stocks, Etfs, Tdrs, NoHoldings).Cold.Take(150), item => near.Contains(item.Ticker));
        var due = planner.Plan(At(10, 15), Stocks, Etfs, Tdrs, NoHoldings).Cold;
        Assert.Equal(near, due.Take(150).Select(item => item.Ticker).ToHashSet());
        Assert.True(Ranks[due[150].Ticker] >= 1000);
    }

    private static IntradayQuote Turnover(string ticker, decimal value) => Quote(ticker) with { EstimatedTradingValue = value };

    /// <summary>時間到沒問到的：下一輪排最前面；沒讀到的不影響別人。</summary>
    [Fact]
    public void 時間到沒問到的熱門股發布後先補_下一輪也排最前面()
    {
        var planner = Warmed();
        var first = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);
        var unasked = first.Hot.Skip(first.Total - 60).Select(item => item.Ticker).ToHashSet();
        var after = first.AfterPublish(new HashSet<string>(unasked) { "1005" }, unasked);

        Assert.Equal(unasked, after.Take(60).Select(item => item.Ticker).ToHashSet());
        Assert.Equal("1005", after[60].Ticker);
        Assert.Equal(first.Cold, after.Skip(61));
        Assert.Equal(first.Total - 60, new[] { first.Stocks, first.Etfs, first.Tdrs }
            .Sum(list => IntradayRefreshPlan.Asked(list, unasked).Count));
        Assert.DoesNotContain(first.Requested(first.Stocks, unasked)!, unasked.Contains);

        foreach (var list in new[] { first.Stocks, first.Etfs, first.Tdrs })
        {
            var asked = IntradayRefreshPlan.Asked(list, unasked);
            planner.Observe(Day, At(9, 2), asked, [.. asked.Select(item => Quote(item.Ticker, at: At(9, 2)))], []);
        }

        Assert.Equal(unasked, planner.Plan(At(9, 6), Stocks, Etfs, Tdrs, NoHoldings).Hot.Take(60).Select(item => item.Ticker).ToHashSet());
    }

    // ───────── 確認停牌就不再查詢 ─────────

    [Fact]
    public void 開盤後兩次沒有報價而且判定停牌才確認_之後不再查詢()
    {
        var planner = Warmed();
        (Market, string)[] halted = [(Market.Twse, "1000")];

        // 盤前的空殼不算；只有一次也不算（MIS 偶爾會漏）。
        planner.Observe(Day, At(8, 59), halted, [], []);
        planner.Observe(Day, At(9, 2), halted, [], []);
        Assert.Empty(planner.ConfirmSuspended(["1000"]));

        // 查詢失敗不是「沒有報價」。
        planner.Observe(Day, At(9, 4), halted, [], halted);
        Assert.Empty(planner.ConfirmSuspended(["1000"]));

        planner.Observe(Day, At(9, 6).ToUniversalTime(), halted, [], []);
        Assert.Equal(["1000"], planner.ConfirmSuspended(["1000"]));
        Assert.Empty(planner.ConfirmSuspended(["1000"]));

        var plan = planner.Plan(At(9, 8), Stocks, Etfs, Tdrs, new HashSet<string> { "1000" });
        Assert.DoesNotContain("1000", plan.Stocks.Select(item => item.Ticker));
        Assert.DoesNotContain("1000", plan.Cold.Select(item => item.Ticker));
        Assert.DoesNotContain("1000", plan.CoreStocks!);

        // 停牌名單沿用，收盤也不必等它；換日重新判斷。
        Assert.Contains("1000", planner.AbsentTickers);
        Assert.Equal(Stocks.Length + Etfs.Length + Tdrs.Length - 1, planner.ClosingRemaining(At(13, 40)));
        planner.Observe(Day.AddDays(1), At(9, 0).AddDays(1), [], [], []);
        Assert.Empty(planner.SuspendedTickers);
    }

    [Fact]
    public void 沒讀到的熱門股在發布後優先補問()
    {
        var plan = Warmed().Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);

        var after = plan.AfterPublish(new HashSet<string> { "1005", "00601" });

        Assert.Equal(["1005", "00601"], after.Take(2).Select(item => item.Ticker));
        Assert.Equal([StockKind.CommonStock, StockKind.Etf], after.Take(2).Select(item => item.Kind));
        Assert.Equal(plan.Cold, after.Skip(2));
    }

    /// <summary>盤中換棒讀得到今天的快照：第一輪就只等熱門股，停牌的代號也要每輪都問。</summary>
    [Fact]
    public void 換棒後接續已發布的快照第一輪就分層()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        var quotes = Stocks.Concat(Etfs).Concat(Tdrs).Where(item => item.Ticker != "2950")
            .Select(item => item.Ticker == "2940"
                ? Quote(item.Ticker, at: At(10, 2)) with { QuotedAt = At(10, 2) }
                : Quote(item.Ticker, at: At(10, 20)));
        planner.Seed(Day, quotes, ["2950"], At(10, 20));

        var plan = planner.Plan(At(10, 30), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.False(plan.Full);
        Assert.Contains("2950", plan.Stocks.Select(item => item.Ticker));
        Assert.Equal("2940", plan.Cold[0].Ticker);
        Assert.Equal(TimeSpan.FromMinutes(28), plan.OldestColdAge);
    }

    // ───────── 收盤：熱門股收盤價先發布，每一檔都問過收盤價才收工 ─────────

    [Fact]
    public void 收盤先發布熱門股再補冷門股_全部問到才收工()
    {
        var planner = Warmed();

        // 13:30 的一輪：同樣只等熱門股。13:33 前問到的還不算收盤價。
        var early = planner.Plan(At(13, 30), Stocks, Etfs, Tdrs, NoHoldings);
        Assert.False(early.Full);
        ServeHot(planner, early, At(13, 30));
        planner.MarkPublished(early, At(13, 30));
        ServeCold(planner, early.Cold, At(13, 32));
        Assert.True(planner.ClosingPending(Day, At(13, 36)));

        var hot = planner.Plan(At(13, 34), Stocks, Etfs, Tdrs, NoHoldings);
        Assert.Equal(early.Total, hot.Total);
        ServeHot(planner, hot, At(13, 34));
        planner.MarkPublished(hot, At(13, 34));
        ServeCold(planner, hot.Cold.Take(500), At(13, 35));

        // 熱門股收盤價已發布：不再重問，只發布剛補到的，繼續補剩下的。
        Assert.True(planner.ClosingPending(Day, At(13, 36)));
        var rest = planner.Plan(At(13, 36), Stocks, Etfs, Tdrs, NoHoldings);
        Assert.Equal(0, rest.Total);
        Assert.False(rest.Full);
        Assert.Equal(hot.Cold.Count - 500, rest.Cold.Count);
        planner.MarkPublished(rest, At(13, 36));
        ServeCold(planner, rest.Cold, At(13, 38));

        // 全部問到了，但還沒發布：要再跑一輪才能收工。
        Assert.Equal(0, planner.ClosingRemaining(At(13, 38)));
        Assert.True(planner.ClosingPending(Day, At(13, 38)));
        var last = planner.Plan(At(13, 38), Stocks, Etfs, Tdrs, NoHoldings);
        Assert.Empty(last.Cold);
        planner.MarkPublished(last, At(13, 38));
        Assert.False(planner.ClosingPending(Day, At(13, 39)));
    }

    /// <summary>舊版的漏洞：前一輪拖過 13:35，就看到「已過收盤時間」而不收最後一輪。</summary>
    [Fact]
    public void 前一輪拖過一點三十五分仍要收最後一輪_最晚到一點五十分()
    {
        var planner = Warmed();
        planner.Plan(At(13, 28), Stocks, Etfs, Tdrs, NoHoldings);

        Assert.True(planner.ClosingPending(Day, At(13, 41)));
        Assert.False(planner.ClosingPending(Day, At(13, 50)));
        // 今天沒有開盤（資料停在前一個交易日）就不必等收盤價。
        Assert.False(planner.ClosingPending(Day.AddDays(1), At(13, 41)));
        Assert.False(new IntradayRefreshPlanner(enabled: false).ClosingPending(Day, At(13, 41)));
    }

    [Theory]
    [InlineData("10:00:00", "10:00:40", "10:02:00")] // 趕得上：用完這一輪剩下的時間
    [InlineData("09:59:59", "10:01:00", "10:02:00")] // 剛好剩 60 秒
    [InlineData("10:00:00", "10:01:20", "10:03:00")] // 剩不到 60 秒：給滿再對齊整分鐘
    [InlineData("10:00:00", "10:04:00", "10:05:00")] // 已經超時
    [InlineData("10:00:00", "10:04:10", "10:06:00")]
    public void 冷門股至少分到六十秒而且到整分鐘就停(string started, string published, string until)
    {
        DateTimeOffset On(string clock) => new(Day.ToDateTime(TimeOnly.Parse(clock)), Taipei);

        Assert.Equal(On(until), CollectionSchedule.ColdPhaseEnd(On(started), On(published)));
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
            var hot = plan.Stocks.Concat(plan.Etfs).Select(item => item.Ticker).ToHashSet();

            Assert.Contains("2999", hot);
            Assert.Contains("1999", hot);
            Assert.Contains("00899", hot);
            Assert.Equal(3, plan.HoldingCount);

            ServeHot(planner, plan, now);
            now = now.AddMinutes(2);
        }
    }

    [Fact]
    public void 漲跌幅達五趴的冷門股升到熱門層()
    {
        var planner = Warmed(changeOf: ticker => ticker == "2900" ? -6.2m : ticker == "2901" ? 4.9m : 0m);

        var plan = planner.Plan(At(9, 2), Stocks, Etfs, Tdrs, NoHoldings);
        var hot = plan.Stocks.Select(item => item.Ticker).ToHashSet();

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

        Assert.Contains("2950", plan.Stocks.Select(item => item.Ticker));
    }

    /// <summary>09:00 那輪常在 08:59:59.98 醒來，今天的成交值也全是 0：仍要分層，並用前一日成交值排熱門。</summary>
    [Fact]
    public void 開盤那輪用前一交易日的成交值決定熱門()
    {
        var planner = new IntradayRefreshPlanner(enabled: true);
        var quotes = Stocks.Concat(Etfs).Concat(Tdrs)
            .Select(item => Quote(item.Ticker) with { EstimatedTradingValue = 0m }).ToArray();
        planner.Observe(Day, At(8, 58), [.. Stocks, .. Etfs, .. Tdrs], quotes, []);
        planner.SeedPreviousDay(Stocks.Select((item, index) => (item.Ticker, Value: (decimal)index))
            .ToDictionary(item => item.Ticker, item => item.Value));

        var plan = planner.Plan(At(8, 59, 59).AddMilliseconds(980), Stocks, Etfs, Tdrs, NoHoldings);
        Assert.False(plan.Full);
        Assert.Equal(Stocks.TakeLast(IntradayRefreshPlanner.HotStockCount), plan.Stocks);

        // 09:30 起只看今天的成交值。
        Assert.Empty(planner.Plan(At(9, 30), Stocks, Etfs, Tdrs, NoHoldings).Stocks);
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

    /// <summary>分層輪的發布分母就是這輪每一檔都問了的核心熱門個股（成交值前段與持倉），不含冷門股。</summary>
    [Fact]
    public void 分層輪的發布門檻只看核心熱門個股()
    {
        var planner = Warmed();
        var holdings = new HashSet<string> { "2999" };

        var plan = planner.Plan(At(10, 0), Stocks, Etfs, Tdrs, holdings);
        var gate = planner.PublishGateStocks(plan, Stocks, holdings);

        Assert.False(plan.Full);
        Assert.Equal(IntradayRefreshPlanner.HotStockCount + 1, gate.Count);
        Assert.Contains("2999", gate);
        Assert.DoesNotContain(Stocks[IntradayRefreshPlanner.HotStockCount].Ticker, gate);
        var askedHot = plan.Stocks.Select(item => item.Ticker).ToHashSet();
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
        planner.Observe(Day, At(10, 30), plan.Stocks, [.. received.Select(item => Quote(item.Ticker, at: At(10, 30)))], failed);

        var gate = planner.PublishGateStocks(plan, Stocks, NoHoldings);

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

    /// <summary>2026-12-22 實測：（開盤後第幾分鐘起，MIS 每秒答幾檔）。</summary>
    private static readonly (int Minute, double Rate)[] SpeedsOn1222 =
    [
        (0, 3.5), (7, 1.6), (16, 2.1), (32, 2.3), (44, 4.2), (50, 4.8), (56, 5.7), (60, 2.2), (68, 3.3), (78, 2.6),
        (98, 4.0), (105, 4.9), (110, 4.0), (115, 8.8), (120, 5.5), (123, 3.9), (127, 6.8), (130, 3.0), (135, 5.8),
        (139, 9.8), (141, 4.5), (144, 8.2), (146, 1.8), (153, 6.6), (156, 10.0), (160, 5.6), (163, 12.2), (165, 6.2),
        (168, 2.6), (174, 7.3), (179, 2.5), (184, 4.1), (188, 8.0), (196, 9.5), (198, 4.7), (202, 3.5), (206, 5.5),
        (210, 2.3), (216, 9.0), (226, 6.8), (229, 14.4), (231, 4.8), (234, 8.7), (240, 4.1), (244, 2.3), (250, 3.8),
        (256, 2.1), (268, 4.6), (273, 22)
    ];

    /// <summary>2026-12-23 實測，熱門與冷門階段各一筆。這天 MIS 特別慢，畫面資料實際最舊 17.2 分鐘、超過 10 分鐘 17 次。</summary>
    private static readonly (double Minute, double Rate)[] SpeedsOn1223 =
    [
        (0, 7.6), (1.3, 8.2), (3, 1.8), (9.8, 1.5), (11, 2), (15, 4.5), (17, 2.7), (20.1, 2.8), (22, 2.8),
        (24.9, 1.8), (26, 2.4), (29.5, 2), (31, 1.9), (35.6, 1.8), (37, 2.8), (40.2, 2.3), (42, 1.5), (47.2, 1.6),
        (49, 4.4), (50.8, 3.2), (52, 4.7), (53.7, 6.9), (55, 4.7), (56.8, 6.9), (58, 2.4), (61.4, 2), (63, 2.6),
        (66.3, 2.7), (68, 2.1), (72.1, 4.7), (74, 1.5), (79.5, 2.3), (81, 1.8), (85.7, 1.3), (87, 1.2), (94.1, 2.7),
        (96, 1), (104.2, 1.6), (106, 1.2), (112.9, 3), (114, 1.6), (119.3, 2.2), (121, 1.8), (126, 2.2), (127, 2.2),
        (131, 0.8), (132, 1.3), (138.8, 4.6), (140, 3.6), (142.5, 10), (144, 9.8), (145, 7.8), (147, 14.1), (147.8, 6.8),
        (149, 10.9), (149.9, 3.3), (154.3, 1.2), (160, 5.4), (162, 6.1), (163.2, 2.4), (165.7, 2), (169.3, 6.4), (171, 8.8),
        (171.9, 6.2), (173, 9.8), (173.8, 8.5), (175, 12.1), (175.7, 5.6), (177, 3.2), (179.8, 4.7), (181, 3.8), (183.4, 4.5),
        (185, 8.6), (186.1, 6.8), (188, 5.7), (189.7, 2.5), (191, 5.3), (192.8, 2.7), (194, 5.5), (195.7, 3.4), (197, 1.8),
        (201.8, 0.7), (203, 3), (206, 5.7), (207, 9.2), (208.1, 9.9), (210, 4.7), (211.9, 2.6), (213, 2.4), (216.7, 8.3),
        (218, 7.1), (219.3, 5.2), (221, 1.5), (226.8, 9.2), (228, 6.2), (229.6, 4.7), (231, 2.3), (234.8, 4.3), (236, 2.5),
        (239.6, 5.8), (241, 1.1), (249.1, 4.7), (251, 2.9), (254.1, 6.1), (256, 1.5), (262.1, 2.1), (264, 3.2), (266.8, 5),
        (268, 2.3), (271.9, 5.2), (276.2, 14.3), (278.1, 36.8), (273, 22)
    ];

    /// <summary>
    /// 用 12/23 的速度重跑：熱門層含大漲大跌約 500 檔。<paramref name="slowMode"/> = false 是改版前（不回報速度）。
    /// </summary>
    [Theory]
    [InlineData(false, 13, 30)]
    [InlineData(true, 0, 5)]
    public void 十二月二十三日的速度重跑_縮小熱門層後很少超過十分鐘(bool slowMode, int minOver, int maxOver)
    {
        var movers = Stocks.Skip(400).Take(100).Select(item => item.Ticker).ToHashSet();
        decimal Change(string ticker) => movers.Contains(ticker) ? 6m : 0m;
        var planner = Warmed(Change);
        var open = At(9, 0);
        var now = At(9, 3);
        var shown = new List<(DateTimeOffset Started, DateTimeOffset Published)>();
        var slowRounds = 0;
        var oldestCold = TimeSpan.Zero;

        double Rate(DateTimeOffset at) => SpeedsOn1223.Last(entry => entry.Minute <= (at - open).TotalMinutes).Rate;

        DateTimeOffset Ask(DateTimeOffset from, double count)
        {
            while (count > 0.001)
            {
                var step = Math.Min(5, count / Rate(from));
                count -= step * Rate(from);
                from = from.AddSeconds(step);
            }

            return from;
        }

        while (now < At(13, 30))
        {
            var plan = planner.Plan(now, Stocks, Etfs, Tdrs, NoHoldings);
            oldestCold = plan.OldestColdAge > oldestCold ? plan.OldestColdAge : oldestCold;
            slowRounds += plan.Reason.Contains("MIS 變慢", StringComparison.Ordinal) ? 1 : 0;
            var answered = Ask(now, plan.Total);
            ServeHot(planner, plan, now, Change);
            var published = answered.AddSeconds(9);
            shown.Add((now, published));
            var until = CollectionSchedule.ColdPhaseEnd(now, published);
            var clock = published;
            var count = 0;

            foreach (var batch in plan.Cold.Chunk(50))
            {
                var done = Ask(clock, batch.Length).AddSeconds(0.3);

                if (done > until)
                {
                    break;
                }

                (Market, string)[] asked = [.. batch.Select(item => (item.Market, item.Ticker))];
                planner.ObserveCold(Day, done, asked, [.. asked.Select(item => Quote(item.Item2, Change(item.Item2), done))], []);
                clock = done;
                count += batch.Length;
            }

            if (slowMode)
            {
                planner.ObserveSpeed(plan.Total, answered - now);
                planner.ObserveSpeed(count, until - published);
            }

            now = until;
        }

        var ages = shown.Zip(shown.Skip(1), (current, next) => (next.Published - current.Started).TotalMinutes).ToArray();
        var over = ages.Count(age => age > 10);
        output.WriteLine($"縮小熱門層 {slowMode}：發布 {shown.Count} 次（縮小 {slowRounds} 次）、畫面資料最舊 {ages.Max():0.0} 分鐘、"
            + $"超過 10 分鐘 {over} 次、冷門股最久 {oldestCold.TotalMinutes:0} 分鐘。");
        Assert.InRange(over, minOver, maxOver);
    }

    /// <summary>
    /// 一整個交易時段的模擬：發布前只問熱門層，發布與其他工作 9 秒，之後照真正的時鐘規則問冷門股、到點就停。
    /// 畫面上的資料最舊幾分鐘 = 下一次發布的時間 − 這一輪開始的時間；超過 10 分鐘網站才會出現黃條。
    /// <paramref name="symbolsPerSecond"/> 為 0 代表用 2026-12-22 的實測速度重跑。
    /// </summary>
    [Theory]
    [InlineData(0, 10.0, 60)]
    [InlineData(2.1, 10.0, 60)]
    [InlineData(4.0, 6.0, 30)]
    [InlineData(9.0, 4.0, 10)]
    public void 整個交易時段熱門股不受冷門股拖累而且收盤前每一檔都問到(
        double symbolsPerSecond, double maxShownAgeMinutes, double maxColdAgeMinutes)
    {
        var planner = Warmed();
        var open = At(9, 0);
        var now = open;
        var served = new Dictionary<string, DateTimeOffset>();
        var coldAge = TimeSpan.Zero;
        var publications = new List<(DateTimeOffset Started, DateTimeOffset Published)>();

        double Rate(DateTimeOffset at) => symbolsPerSecond > 0
            ? symbolsPerSecond
            : SpeedsOn1222.Last(entry => entry.Minute <= (at - open).TotalMinutes).Rate;

        DateTimeOffset Ask(DateTimeOffset from, double count)
        {
            while (count > 0.001)
            {
                var step = Math.Min(5, count / Rate(from));
                count -= step * Rate(from);
                from = from.AddSeconds(step);
            }

            return from;
        }

        while (true)
        {
            var plan = planner.Plan(now, Stocks, Etfs, Tdrs, NoHoldings);
            Assert.False(plan.Full);
            ServeHot(planner, plan, now);

            foreach (var item in plan.Hot)
            {
                served[item.Ticker] = now;
            }

            var published = Ask(now, plan.Total).AddSeconds(9);
            planner.MarkPublished(plan, now);
            publications.Add((now, published));

            var until = CollectionSchedule.ColdPhaseEnd(now, published);
            var clock = published;

            foreach (var batch in plan.Cold.Chunk(50))
            {
                var done = Ask(clock, batch.Length).AddSeconds(0.3);

                if (done > until)
                {
                    break;
                }

                foreach (var item in batch)
                {
                    var before = served.GetValueOrDefault(item.Ticker, At(8, 58));
                    coldAge = done - before > coldAge ? done - before : coldAge;
                    served[item.Ticker] = done;
                }

                ServeCold(planner, batch, done);
                clock = done;
            }

            now = until;

            if (TimeOnly.FromDateTime(now.DateTime) > CollectionSchedule.IntradayEnd && !planner.ClosingPending(Day, now))
            {
                break;
            }
        }

        var ages = publications.Zip(publications.Skip(1), (shown, next) => next.Published - shown.Started).ToArray();
        output.WriteLine($"速度 {symbolsPerSecond:0.0}：發布 {publications.Count} 次、畫面資料最舊 {ages.Max().TotalMinutes:0.0} 分鐘、"
            + $"超過 10 分鐘 {ages.Count(age => age > TimeSpan.FromMinutes(10))} 次；冷門股兩次問到最久隔 {coldAge.TotalMinutes:0.0} 分鐘；"
            + $"最後一次發布 {publications[^1].Published:HH:mm:ss}、沒問到收盤價 {planner.ClosingRemaining(now)} 檔。");
        Assert.True(ages.Max().TotalMinutes <= maxShownAgeMinutes, $"畫面最舊 {ages.Max().TotalMinutes:0.0} 分鐘。");
        Assert.True(coldAge.TotalMinutes <= maxColdAgeMinutes, $"冷門股最久 {coldAge.TotalMinutes:0.0} 分鐘才再問到。");
        Assert.True(TimeOnly.FromDateTime(now.DateTime) < IntradayRefreshPlanner.ClosingDeadline.AddMinutes(5));

        // 收盤後 MIS 恢復正常速度（12/22 實測每秒約 22 檔）時，每一檔都要拿到收盤價。
        if (symbolsPerSecond is 0 or > 5)
        {
            Assert.Equal(0, planner.ClosingRemaining(now));
        }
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
        ServeHot(planner, plan, t0, changeOf);
        return planner;
    }

    private static void ServeHot(
        IntradayRefreshPlanner planner,
        IntradayRefreshPlan plan,
        DateTimeOffset at,
        Func<string, decimal>? changeOf = null)
    {
        foreach (var list in new[] { plan.Stocks, plan.Etfs, plan.Tdrs })
        {
            planner.Observe(Day, at, list, [.. list.Select(item => Quote(item.Ticker, changeOf?.Invoke(item.Ticker), at))], []);
        }
    }

    private static void ServeCold(IntradayRefreshPlanner planner, IEnumerable<IntradayColdTicker> cold, DateTimeOffset at)
    {
        (Market, string)[] asked = [.. cold.Select(item => (item.Market, item.Ticker))];
        planner.ObserveCold(Day, at, asked, [.. asked.Select(item => Quote(item.Item2, at: at))], []);
    }

    // 成交值是今天的累計：同一檔越晚問到越大。給了時間就照正式的量能曲線累計，名次才不會因為問到的先後而改變。
    private static IntradayQuote Quote(string ticker, decimal? change = 0m, DateTimeOffset? at = null)
    {
        var rank = Ranks.GetValueOrDefault(ticker, -1);
        var elapsed = at is { } time
            ? (decimal)Math.Max(0.05, IntradayTurnoverCalibration.Fallback.FractionAt(TimeOnly.FromDateTime(time.DateTime)))
            : 1m;

        return new IntradayQuote
        {
            Market = Market.Twse,
            Ticker = ticker,
            Name = ticker,
            Price = 10m,
            PriceSource = IntradayPriceSource.LastTrade,
            TradingVolume = 1000m,
            EstimatedTradingValue = (rank < 0 ? 1m : 1_000_000m - rank) * elapsed,
            ChangePercent = change
        };
    }
}
