using Invest.Web.Domain.Stocks;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 分層抓取：決定每一輪要問 MIS 哪些代號（2026-12-18 使用者定案）。
///
/// <para>
/// <b>為什麼</b>：MIS 在同一個請求內逐檔處理，開盤後每檔要 0.25～1.5 秒；全市場約 2,375 檔，
/// 12/18 上午一輪要 8～14 分鐘，網站「盤中行情更新延遲」。同時送多個請求在正式環境沒有加速
/// （10/06、12/18 兩次撤回）。要變快只能每輪少問一點。成交值高度集中：12/18 13:33
/// 前 300 名個股占 95.5%、ETF 前 100 名占 96.0%；前 300 名以外每 4 分鐘只占新增成交 2～6%。
/// </para>
///
/// <para>
/// <b>規則</b>：
/// </para>
/// <list type="bullet">
/// <item><description>熱門層每輪都問、排在最前面：個股依今天最新累計成交值前 <see cref="HotStockCount"/> 名、
/// ETF 前 <see cref="HotEtfCount"/> 名、全部六碼 TDR、<b>所有使用者資產持有的標的</b>（使用者要求）、
/// 漲跌幅達 ±<see cref="PromoteChangePercent"/>% 的標的（最多 <see cref="PromotedLimit"/> 檔），
/// 以及上次問了卻沒有報價的代號（多半停牌，每輪都問，停牌名單才不會在輪次之間閃爍；最多 <see cref="AbsentLimit"/> 檔）。</description></item>
/// <item><description>冷門層輪流問：最久沒更新的優先。輪距是 2 分鐘，超時則等下一個整分鐘（<see cref="CollectionSchedule.NextTieredRound"/>）。
/// 由短到長試每一種間隔 G：這一輪至少要問「年齡再過 G 就逼近上限」的冷門股，以及冷門總數 ÷ ⌊可用時間 ÷ G⌋
/// （照這個速度輪，每一檔在 <see cref="IntradayCarryForward.MaxAge"/>（20 分鐘）內一定再問到）；
/// 用量到的 MIS 速度與每輪其他工作的時間估算，挑<b>做得完</b>的最短 G，但 G 最長 <see cref="MaxTieredGap"/>。
/// 只有趕得上原訂 2 分鐘格子時才用剩下的時間多問冷門股；超時的輪次多問只會讓熱門股更慢。
/// 不能用「上一輪花多久」直接當輪距：那會讓強制補問的檔數越來越多、輪次越拖越長，最後每輪都變全問
/// （2026-12-18 模擬每秒 4 檔時，熱門股平均 10 分鐘才問一次）。</description></item>
/// <item><description><b>MIS 太慢、熱門層優先</b>（2026-12-21 使用者定案）：<see cref="MaxTieredGap"/> 以內排不出
/// 「冷門股全部在 20 分鐘內輪到」的輪距時，不再整輪全問——舊版在每秒約 3 檔以下會退回全市場，
/// 12/21 一輪拖到 21 分鐘，熱門股與持倉也跟著舊了 20 分鐘。改成熱門層照常全問，冷門股只用
/// <see cref="MaxTieredGap"/> 剩下的時間由舊到新問；輪不到而超過 20 分鐘的冷門股暫時不放進快照，
/// 發布只看熱門個股（<see cref="IntradayHotCoverage"/>），所以不會因此整輪不發布。</description></item>
/// <item><description>一律全問：09:00 前（盤前全市場約 50 秒，順便建立名次）、13:30 起（收盤，
/// 尾段會凍結最後一輪）、關閉分層時、以及從來沒問過的代號（每一棒的第一輪，MIS 再慢也全問）。</description></item>
/// </list>
///
/// <para>
/// 這裡只決定「問誰」。沒問到的代號由 <see cref="IntradayCarryForward"/> 沿用最後一次的報價，
/// 超過 <see cref="IntradayCarryForward.MaxAge"/>（20 分鐘）就不補，所以分層不會讓任何報價舊過上限。
/// </para>
/// </summary>
public sealed class IntradayRefreshPlanner(bool enabled)
{
    public const int HotStockCount = 300;
    public const int HotEtfCount = 100;
    public const decimal PromoteChangePercent = 5m;
    public const int PromotedLimit = 100;
    public const int AbsentLimit = 80;

