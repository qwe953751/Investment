using Invest.Web.Domain.Stocks;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.MarketData.Intraday;

namespace Invest.Web.Tests;

/// <summary>
/// 2026-10-05 盤中 125 輪裡有 30 輪整輪作廢：全市場分十四批請求，任何一批重試三次仍失敗，
/// 整輪 2,400 檔就全部丟掉，最長一次畫面停了 12 分鐘。失敗是 MIS 一陣子的內部錯誤，
/// 那一批的報價其實只是「晚了一兩輪」。這裡釘住沿用上一輪報價補洞的規則，
/// 以及補不齊時照舊作廢（補洞不能掩蓋真正的故障）。
/// </summary>
public class IntradayCarryForwardTests
{
    private static readonly DateOnly Day = new(2026, 10, 6);
    private static readonly DateTimeOffset T0 = new(2026, 10, 6, 9, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void 沒有缺席的代號時原樣回傳()
    {
        var carry = new IntradayCarryForward();
        var fresh = Quotes(1101, 1102);

        var result = carry.Complete("stock", Day, T0, fresh, [], required: true);

        Assert.Same(fresh, result);
    }

    [Fact]
    public void 缺席的代號沿用上一輪剛收到的報價()
    {
        var carry = new IntradayCarryForward();
        var first = Quotes(1101, 1102, 1103, 1104);
        carry.Complete("stock", Day, T0, first, [], required: true);

        // 第二輪 1103、1104 那一批失敗。
        var second = Quotes(1101, 1102);
        var missing = Missing(1103, 1104);

        var result = carry.Complete("stock", Day, T0.AddMinutes(2), second, missing, required: true);

        Assert.Equal(4, result.Count);
        // 補進來的就是上一輪原本那兩筆，一個數字都沒有被改。
        Assert.Equal(first[2] with { QuotedAt = T0 }, result.Single(quote => quote.Ticker == "1103"));
        Assert.Equal(first[3] with { QuotedAt = T0 }, result.Single(quote => quote.Ticker == "1104"));
    }

    [Fact]
    public void 超過可沿用的時間就不補而且必要時整輪作廢()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103, 1104), [], required: true);

        var tooLate = T0 + IntradayCarryForward.MaxAge + TimeSpan.FromSeconds(1);

        Assert.Throws<InvalidOperationException>(
            () => carry.Complete("stock", Day, tooLate, Quotes(1101, 1102), Missing(1103, 1104), required: true));
    }

    /// <summary>第一輪、或換棒重啟後的第一輪，沒有任何上一輪可以沿用，要維持原本「寧可少一輪」的行為。</summary>
    [Fact]
    public void 沒有上一輪可沿用時必要的那一路照舊作廢()
    {
        var carry = new IntradayCarryForward();

        var exception = Assert.Throws<InvalidOperationException>(
            () => carry.Complete("stock", Day, T0, Quotes(1101, 1102), Missing(1103, 1104), required: true));

        Assert.Contains("不寫入", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void 額外資料源補不齊時只是少那幾檔而不丟例外()
    {
        var carry = new IntradayCarryForward();
        var fresh = Quotes(900, 901);

        var result = carry.Complete("stock", Day, T0, fresh, Missing(902, 903), required: false);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void 缺席的代號只要九成補得到就算過_停牌個股本來就沒有報價可補()
    {
        var carry = new IntradayCarryForward();
        var all = Enumerable.Range(2000, 150).ToArray();

        // 上一輪：150 檔裡有 10 檔（約 6.7%）停牌，本來就沒有報價。
        carry.Complete("stock", Day, T0, Quotes([.. all.Skip(10)]), [], required: true);

        // 這一輪整批失敗：150 檔缺席，其中 140 檔補得到。
        var result = carry.Complete(
            "stock",
            Day, T0.AddMinutes(2), [], Missing([.. all]), required: true);

        Assert.Equal(140, result.Count);
    }

    [Fact]
    public void 補得到的比例太低就整輪作廢()
    {
        var carry = new IntradayCarryForward();
        var all = Enumerable.Range(2000, 150).ToArray();

        // 上一輪只收到其中 100 檔：補得到 100/150 = 67%，低於九成。
        carry.Complete("stock", Day, T0, Quotes([.. all.Take(100)]), [], required: true);

        Assert.Throws<InvalidOperationException>(
            () => carry.Complete("stock", Day, T0.AddMinutes(2), [], Missing([.. all]), required: true));
    }

    [Fact]
    public void 換交易日就不能拿昨天的報價來補()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102), [], required: true);

        var nextDay = Day.AddDays(1);

        Assert.Throws<InvalidOperationException>(
            () => carry.Complete("stock", nextDay, T0.AddHours(24), [], Missing(1101, 1102), required: true));
        Assert.Equal(0, carry.TrackedCount);
    }

    [Fact]
    public void 同一檔另一批已經有新鮮報價時以新鮮的為準()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101), [], required: true);

        var fresh = Quotes(1101);
        var result = carry.Complete("stock", Day, T0.AddMinutes(2), fresh, Missing(1101), required: true);

        Assert.Same(fresh[0], Assert.Single(result));
    }

    [Fact]
    public void 第一批失敗而沒有指數時沿用剛收到的指數()
    {
        var carry = new IntradayCarryForward();
        carry.CompleteIndices(Day, T0, [Index(Market.Twse, 100m), Index(Market.Tpex, 200m)]);

        var result = carry.CompleteIndices(Day, T0.AddMinutes(2), []);

        Assert.Equal(2, result.Count);
        Assert.Equal(100m, result.Single(index => index.Market == Market.Twse).Value);
        Assert.Equal(200m, result.Single(index => index.Market == Market.Tpex).Value);
    }

    [Fact]
    public void 指數太舊或換日就不沿用()
    {
        var carry = new IntradayCarryForward();
        carry.CompleteIndices(Day, T0, [Index(Market.Twse, 100m), Index(Market.Tpex, 200m)]);

        Assert.Empty(carry.CompleteIndices(Day, T0 + IntradayCarryForward.MaxAge + TimeSpan.FromSeconds(1), []));
        Assert.Empty(carry.CompleteIndices(Day.AddDays(1), T0.AddHours(24), []));
    }

    [Fact]
    public void 新收到的指數優先於舊的()
    {
        var carry = new IntradayCarryForward();
        carry.CompleteIndices(Day, T0, [Index(Market.Twse, 100m), Index(Market.Tpex, 200m)]);

        var result = carry.CompleteIndices(Day, T0.AddMinutes(2), [Index(Market.Twse, 101m)]);

        Assert.Equal(101m, result.Single(index => index.Market == Market.Twse).Value);
        Assert.Equal(200m, result.Single(index => index.Market == Market.Tpex).Value);
    }

    /// <summary>
    /// 補進來的是 MIS 原始報價（累計量沒變），逐輪累加金額因此視為「這段時間沒有新成交」；
    /// 下一輪新鮮資料回來時，新增的量一次用當時的價補上，金額不會少算也不會重複算。
    /// </summary>
    [Fact]
    public void 補洞的那一輪金額不動而且下一輪把增量補上()
    {
        var carry = new IntradayCarryForward();
        var accumulator = new IntradayTurnoverAccumulator();

        // 第一輪：價 100、累計 1000 股（開盤到現在整段用現價計價）。
        var round1 = carry.Complete("stock", Day, T0, [Quote("1101", 100m, 1000m)], [], required: true);
        var value1 = accumulator.Apply(Day, round1).Single().EstimatedTradingValue;
        Assert.Equal(100_000m, value1);

        // 第二輪：這一檔那一批失敗，沿用上一輪（價 100、累計 1000 股）→ 金額不動。
        var round2 = carry.Complete(
            "stock",
            Day, T0.AddMinutes(2), [], Missing(1101), required: true);
        var value2 = accumulator.Apply(Day, round2).Single().EstimatedTradingValue;
        Assert.Equal(value1, value2);

        // 第三輪：新鮮資料回來，價 110、累計 3000 股 → 新增的 2000 股用 110 計價。
        var round3 = carry.Complete(
            "stock",
            Day, T0.AddMinutes(4), [Quote("1101", 110m, 3000m)], [], required: true);
        var value3 = accumulator.Apply(Day, round3).Single().EstimatedTradingValue;
        Assert.Equal(100_000m + 2000m * 110m, value3);
    }

    // ───────── 悄悄消失：上一輪還有、這一輪沒有，而且不在整批失敗的清單裡 ─────────
    //
    // 2026-10-06 實測：MIS 回應正常（沒有任何批次失敗），但有五輪少了 121 檔個股。
    // 原本只有 80% 的整體健康門檻擋得住大範圍缺漏，小於兩成的缺漏會被默默寫進快照。

    [Fact]
    public void 悄悄少了幾檔時沿用上一輪的報價()
    {
        var carry = new IntradayCarryForward();
        var first = Quotes(1101, 1102, 1103, 1104, 1105, 1106, 1107, 1108, 1109, 1110);
        carry.Complete("stock", Day, T0, first, [], required: true);

        // 第二輪回應正常、沒有任何批次失敗，但 1109、1110 沒有出現。
        var second = Quotes(1101, 1102, 1103, 1104, 1105, 1106, 1107, 1108);
        var result = carry.Complete("stock", Day, T0.AddMinutes(2), second, [], required: true);

        Assert.Equal(10, result.Count);
        Assert.Equal(first[8] with { QuotedAt = T0 }, result.Single(quote => quote.Ticker == "1109"));
        Assert.Equal(first[9] with { QuotedAt = T0 }, result.Single(quote => quote.Ticker == "1110"));
        Assert.Equal(new IntradayCarryForward.CarryReport(0, 0, 2, 2), carry.LastReport);
    }

    [Fact]
    public void 一次消失超過兩成五代表MIS大範圍異常不補()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103, 1104, 1105, 1106, 1107, 1108, 1109, 1110), [], required: true);

        // 十檔裡一次少三檔（30%）：不補，讓整體健康門檻去判斷。
        var result = carry.Complete(
            "stock", Day, T0.AddMinutes(2), Quotes(1101, 1102, 1103, 1104, 1105, 1106, 1107), [], required: true);

        Assert.Equal(7, result.Count);
        Assert.Equal(new IntradayCarryForward.CarryReport(0, 0, 3, 0), carry.LastReport);
    }

    [Fact]
    public void 悄悄消失超過沿用上限就不再補()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103, 1104, 1105, 1106, 1107, 1108, 1109, 1110), [], required: true);

        var tooLate = T0 + IntradayCarryForward.MaxAge + TimeSpan.FromSeconds(1);
        var result = carry.Complete(
            "stock", Day, tooLate, Quotes(1101, 1102, 1103, 1104, 1105, 1106, 1107, 1108, 1109), [], required: true);

        Assert.Equal(9, result.Count);
        Assert.Equal(0, carry.LastReport.Vanished);
    }

    /// <summary>停牌個股本來就從來沒有報價，不能被當成「消失」而憑空補出來。</summary>
    [Fact]
    public void 從來沒有出現過的代號不會被補()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103), [], required: true);

        var result = carry.Complete("stock", Day, T0.AddMinutes(2), Quotes(1101, 1102, 1103), [], required: true);

        Assert.Equal(3, result.Count);
        Assert.Equal(default, carry.LastReport);
    }

    /// <summary>ETF 沒有出現在個股那一路的回應裡是正常的，不同群組不能互相補。</summary>
    [Fact]
    public void 不同群組各自比較不會互相補()
    {
        var carry = new IntradayCarryForward();
        var etfs = Enumerable.Range(0, 8).Select(i => Quote($"0050{i}", 10m, 1000m)).ToArray();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103, 1104), [], required: true);
        carry.Complete("etf", Day, T0, etfs, [], required: false);

        // 第二輪：個股完整，ETF 少了最後一檔。
        var stockResult = carry.Complete("stock", Day, T0.AddMinutes(2), Quotes(1101, 1102, 1103, 1104), [], required: true);
        Assert.Equal(4, stockResult.Count);
        Assert.Equal(default, carry.LastReport);

        var etfResult = carry.Complete("etf", Day, T0.AddMinutes(2), [.. etfs.Take(7)], [], required: false);
        Assert.Equal(8, etfResult.Count);
        Assert.Equal(etfs[7] with { QuotedAt = T0 }, etfResult.Single(quote => quote.Ticker == "00507"));
        Assert.Equal(1, carry.LastReport.CarriedVanished);
    }

    [Fact]
    public void 整批失敗與悄悄消失可以同時發生各自計算()
    {
        var carry = new IntradayCarryForward();
        var all = Enumerable.Range(2000, 40).ToArray();
        carry.Complete("stock", Day, T0, Quotes(all), [], required: true);

        // 第二輪：2000–2004 整批失敗（列在 missing），另外 2039 悄悄消失。
        var fresh = Quotes([.. all.Skip(5).Take(34)]);
        var result = carry.Complete("stock", Day, T0.AddMinutes(2), fresh, Missing([.. all.Take(5)]), required: true);

        Assert.Equal(40, result.Count);
        Assert.Equal(new IntradayCarryForward.CarryReport(5, 5, 1, 1), carry.LastReport);
    }

    // ───────── 2026-12-18：沿用上限 15 分鐘、連續失敗不補、分層抓取的排程沿用 ─────────

    /// <summary>
    /// 12/17 開盤後每輪 8 分鐘以上，舊的 5 分鐘上限讓任何一批失敗都「補回 0 檔」而整輪不發布
    /// （量能曲線 10:27→11:14 空了 47 分鐘）。上一輪只隔 8～14 分鐘時要補得到。
    /// </summary>
    [Fact]
    public void 上一輪隔了十九分鐘仍然補得到()
    {
        // 2026-12-21 使用者定案：沿用上限 15 → 20 分鐘。
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103, 1104), [], required: true);

        var result = carry.Complete(
            "stock", Day, T0.AddMinutes(19), Quotes(1101, 1102), Missing(1103, 1104), required: true);

        Assert.Equal(4, result.Count);
        Assert.Equal(TimeSpan.FromMinutes(20), IntradayCarryForward.MaxAge);
    }

    /// <summary>
    /// 同一檔連續兩次被問都整批失敗就不算補回：持續故障要現形。但最後報價留在快照裡並標示時間，
    /// 不從排行消失（2026-12-23 使用者定案，當天 10:35 那一輪少了 95 檔）。
    /// </summary>
    [Fact]
    public void 連續第二次整批失敗保留最後報價但不算補回()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103), [], required: false);

        var second = carry.Complete("stock", Day, T0.AddMinutes(2), Quotes(1101, 1102), Missing(1103), required: false);
        Assert.Equal(3, second.Count);

        var third = carry.Complete("stock", Day, T0.AddMinutes(4), Quotes(1101, 1102), Missing(1103), required: false);
        Assert.Equal(3, third.Count);
        Assert.Equal(T0, third.Single(quote => quote.Ticker == "1103").QuotedAt);
        Assert.Equal(new IntradayCarryForward.CarryReport(1, 0, 0, 0, KeptMissing: 1), carry.LastReport);
        Assert.Equal(["1103"], carry.KeptFailures);

        // 收到新鮮報價就重新起算。
        carry.Complete("stock", Day, T0.AddMinutes(6), Quotes(1101, 1102, 1103), [], required: false);
        var fifth = carry.Complete("stock", Day, T0.AddMinutes(8), Quotes(1101, 1102), Missing(1103), required: false);
        Assert.Equal(3, fifth.Count);
        Assert.Empty(carry.KeptFailures);
    }

    [Fact]
    public void 分層抓取沒排到的代號沿用最後一次的報價而不算悄悄消失()
    {
        var carry = new IntradayCarryForward();
        var first = Quotes(1101, 1102, 1103, 1104, 1105, 1106, 1107, 1108, 1109, 1110);
        carry.Complete("stock", Day, T0, first, [], required: true);

        // 這一輪只問 1101、1102，其餘八檔（80%，遠超過「消失 25% 不補」）沿用。
        var requested = new HashSet<string> { "1101", "1102" };
        var result = carry.Complete(
            "stock", Day, T0.AddMinutes(2), Quotes(1101, 1102), [], required: true, requested);

        Assert.Equal(10, result.Count);
        Assert.Equal(first[9] with { QuotedAt = T0 }, result.Single(quote => quote.Ticker == "1110"));
        Assert.Equal(new IntradayCarryForward.CarryReport(0, 0, 0, 0, 8, 8), carry.LastReport);
        Assert.Equal(0, carry.LastReport.Expired);
    }

    [Fact]
    public void 沒排到又超過沿用上限的報價仍保留並標示時間_只記為過期()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103), [], required: true);
        carry.Complete("stock", Day, T0.AddMinutes(10), Quotes(1101, 1102), [], required: true,
            new HashSet<string> { "1101", "1102" });

        var late = T0 + IntradayCarryForward.MaxAge + TimeSpan.FromSeconds(1);
        var result = carry.Complete("stock", Day, late, Quotes(1101, 1102), [], required: true,
            new HashSet<string> { "1101", "1102" });

        Assert.Equal(3, result.Count);
        Assert.Equal(T0, result.Single(quote => quote.Ticker == "1103").QuotedAt);
        Assert.Equal(1, carry.LastReport.Expired);
    }

    /// <summary>發布後才問到的冷門股，下一次發布就要帶上新報價，時間是問到的那一刻。</summary>
    [Fact]
    public void 發布後問到的冷門股在下一次發布帶上()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103), [], required: false);
        var updated = Quote("1103", 99m, 5000m);
        carry.Absorb("stock", Day, T0.AddMinutes(4), [updated]);

        var result = carry.Complete("stock", Day, T0.AddMinutes(5), Quotes(1101, 1102), [], required: false,
            new HashSet<string> { "1101", "1102" });

        Assert.Equal(updated with { QuotedAt = T0.AddMinutes(4) }, result.Single(quote => quote.Ticker == "1103"));
        Assert.Equal(0, carry.LastReport.Expired);
    }

    /// <summary>熱門股失敗一次、發布後補問成功，下一輪再失敗就不算「連續兩次」，仍可沿用。</summary>
    [Fact]
    public void 發布後補問成功會清掉連續失敗()
    {
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102), [], required: false);
        carry.Complete("stock", Day, T0.AddMinutes(2), Quotes(1101), Missing(1102), required: false);
        carry.Absorb("stock", Day, T0.AddMinutes(3), Quotes(1102));

        Assert.Equal(2, carry.Complete("stock", Day, T0.AddMinutes(4), Quotes(1101), Missing(1102), required: false).Count);
    }

    /// <summary>
    /// 盤中換棒：快照裡的基準價與漲跌已經換算過權息。放回來時要還原成 MIS 的昨收，
    /// 後面的權息計算才不會重複換算；報價時間要保留原本的。
    /// </summary>
    [Fact]
    public void 接續快照時還原成昨收而且保留報價時間()
    {
        var carry = new IntradayCarryForward();
        var published = Quote("1101", 95m, 1000m) with
        {
            RawPreviousClose = 100m, ReferencePrice = 90m, ChangePercent = 5.56m, WeeklyChangePercent = 3m,
            MonthlyChangePercent = 4m, YearToDateChangePercent = 5m, AdjustmentFactor = 0.9m, QuotedAt = T0.AddMinutes(-7)
        };

        Assert.Equal(2, carry.Seed("stock", Day, [published, Quote("1102", 10m, 1m)], T0));
        Assert.Equal(0, carry.Seed("stock", Day, [published], T0));
        var result = carry.Complete("stock", Day, T0.AddMinutes(2), [], [], required: false, new HashSet<string>());

        Assert.Equal(
            Quote("1101", 95m, 1000m) with
            {
                RawPreviousClose = 100m, ReferencePrice = 100m, ChangePercent = -5m, QuotedAt = T0.AddMinutes(-7)
            },
            result.Single(quote => quote.Ticker == "1101"));
        Assert.Equal(T0, result.Single(quote => quote.Ticker == "1102").QuotedAt);
    }

    /// <summary>過期的冷門股留在快照裡，但不能讓量能曲線誤以為全市場都是新的。</summary>
    [Fact]
    public void 過期報價不算進全市場齊全()
    {
        var coverage = new IntradayStockCoverage(2000, 2000,
            new IntradayCarryForward.CarryReport(0, 0, 0, 0, 1500, 1000), Asked: 500,
            Hot: new IntradayHotCoverage(400, 400, 0, 0));

        Assert.True(coverage.CanPublish);
        Assert.False(coverage.WholeMarketComplete);
        Assert.True(coverage.NeedsNotice);
        Assert.False(coverage.NeedsWarning);
    }

    /// <summary>
    /// 量能曲線看成交值占比（2026-12-24 使用者定案）：當天沒寫的 40 輪，夠新的個股都占成交值 95.7% 以上。
    /// </summary>
    [Theory]
    [InlineData(1000, 0.957, true)]
    [InlineData(1000, 0.949, false)]
    [InlineData(1599, 0.99, true)]
    [InlineData(1599, null, false)]
    [InlineData(1600, null, true)]
    public void 量能曲線看夠新的個股占成交值的比例(int fresh, double? share, bool complete)
    {
        var coverage = new IntradayStockCoverage(2000, 2000,
            new IntradayCarryForward.CarryReport(0, 0, 0, 0, 2000, fresh), Asked: 300,
            Hot: new IntradayHotCoverage(300, 300, 0, 0), FreshTurnoverShare: share);

        Assert.Equal(complete, coverage.WholeMarketComplete);
        Assert.False(coverage.NeedsWarning);

        // 清單本身缺一大塊（沒有任何報價）時，成交值比例再高也不寫。
        Assert.False((coverage with { Available = 1500 }).WholeMarketComplete);
    }

    [Fact]
    public void 成交值占比只算報價夠新的個股()
    {
        var weights = new Dictionary<string, decimal> { ["1101"] = 600m, ["1102"] = 200m, ["1103"] = 100m, ["1104"] = 60m, ["1105"] = 40m };
        IntradayQuote[] quotes =
        [
            Quote("1101", 10m, 1m),
            Quote("1102", 10m, 1m) with { QuotedAt = T0.AddMinutes(-20) },
            Quote("1103", 10m, 1m) with { QuotedAt = T0.AddMinutes(-21) },
            Quote("1104", 10m, 1m)
        ];

        // 1103 過期、1104 只供顯示、1105 沒有報價。
        Assert.Equal(0.8, IntradayStockCoverage.MeasureFreshTurnover(
            weights.Keys, quotes, ticker => weights[ticker], T0.AddMinutes(-20), new HashSet<string> { "1104" })!.Value, 6);
        Assert.Null(IntradayStockCoverage.MeasureFreshTurnover(weights.Keys, quotes, _ => 0m, T0, new HashSet<string>()));
    }

    /// <summary>時間到沒問到的熱門股沿用舊報價，但舊報價超過 20 分鐘就不能再當成有報價，否則 MIS 答不出來時會一直發布舊行情。</summary>
    [Fact]
    public void 熱門股的報價太舊就不算有報價_太多時通知並停止發布()
    {
        IntradayHotCoverage Measure(int stale) => IntradayHotCoverage.Measure(
            Enumerable.Range(1000, 100).Select(ticker => ticker.ToString()).ToHashSet(),
            [.. Enumerable.Range(1000, 100).Select(ticker => Quote(ticker.ToString(), 10m, 1m) with
            {
                QuotedAt = T0.AddMinutes(ticker < 1000 + stale ? -21 : -19)
            })],
            [], null, T0.AddMinutes(-20));
        IntradayStockCoverage Coverage(int stale) => new(2000, 2000, new IntradayCarryForward.CarryReport(0, 0, 0, 0), Hot: Measure(stale));

        Assert.False(Coverage(10).NeedsWarning);
        Assert.True(Coverage(11).NeedsWarning);
        Assert.True(Coverage(20).CanPublish);
        Assert.False(Coverage(21).CanPublish);
        Assert.Contains("11/100 檔熱門股沒有 20 分鐘內的報價", Coverage(11).DescribeWarning(T0), StringComparison.Ordinal);
        Assert.Contains("這一輪沒有發布", Coverage(21).DescribeWarning(T0), StringComparison.Ordinal);
    }

    /// <summary>警報要說清楚畫面上是舊價格；舊版寫「補回」，2026-12-24 被誤讀成已經抓到新報價。</summary>
    [Fact]
    public void 警報文字說明顯示的是上一次的價格()
    {
        var text = new IntradayStockCoverage(2000, 2000, new IntradayCarryForward.CarryReport(50, 50, 0, 0),
            Asked: 250, HotAsked: 250, HotMissing: 50, Hot: new IntradayHotCoverage(250, 250, 50, 50)).DescribeWarning(T0);

        Assert.Contains("50/250 檔熱門股沒有抓到新報價", text, StringComparison.Ordinal);
        Assert.Contains("先顯示上一次的價格並標示時間", text, StringComparison.Ordinal);
        Assert.DoesNotContain("補回", text, StringComparison.Ordinal);
    }

    /// <summary>有問卻悄悄沒回的代號，跟沒排到的代號分開計算。</summary>
    [Fact]
    public void 有問卻沒回的仍算悄悄消失沒問的算排程沿用()
    {
        var carry = new IntradayCarryForward();
        var all = Enumerable.Range(2000, 20).ToArray();
        carry.Complete("stock", Day, T0, Quotes(all), [], required: true);

        var requested = all.Take(10).Select(ticker => ticker.ToString()).ToHashSet();
        var result = carry.Complete(
            "stock", Day, T0.AddMinutes(2), Quotes([.. all.Take(9)]), [], required: true, requested);

        Assert.Equal(20, result.Count);
        Assert.Equal(new IntradayCarryForward.CarryReport(0, 0, 1, 1, 10, 10), carry.LastReport);
    }

    // ───────── 通知門檻：分母是這一輪實際問的檔數；熱門層與過期另外看 ─────────

    [Fact]
    public void 整批缺漏比例以這一輪實際問的檔數為分母()
    {
        // 清單 2000 檔、這一輪只問 600 檔、缺 200 檔：200/600 = 33%，超過 25%。
        var coverage = new IntradayStockCoverage(2000, 1900, new IntradayCarryForward.CarryReport(200, 200, 0, 0), Asked: 600);

        Assert.True(coverage.HasExcessiveBatchLoss);
        Assert.True(coverage.NeedsWarning);
        Assert.True(coverage.CanPublish);
    }

    [Fact]
    public void 熱門層缺漏超過一成就通知()
    {
        var ok = new IntradayStockCoverage(2000, 2000, new IntradayCarryForward.CarryReport(40, 40, 0, 0),
            Asked: 800, HotAsked: 400, HotMissing: 40);
        var bad = ok with { HotMissing = 41 };

        Assert.False(ok.NeedsWarning);
        Assert.True(bad.HasExcessiveHotLoss);
        Assert.True(bad.NeedsWarning);
    }

    [Fact]
    public void 超過沿用上限沒更新的檔數過多只記日誌不亮警報()
    {
        var coverage = new IntradayStockCoverage(2000, 1970,
            new IntradayCarryForward.CarryReport(0, 0, 0, 0, 1500, 1479), Asked: 500);

        Assert.True(coverage.HasExpiredQuotes);
        Assert.True(coverage.NeedsNotice);
        Assert.False(coverage.NeedsWarning);
        Assert.False((coverage with { Carry = new IntradayCarryForward.CarryReport(0, 0, 0, 0, 1500, 1480) }).HasExpiredQuotes);
    }

    // ───────── 2026-12-21：發布只以熱門個股當分母 ─────────

    /// <summary>
    /// 使用者定案：冷門股輪不到或過期不能讓整輪不發布。12/21 開盤後 MIS 每秒只答約 2 檔，
    /// 冷門股過期會讓全市場掉到八成以下，舊門檻會整輪作廢。
    /// </summary>
    [Fact]
    public void 冷門股缺一大塊但熱門個股齊全時照樣發布_只是不寫量能曲線()
    {
        var coverage = new IntradayStockCoverage(2000, 1200,
            new IntradayCarryForward.CarryReport(0, 0, 0, 0, 1600, 800), Asked: 600,
            Hot: new IntradayHotCoverage(400, 400, 0, 0));

        Assert.True(coverage.CanPublish);
        Assert.False(coverage.WholeMarketComplete);
        Assert.True(coverage.NeedsNotice);
        Assert.False(coverage.NeedsWarning);
    }

    [Theory]
    [InlineData(320, 0, 0, true)]
    [InlineData(319, 0, 0, false)]
    [InlineData(360, 50, 45, true)]
    [InlineData(360, 50, 44, false)]
    public void 熱門個股八成有報價而且整批失敗九成補得回才發布(int available, int missing, int carried, bool canPublish)
    {
        var coverage = new IntradayStockCoverage(2000, 2000, new IntradayCarryForward.CarryReport(missing, carried, 0, 0),
            Hot: new IntradayHotCoverage(400, available, missing, carried));

        Assert.Equal(canPublish, coverage.CanPublish);
    }

    [Fact]
    public void 沒有熱門個股可以看時退回全市場門檻()
    {
        var thin = new IntradayStockCoverage(2000, 1500, new IntradayCarryForward.CarryReport(0, 0, 0, 0));

        Assert.False(thin.CanPublish);
        Assert.False((thin with { Hot = new IntradayHotCoverage(0, 0, 0, 0) }).CanPublish);
        Assert.True((thin with { Available = 1600 }).CanPublish);
    }

    [Fact]
    public void 熱門個股門檻只數熱門代號的報價與整批失敗()
    {
        var hot = new HashSet<string> { "1101", "1102", "1103", "1104" };

        // 1103 整批失敗但沿用回來，1104 整批失敗沒補到；2001、2002 是冷門股，不論有沒有都不算。
        var measured = IntradayHotCoverage.Measure(
            hot, Quotes(1101, 1102, 1103, 2001), Missing(1103, 1104, 2002));

        Assert.Equal(new IntradayHotCoverage(4, 3, 2, 1), measured);
        Assert.False(measured.Passes);
    }

    /// <summary>MIS 持續故障時，保留給畫面看的舊報價不能讓輪次過門檻，否則舊行情會被當成最新的一直發布。</summary>
    [Fact]
    public void 熱門股連續失敗後保留的舊報價不能讓輪次通過發布門檻()
    {
        var hot = new HashSet<string> { "1101", "1102", "1103", "1104" };
        var carry = new IntradayCarryForward();
        carry.Complete("stock", Day, T0, Quotes(1101, 1102, 1103, 1104), [], required: false);

        IntradayHotCoverage Round(int minute)
        {
            var missing = Missing(1103, 1104);
            var quotes = carry.Complete("stock", Day, T0.AddMinutes(minute), Quotes(1101, 1102), missing, required: false);
            Assert.Equal(4, quotes.Count);
            return IntradayHotCoverage.Measure(hot, quotes, missing, carry.KeptFailures);
        }

        Assert.True(Round(5).Passes);
        var second = Round(10);
        Assert.Equal(new IntradayHotCoverage(4, 2, 2, 0), second);
        Assert.False(second.Passes);
        Assert.False(new IntradayStockCoverage(4, 4, carry.LastReport).HasMinimumQuotes);
    }

    private static IntradayQuote[] Quotes(params int[] tickers)
        => [.. tickers.Select(ticker => Quote(ticker.ToString(), 10m + ticker % 7, 1000m))];

    private static IntradayQuote Quote(string ticker, decimal price, decimal volume) => new()
    {
        Market = Market.Twse,
        Ticker = ticker,
        Name = $"名稱{ticker}",
        Price = price,
        PriceSource = IntradayPriceSource.LastTrade,
        TradingVolume = volume,
        EstimatedTradingValue = price * volume
    };

    private static (Market Market, string Ticker)[] Missing(params int[] tickers)
        => [.. tickers.Select(ticker => (Market.Twse, ticker.ToString()))];

    private static MarketIndexQuote Index(Market market, decimal value) => new()
    {
        Market = market,
        Value = value
    };
}