    /// <summary>分層只用在連續競價時段；之前與之後一律全問。</summary>
    public static readonly TimeOnly TieredFrom = new(9, 0);
    public static readonly TimeOnly TieredUntil = new(13, 30);

    /// <summary>
    /// 這個時間之前，前一交易日的成交值前段也算熱門。剛開盤時今天的成交值還是 0 或只有一部分股票問過，
    /// 光看今天會漏掉大型股；每一檔最久 20 分鐘會問到一次，09:30 時今天的名次已經齊全。
    /// </summary>
    public static readonly TimeOnly PreviousDayHotUntil = new(9, 30);

    /// <summary>年齡逼近上限的安全邊際：冷門股要在「上限減這段時間」之內再問到。</summary>
    public static readonly TimeSpan SafetyMargin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 分層時段一輪最長排幾分鐘，也就是熱門層最久多久問一次（2026-12-21 起）。取冷門股上限 20 分鐘的一半：
    /// 每秒 2 檔時熱門層約 520 檔就要 4～5 分鐘，剩下的一半時間仍可輪約 500 檔冷門股，
    /// 一個上限內大約過兩輪，冷門股多數還能在 20 分鐘內輪到。
    /// </summary>
    public static readonly TimeSpan MaxTieredGap = TimeSpan.FromMinutes(10);

    /// <summary>從來沒問過的代號的年齡（換棒後第一輪、清單新增）。</summary>
    private static readonly TimeSpan NeverAsked = TimeSpan.MaxValue / 2;

    /// <summary>預估一輪做不做得完時，只算這個比例的時間，留給重試與速度起伏。</summary>
    public const double FillShare = 0.9;

    /// <summary>還沒量到速度時的假設：12/18 上午最慢時每秒約 4 檔。</summary>
    public const double InitialSymbolsPerSecond = 4;

    private readonly Dictionary<string, TickerState> states = new(StringComparer.Ordinal);
    private readonly HashSet<string> absent = new(StringComparer.Ordinal);
    private DateOnly? currentTradeDate;
    private double symbolsPerSecond = InitialSymbolsPerSecond;
    private TimeSpan overhead = TimeSpan.Zero;
    private DateTimeOffset? pendingRoundStart;
    private TimeSpan? pendingMisElapsed;
    private IReadOnlyDictionary<string, decimal> previousDayTurnover = new Dictionary<string, decimal>();

    public bool Enabled => enabled;

    /// <summary>
    /// 設定 <c>IntradayTiering:Enabled</c>（workflow 由 repo 變數 <c>INTRADAY_TIERED</c> 帶入）。
    /// 沒設定或看不懂時預設開啟；只有明確寫 false 才回到每輪全市場。
    /// </summary>
    public static bool IsEnabled(IConfiguration? configuration)
        => !bool.TryParse(configuration?["IntradayTiering:Enabled"], out var enabled) || enabled;

    /// <summary>目前估計的 MIS 速度（每秒檔數）。日誌與測試用。</summary>
    public double SymbolsPerSecond => symbolsPerSecond;

    /// <summary>目前估計每輪除了問 MIS 之外的時間（興櫃、寫入、發布）。日誌與測試用。</summary>
    public TimeSpan Overhead => overhead;

    /// <summary>
    /// 排出這一輪要問的代號。
    /// </summary>
    /// <param name="capturedAt">這一輪開始的時間（台北時間）。</param>
    /// <param name="stocks">個股清單（含四碼 TDR）。</param>
    /// <param name="etfs">ETF 清單；名冊讀不到時為 null。</param>
    /// <param name="tdrs">六碼 TDR 清單；沒有時為 null。</param>
    /// <param name="holdings">所有使用者資產持有的台股代號；一律放進熱門層。</param>
    public IntradayRefreshPlan Plan(
        DateTimeOffset capturedAt,
        IReadOnlyList<(Market Market, string Ticker)> stocks,
        IReadOnlyList<(Market Market, string Ticker)>? etfs,
        IReadOnlyList<(Market Market, string Ticker)>? tdrs,
        IReadOnlySet<string> holdings)
    {
        etfs ??= [];
        tdrs ??= [];
        capturedAt = CollectionSchedule.NearestMinute(capturedAt);
        var clock = TimeOnly.FromDateTime(capturedAt.DateTime);
        pendingRoundStart = capturedAt;
        pendingMisElapsed = null;

        if (!enabled)
        {
            return IntradayRefreshPlan.All(stocks, etfs, tdrs, "分層抓取已關閉");
        }

        if (clock < TieredFrom)
        {
            return IntradayRefreshPlan.All(stocks, etfs, tdrs, "盤前");
        }

        if (clock >= TieredUntil)
        {
            return IntradayRefreshPlan.All(stocks, etfs, tdrs, "收盤");
        }

        var coreStocks = CoreHotStocks(capturedAt, stocks, holdings, includePreviousDay: clock < PreviousDayHotUntil);
        var hot = new HashSet<string>(coreStocks, StringComparer.Ordinal);
        AddTopByTurnover(hot, etfs, HotEtfCount, TodayTurnover);

        if (clock < PreviousDayHotUntil)
        {
            AddTopByTurnover(hot, etfs, HotEtfCount, PreviousDayTurnover);
        }

        foreach (var (_, ticker) in tdrs)
        {
            hot.Add(ticker);
        }

        var all = stocks.Concat(etfs).Concat(tdrs).ToArray();
        var holdingCount = 0;

        foreach (var (_, ticker) in all)
        {
            if (holdings.Contains(ticker))
            {
                hot.Add(ticker);
                holdingCount++;
            }
        }

        // 大漲大跌的冷門股升到熱門層；一天大波動時名單可能很長，只取幅度最大的幾檔。
        foreach (var ticker in all
            .Select(item => item.Ticker)
            .Where(ticker => !hot.Contains(ticker)
                && states.TryGetValue(ticker, out var state)
                && state.ChangePercent is { } change
                && Math.Abs(change) >= PromoteChangePercent)
            .OrderByDescending(ticker => Math.Abs(states[ticker].ChangePercent!.Value))
            .ThenBy(ticker => ticker, StringComparer.Ordinal)
            .Take(PromotedLimit))
        {
            hot.Add(ticker);
        }

        foreach (var ticker in absent)
        {
            hot.Add(ticker);
        }

        var window = IntradayCarryForward.MaxAge - SafetyMargin;
        var hotCount = all.Count(item => hot.Contains(item.Ticker));

        // 冷門候選：最久沒問到的排前面；從來沒問過的（第一輪、清單新增）視為無限久。
        var cold = all
            .Where(item => !hot.Contains(item.Ticker))
            .Select(item => (Item: item, Age: Age(item.Ticker, capturedAt)))
            .OrderByDescending(entry => entry.Age)
            .ThenBy(entry => entry.Item.Ticker, StringComparer.Ordinal)
            .ToArray();

        var quota = ColdQuota(capturedAt, cold.Select(entry => entry.Age).ToArray(), hotCount, window, out var gap, out var slow);
        var chosenCold = cold.Take(quota).ToArray();

        // 熱門排最前面；同一層維持原清單順序（上市、上櫃各自連續，批次組成與原本一樣）。
        var askedCold = chosenCold.Select(entry => entry.Item.Ticker).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<(Market Market, string Ticker)> Order(IReadOnlyList<(Market Market, string Ticker)> list)
            => [.. list.Where(item => hot.Contains(item.Ticker)), .. list.Where(item => askedCold.Contains(item.Ticker))];

        var oldestSkipped = cold.Skip(quota).Select(entry => entry.Age).DefaultIfEmpty(TimeSpan.Zero).Max();
        var full = quota == cold.Length;

        return new IntradayRefreshPlan(
            Full: full,
            Reason: full ? "第一次問，或冷門股全部到期" : slow ? $"MIS 每秒約 {symbolsPerSecond:0.0} 檔，熱門層優先" : "分層",
            Stocks: Order(stocks),
            Etfs: Order(etfs),
            Tdrs: Order(tdrs),
            StockHotCount: stocks.Count(item => hot.Contains(item.Ticker)),
            HotCount: hotCount,
            ColdCount: chosenCold.Length,
            SkippedCount: cold.Length - quota,
            HoldingCount: holdingCount,
            OldestSkippedAge: oldestSkipped,
            ExpectedGap: gap,
            CoreStocks: coreStocks,
            Slow: slow && !full);
    }

    /// <summary>
    /// 這一輪要問幾檔冷門股（<paramref name="ages"/> 已由舊到新排好），以及照這個量預期的輪距。
    /// 由短到長試每一種輪距（最長 <see cref="MaxTieredGap"/>），挑做得完的最短者。
    /// 都做不完時 <paramref name="slow"/> 為 true：熱門層優先，冷門股只問 <see cref="MaxTieredGap"/> 剩下的時間排得下的
    /// 最舊那些；從來沒問過的一律要問（換棒後第一輪因此仍是全問）。
    /// </summary>
    private int ColdQuota(
        DateTimeOffset startedAt, TimeSpan[] ages, int hotCount, TimeSpan window, out TimeSpan gap, out bool slow)
    {
        var onTime = CollectionSchedule.NextRound(startedAt) - startedAt;
        var longest = window < MaxTieredGap ? window : MaxTieredGap;
        slow = false;

        for (gap = onTime; gap <= longest; gap += TimeSpan.FromMinutes(1))
        {
            var candidate = gap;
            var forced = ages.Count(age => age + candidate > window);
            var roundsPerWindow = Math.Max(1, (int)Math.Floor(window / candidate));
            var rotation = (int)Math.Ceiling(ages.Length / (double)roundsPerWindow);
            var needed = Math.Min(ages.Length, Math.Max(forced, rotation));
            var capacity = Capacity(candidate, hotCount);

            if (needed <= capacity)
            {
                return candidate == onTime ? Math.Min(ages.Length, capacity) : needed;
            }
        }

        slow = true;
        gap = MaxTieredGap;
        var neverAsked = ages.Count(age => age >= NeverAsked);
        return Math.Min(ages.Length, Math.Max(neverAsked, Math.Max(0, Capacity(MaxTieredGap, hotCount))));
    }

    /// <summary>照目前估的 MIS 速度，<paramref name="gap"/> 這麼長的一輪問完熱門層後還能問幾檔冷門股。</summary>
    private int Capacity(TimeSpan gap, int hotCount)
        => (int)(symbolsPerSecond * (gap - overhead).TotalSeconds * FillShare) - hotCount;

    /// <summary>
    /// 熱門個股的核心：今天成交值前 <see cref="HotStockCount"/> 名、所有使用者持倉；
    /// <paramref name="includePreviousDay"/> 時另加前一交易日的前 <see cref="HotStockCount"/> 名。
    /// 分層時每輪都問，也是發布門檻的分母（<see cref="IntradayHotCoverage"/>）。
    /// </summary>
    public HashSet<string> CoreHotStocks(
        DateTimeOffset capturedAt,
        IReadOnlyList<(Market Market, string Ticker)> stocks,
        IReadOnlySet<string> holdings,
        bool includePreviousDay)
    {
        var core = new HashSet<string>(StringComparer.Ordinal);
        AddTopByTurnover(core, stocks, HotStockCount, TodayTurnover);

        if (includePreviousDay)
        {
            AddTopByTurnover(core, stocks, HotStockCount, PreviousDayTurnover);
        }

        foreach (var (_, ticker) in stocks)
        {
            if (holdings.Contains(ticker))
            {
                core.Add(ticker);
            }
        }

        return core;
    }

    /// <summary>
    /// 這一輪發布門檻要看的熱門個股（2026-12-21 使用者定案：發布只以熱門股當分母）。
    /// 分層輪用排程時的核心熱門股——每一檔這輪都問了；全問的輪次（盤前、第一輪、收盤）
    /// 在收到報價後重算：今天的前段加前一交易日的前段與持倉，這樣第一輪就算有一批整批失敗，
    /// 前一交易日的大型股仍在分母裡，看得到缺漏。
    /// </summary>
    public IReadOnlySet<string> PublishGateStocks(
        IntradayRefreshPlan plan,
        DateTimeOffset capturedAt,
        IReadOnlyList<(Market Market, string Ticker)> stocks,
        IReadOnlySet<string> holdings)
        => !plan.Full && plan.CoreStocks is { } core
            ? core
            : CoreHotStocks(capturedAt, stocks, holdings, includePreviousDay: true);

    /// <summary>
    /// 記下一次 MIS 請求的結果。新鮮報價更新名次與漲跌；問了卻沒報價的代號列為「可能停牌」，
    /// 之後每輪都問；整批失敗的代號不算問過（下一輪照年齡排）。
    /// </summary>
    public void Observe(
        DateOnly tradeDate,
        DateTimeOffset capturedAt,
        IReadOnlyList<(Market Market, string Ticker)> asked,
        IReadOnlyList<IntradayQuote> fresh,
        IReadOnlyList<(Market Market, string Ticker)> failed)
    {
        capturedAt = CollectionSchedule.NearestMinute(capturedAt);

        if (currentTradeDate != tradeDate)
        {
            states.Clear();
            absent.Clear();
            currentTradeDate = tradeDate;
        }

        var received = new HashSet<string>(StringComparer.Ordinal);

        foreach (var quote in fresh)
        {
            received.Add(quote.Ticker);
            states[quote.Ticker] = new TickerState(capturedAt, quote.EstimatedTradingValue, quote.ChangePercent);
            absent.Remove(quote.Ticker);
        }

        var failedTickers = failed.Select(item => item.Ticker).ToHashSet(StringComparer.Ordinal);

        foreach (var (_, ticker) in asked)
        {
            if (received.Contains(ticker) || failedTickers.Contains(ticker))
            {
                continue;
            }

            // MIS 回答了、只是沒有這一檔的報價：算問過，名次與漲跌維持原樣。
            states[ticker] = states.TryGetValue(ticker, out var state)
                ? state with { LastServedAt = capturedAt }
                : new TickerState(capturedAt, 0m, null);

            if (absent.Count < AbsentLimit)
            {
                absent.Add(ticker);
            }
        }
    }

    /// <summary>
    /// 記下這一輪問 MIS 花了多久。只用連續競價時段的輪次估速度：
    /// 盤前全市場一輪不到一分鐘，拿來估開盤後的速度會高估好幾倍。
    /// </summary>
    public void RecordRound(DateTimeOffset capturedAt, int askedCount, TimeSpan elapsed)
    {
        pendingMisElapsed = elapsed;

        if (!InTieredWindow(capturedAt) || askedCount < 50 || elapsed <= TimeSpan.Zero)
        {
            return;
        }

        var rate = askedCount / elapsed.TotalSeconds;
        symbolsPerSecond = Math.Clamp((symbolsPerSecond + rate) / 2, 0.5, 100);
    }

    /// <summary>
    /// 一輪整個做完（含興櫃、寫入、發布）時呼叫，估每輪除了 MIS 之外要花多少時間。
    /// </summary>
    public void RecordRoundEnd(DateTimeOffset finishedAt)
    {
        // 沒有走到 RecordRound（MIS 整輪失敗、尾段只收興櫃）就分不出其他工作花多久，不更新。
        if (pendingRoundStart is not { } start || pendingMisElapsed is not { } mis || !InTieredWindow(start))
        {
            return;
        }

        var other = finishedAt - start - mis;
        var clamped = other < TimeSpan.Zero ? TimeSpan.Zero : other > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2) : other;
        overhead = (overhead + clamped) / 2;
        pendingRoundStart = null;
    }

    /// <summary>這一輪做完後，下一輪幾點開始。非分層時段或關閉分層時，維持原本的 2 分鐘格子。</summary>
    public DateTimeOffset NextRound(DateTimeOffset startedAt, DateTimeOffset finishedAt)
        => InTieredWindow(startedAt)
            ? CollectionSchedule.NextTieredRound(startedAt, finishedAt)
            : CollectionSchedule.NextRound(finishedAt);

    private bool InTieredWindow(DateTimeOffset at)
    {
        var clock = TimeOnly.FromDateTime(CollectionSchedule.NearestMinute(at).DateTime);
        return enabled && clock >= TieredFrom && clock < TieredUntil;
    }

    private TimeSpan Age(string ticker, DateTimeOffset now)
        => states.TryGetValue(ticker, out var state) ? now - state.LastServedAt : NeverAsked;

    /// <summary>前一交易日各檔成交值，只用來補開盤初期的熱門名單（見 <see cref="PreviousDayHotUntil"/>）。</summary>
    public void SeedPreviousDay(IReadOnlyDictionary<string, decimal> turnover) => previousDayTurnover = turnover;

    private decimal TodayTurnover(string ticker) => states.TryGetValue(ticker, out var state) ? state.Turnover : 0m;

    private decimal PreviousDayTurnover(string ticker) => previousDayTurnover.GetValueOrDefault(ticker);

    private static void AddTopByTurnover(
        HashSet<string> hot,
        IReadOnlyList<(Market Market, string Ticker)> list,
        int count,
        Func<string, decimal> turnoverOf)
    {
        foreach (var entry in list
            .Select(item => (item.Ticker, Turnover: turnoverOf(item.Ticker)))
            .Where(entry => entry.Turnover > 0)
            .OrderByDescending(entry => entry.Turnover)
            .ThenBy(entry => entry.Ticker, StringComparer.Ordinal)
            .Take(count))
        {
            hot.Add(entry.Ticker);
        }
    }

    private readonly record struct TickerState(DateTimeOffset LastServedAt, decimal Turnover, decimal? ChangePercent);
}

/// <summary>
/// 一輪要問 MIS 的代號：熱門層在前、冷門層在後。<see cref="StockHotCount"/> 是 <see cref="Stocks"/>
/// 開頭幾檔屬於熱門層（全問時為 0）。<see cref="CoreStocks"/> 是排程時的核心熱門個股（成交值前段與持倉），
/// 全市場輪次為 null。<see cref="Slow"/> 表示 MIS 太慢、這一輪熱門層優先，冷門股只問了一部分。
/// </summary>
public sealed record IntradayRefreshPlan(
    bool Full,
    string Reason,
    IReadOnlyList<(Market Market, string Ticker)> Stocks,
    IReadOnlyList<(Market Market, string Ticker)> Etfs,
    IReadOnlyList<(Market Market, string Ticker)> Tdrs,
    int StockHotCount,
    int HotCount,
    int ColdCount,
    int SkippedCount,
    int HoldingCount,
    TimeSpan OldestSkippedAge,
    TimeSpan ExpectedGap = default,
    IReadOnlySet<string>? CoreStocks = null,
    bool Slow = false)
{
    public int Total => Stocks.Count + Etfs.Count + Tdrs.Count;

    public static IntradayRefreshPlan All(
        IReadOnlyList<(Market Market, string Ticker)> stocks,
        IReadOnlyList<(Market Market, string Ticker)> etfs,
        IReadOnlyList<(Market Market, string Ticker)> tdrs,
        string reason)
        => new(true, reason, stocks, etfs, tdrs, 0, 0, stocks.Count + etfs.Count + tdrs.Count, 0, 0, TimeSpan.Zero);

    public IReadOnlySet<string> TickersOf(IReadOnlyList<(Market Market, string Ticker)> list)
        => list.Select(item => item.Ticker).ToHashSet(StringComparer.Ordinal);

    /// <summary>這一輪個股有沒有全問（全問時傳 null 給補洞，維持原本的行為）。</summary>
    public IReadOnlySet<string>? RequestedStocks(IReadOnlyList<(Market Market, string Ticker)> universe)
        => Stocks.Count == universe.Count ? null : TickersOf(Stocks);
}
