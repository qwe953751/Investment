using Invest.Web.Domain.Stocks;
using Invest.Web.Features.TradingValueRanking.Services;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 分層抓取：決定每一輪先問哪些熱門代號、發布之後再接著問哪些冷門代號。
///
/// <para>
/// <b>為什麼</b>：MIS 在同一個請求內逐檔處理，開盤後常常每秒只答 2～5 檔；全市場約 2,375 檔，
/// 一輪要 8～20 分鐘。同時送多個請求在正式環境沒有加速（10/06、12/18 兩次撤回），要變快只能少問。
/// 成交值高度集中：前 300 名個股占 95.5%、ETF 前 100 名占 96.0%（2026-12-18）。
/// </para>
///
/// <para>
/// <b>核心規則（2026-12-22 使用者定案）：冷門股不能卡住熱門股。</b>熱門股問完、過門檻就立刻發布，
/// 當下已經收到的冷門股一起帶上；冷門股在發布之後才問，到點就停，沒問完的下一輪從最久沒更新的接著問。
/// 舊版（12/18～12/22）把冷門股排進同一輪、全部問完才發布，而且 MIS 越慢，為了守住 20 分鐘上限排的冷門股越多；
/// 12/22 有一輪排了 1,432 檔（熱門只有 479 檔），MIS 途中變慢，拖了 11 分半才發布。
/// </para>
///
/// <list type="bullet">
/// <item><description>熱門層每輪都問：個股依今天最新累計成交值前 <see cref="HotStockCount"/> 名、
/// ETF 前 <see cref="HotEtfCount"/> 名、全部六碼 TDR、<b>所有使用者資產持有的標的</b>、
/// 漲跌幅達 ±<see cref="PromoteChangePercent"/>% 的標的（最多 <see cref="PromotedLimit"/> 檔），
/// 以及上次問了卻沒有報價的代號（多半停牌，確認之前每輪都問；最多 <see cref="AbsentLimit"/> 檔）。</description></item>
/// <item><description>MIS 變慢時（<see cref="ObserveSpeed"/>）熱門層縮小，畫面資料才快得起來（2026-12-23 使用者定案）：
/// 個股與 ETF 合計成交值前 <see cref="SlowEveryRoundCount"/> 名加所有持倉每輪都問；個股前 <see cref="HotStockCount"/> 名與
/// ETF 前 <see cref="HotEtfCount"/> 名裡的其他檔，每輪挑最久沒更新的一部分輪流問（2026-12-24 使用者定案）。
/// 前一天的版本只留前 300 名、其餘丟進冷門隊伍，結果 24 檔個股與 75 檔 ETF 停在開盤前的報價將近一小時。</description></item>
/// <item><description><see cref="PreviousDayHotUntil"/> 起只用今天的成交值重選熱門股（2026-12-24 使用者定案）。為了到時每一檔可能變熱門的都有
/// 今天的成交值，開盤後第一圈冷門股照前一交易日的名次問，不照代號：當天新進前段的 24 檔個股昨天都在 524 名內、
/// 14 檔 ETF 都在 213 名內，照代號問卻要將近一小時才輪到。</description></item>
/// <item><description>發布前問熱門股有時間上限（<see cref="CollectionSchedule.HotPhaseLastStart"/>）：時間到就先發布，
/// 沒問到的發布後最先補，下一輪也排在最前面（2026-12-24 使用者定案）。</description></item>
/// <item><description>當天已確認停牌的標的（<see cref="ConfirmSuspended"/>）不再查詢，停牌名單沿用（同日使用者定案）。</description></item>
/// <item><description>冷門層放在 <see cref="IntradayRefreshPlan.Cold"/>，由舊到新排好。問多久由實際時鐘決定
/// （<see cref="CollectionSchedule.ColdPhaseEnd"/>：用完這一輪剩下的時間，至少 60 秒），不靠預估速度。
/// 讀取失敗的不當場重試，先讓其他冷門股問，<see cref="FailedRetryAfter"/> 後恢復原本的順位。</description></item>
/// <item><description>收盤（<see cref="TieredUntil"/> 起）同一套規則：先發布熱門股收盤價，冷門股接著問，
/// 每一檔都在 <see cref="ClosingPriceFrom"/> 之後問過才收工，最晚到 <see cref="ClosingDeadline"/>
/// （<see cref="ClosingPending"/>）。</description></item>
/// <item><description>一律全問：09:00 前（盤前全市場約 50 秒，順便建立名次）、關閉分層時，以及手上幾乎沒有報價可以沿用時
/// （換棒後讀不到今天的快照）。讀得到就用 <see cref="Seed"/> 接續，第一輪也只等熱門股。</description></item>
/// </list>
///
/// <para>這裡只決定「問誰」。沒問到的代號由 <see cref="IntradayCarryForward"/> 沿用最後一次的報價並記下報價時間。</para>
/// </summary>
public sealed class IntradayRefreshPlanner(bool enabled)
{
    public const int HotStockCount = 300;
    public const int HotEtfCount = 100;
    public const decimal PromoteChangePercent = 5m;
    public const int PromotedLimit = 100;
    public const int AbsentLimit = 80;

    /// <summary>MIS 變慢時，個股與 ETF 合計成交值前幾名仍然每輪都問（持倉另加）。</summary>
    public const int SlowEveryRoundCount = 150;

    /// <summary>
    /// MIS 變慢時每輪問幾檔個股、幾檔 ETF（含每輪都問的）：五批加一批，每批 50 檔。
    /// 用 2026-12-24 的速度與逾時重跑選出來的：總量比原本的七批少，被縮掉的標的最舊從約 52 分鐘降到 19 分鐘以內，冷門股不變慢。
    /// </summary>
    public const int SlowStockCount = 250;
    public const int SlowEtfCount = 50;

    /// <summary>每輪都問的（主要是持倉）變多時，輪流的那一份每種至少還有這麼多檔，才不會輪不到。</summary>
    public const int SlowRotationMinimum = 50;

    /// <summary>
    /// 每秒低於幾檔算變慢、回到幾檔以上才恢復；兩個值不同，名單才不會每輪來回切換。
    /// 用 2026-12-23 的實測速度重跑選出來的：熱門約 515 檔，低於每秒 2 檔時兩輪就超過 10 分鐘。
    /// </summary>
    public const double SlowBelowPerSecond = 2.5;
    public const double NormalFromPerSecond = 3.5;

    /// <summary>
    /// 失敗的冷門股隔多久恢復原本的順位。舊版一律當成「剛試過」排到最後，要再等一整圈；
    /// 2026-12-23 MIS 慢的時候有冷門股 111 分鐘沒更新。
    /// </summary>
    public static readonly TimeSpan FailedRetryAfter = TimeSpan.FromMinutes(10);

    /// <summary>開盤後 MIS 至少幾次回答「沒有這一檔的報價」，才能確認停牌。只漏一次可能是 MIS 的問題。</summary>
    public const int SuspendedConfirmAnswers = 2;

    /// <summary>冷門股超過這個比例從來沒問過，代表手上沒有東西可以沿用，這一輪全問。</summary>
    public const double FullWhenNeverAskedShare = 0.25;

    /// <summary>分層從連續競價開始；之前一律全問。</summary>
    public static readonly TimeOnly TieredFrom = new(9, 0);

    /// <summary>收盤：這個時間起，冷門股改成「還沒問到收盤價的」。</summary>
    public static readonly TimeOnly TieredUntil = new(13, 30);

    /// <summary>
    /// 這個時間之後問到的才算收盤價。收盤撮合在 13:30，暫緩收盤的個股延後到 13:33，
    /// 13:30～13:33 問到的可能還不是最後一筆。
    /// </summary>
    public static readonly TimeOnly ClosingPriceFrom = new(13, 33);

    /// <summary>補收盤價最晚到這個時間：MIS 一直失敗時不能拖住興櫃尾段。</summary>
    public static readonly TimeOnly ClosingDeadline = new(13, 50);

    /// <summary>
    /// 這個時間之前，前一交易日的成交值前段也算熱門。剛開盤時今天的成交值還是 0 或只有一部分股票問過，
    /// 光看今天會漏掉大型股。
    /// </summary>
    public static readonly TimeOnly PreviousDayHotUntil = new(9, 30);

    /// <summary>
    /// 09:30 起，名次剛好在熱門外面的（個股到這一名、ETF 到這一名）超過 <see cref="NearHotMaxAge"/> 沒更新，就排在其他冷門股前面。
    /// 熱門名單每輪都重選，但名次只有問到才會變；不先問這一段，後來才升上來的要等一整圈（約一小時）才會被發現。
    /// </summary>
    public const int NearHotStockCount = 400;
    public const int NearHotEtfCount = 150;
    public static readonly TimeSpan NearHotMaxAge = TimeSpan.FromMinutes(15);

    /// <summary>換算全天成交值時，已過比例至少當成 5%（約 09:03）；剛開盤的比例接近 0，除下去會把一兩筆成交放大成前幾名。</summary>
    private const double MinimumElapsedShare = 0.05;

    /// <summary>從來沒問過的代號的年齡（換棒後第一輪、清單新增）。</summary>
    private static readonly TimeSpan NeverAsked = TimeSpan.MaxValue / 2;

    private static readonly TimeSpan TaipeiOffset = TimeSpan.FromHours(8);

    private readonly Dictionary<string, TickerState> states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> failedAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> absent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> absentAnswers = new(StringComparer.Ordinal);
    private readonly HashSet<string> suspended = new(StringComparer.Ordinal);
    private IReadOnlyList<string> known = [];
    private double? slowestSinceLastPlan;
    private bool slow;
    private DateOnly? currentTradeDate;
    private bool closingHotPublished;
    private bool unpublishedCold;
    private IReadOnlyDictionary<string, decimal> previousDayTurnover = new Dictionary<string, decimal>();

    public bool Enabled => enabled;

    /// <summary>問過、但 MIS 沒有報價的代號（多半停牌）。</summary>
    public IReadOnlyList<string> AbsentTickers => [.. absent];

    /// <summary>當天已確認停牌、不再查詢的代號。</summary>
    public IReadOnlySet<string> SuspendedTickers => suspended;

    /// <summary>
    /// 記下剛才問 MIS 的速度（熱門與冷門階段都算）。下一次 <see cref="Plan"/> 用期間最慢的一次決定要不要縮小熱門層。
    /// 太短的樣本不準，略過。
    /// </summary>
    public void ObserveSpeed(int asked, TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.FromSeconds(20) && asked < 100)
        {
            return;
        }

        var speed = asked / Math.Max(1, elapsed.TotalSeconds);
        slowestSinceLastPlan = Math.Min(slowestSinceLastPlan ?? double.MaxValue, speed);
    }

    /// <summary>
    /// <paramref name="judged"/> 是這一輪判定停止交易的代號。開盤後已有 <see cref="SuspendedConfirmAnswers"/> 次
    /// 「回答了但沒有報價」的才算確認，當天不再查詢；它們仍留在 <see cref="AbsentTickers"/>，停牌名單因此固定不變。
    /// 今天恢復買賣的不能傳進來。回傳這次新確認的代號。
    /// </summary>
    public IReadOnlyList<string> ConfirmSuspended(IEnumerable<string> judged)
        => [.. judged.Where(ticker => absent.Contains(ticker)
            && absentAnswers.GetValueOrDefault(ticker) >= SuspendedConfirmAnswers
            && suspended.Add(ticker))];

    /// <summary>
    /// 設定 <c>IntradayTiering:Enabled</c>（workflow 由 repo 變數 <c>INTRADAY_TIERED</c> 帶入）。
    /// 沒設定或看不懂時預設開啟；只有明確寫 false 才回到每輪全市場。
    /// </summary>
    public static bool IsEnabled(IConfiguration? configuration)
        => !bool.TryParse(configuration?["IntradayTiering:Enabled"], out var enabled) || enabled;

    /// <summary>
    /// 排出這一輪要問的代號：熱門層（發布前問）與冷門層（發布後問）。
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

        if (!enabled)
        {
            return IntradayRefreshPlan.All(stocks, etfs, tdrs, "分層抓取已關閉");
        }

        IntradayColdTicker[] all =
        [
            .. stocks.Select(item => new IntradayColdTicker(item.Market, item.Ticker, StockKind.CommonStock)),
            .. etfs.Select(item => new IntradayColdTicker(item.Market, item.Ticker, StockKind.Etf)),
            .. tdrs.Select(item => new IntradayColdTicker(item.Market, item.Ticker, StockKind.Tdr))
        ];
        known = [.. all.Select(item => item.Ticker)];

        if (slowestSinceLastPlan is { } speed)
        {
            slow = speed < (slow ? NormalFromPerSecond : SlowBelowPerSecond);
            slowestSinceLastPlan = null;
        }

        if (clock < TieredFrom)
        {
            return IntradayRefreshPlan.All(stocks, etfs, tdrs, "盤前");
        }

        if (suspended.Count > 0)
        {
            all = [.. all.Where(item => !suspended.Contains(item.Ticker))];
            stocks = [.. stocks.Where(item => !suspended.Contains(item.Ticker))];
            etfs = [.. etfs.Where(item => !suspended.Contains(item.Ticker))];
            tdrs = [.. tdrs.Where(item => !suspended.Contains(item.Ticker))];
        }

        var includePreviousDay = clock < PreviousDayHotUntil;
        var coreStocks = slow
            ? []
            : CoreHotStocks(stocks, holdings, includePreviousDay);
        var hot = slow
            ? SlowTop(stocks, etfs, includePreviousDay)
            : new HashSet<string>(coreStocks, StringComparer.Ordinal);
        var holdingCount = 0;

        foreach (var item in all)
        {
            if (holdings.Contains(item.Ticker))
            {
                hot.Add(item.Ticker);
                holdingCount++;
            }
        }

        if (slow)
        {
            AddSlowRotation(hot, stocks, HotStockCount, SlowStockCount, includePreviousDay);
            AddSlowRotation(hot, etfs, HotEtfCount, SlowEtfCount, includePreviousDay);

            // 發布門檻的分母只能是這一輪真的要問的個股。
            coreStocks = stocks.Select(item => item.Ticker).Where(hot.Contains).ToHashSet(StringComparer.Ordinal);
        }
        else
        {
            AddNormalHot(hot, all, etfs, tdrs, includePreviousDay);
        }

        var others = all.Where(item => !hot.Contains(item.Ticker)).ToArray();

        if (others.Count(item => !states.ContainsKey(item.Ticker)) > others.Length * FullWhenNeverAskedShare)
        {
            return IntradayRefreshPlan.All(stocks, etfs, tdrs, "手上沒有報價可以沿用");
        }

        var closing = clock >= TieredUntil;

        // 熱門股的收盤價已經發布：不再重問，剩下的時間全部留給還沒問到收盤價的代號。
        if (closing && closingHotPublished)
        {
            hot.Clear();
            others = all;
        }

        var closingFrom = ClosingCutoff(capturedAt);
        // 開盤後還沒問過的都算同時排隊，照前一交易日的名次先問：09:30 起只看今天的成交值，沒問過的今天成交值是 0，選不進熱門。
        var sessionOpen = new DateTimeOffset(DateOnly.FromDateTime(capturedAt.DateTime).ToDateTime(TieredFrom), capturedAt.Offset);
        var firstLap = FirstLapOrder(stocks, HotStockCount).Concat(FirstLapOrder(etfs, HotEtfCount))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Min(item => item.Value), StringComparer.Ordinal);
        // 名次剛好在熱門外面的先補：差幾名就會變熱門，等一整圈冷門股才重問，名次升上來也不會知道。
        var nearHot = new HashSet<string>(StringComparer.Ordinal);

        if (!includePreviousDay && !closing)
        {
            AddTopByTurnover(nearHot, stocks, NearHotStockCount, TodayTurnover);
            AddTopByTurnover(nearHot, etfs, NearHotEtfCount, TodayTurnover);
        }

        // 過了補收盤價的期限就不再開新的冷門階段，這一輪只把手上的發布出去。
        var cold = (clock >= ClosingDeadline ? [] : others)
            .Where(item => !closing || !ServedSince(item.Ticker, closingFrom))
            .OrderBy(item => nearHot.Contains(item.Ticker) && capturedAt - QueuedSince(item.Ticker, capturedAt) >= NearHotMaxAge ? 0 : 1)
            .ThenBy(item => QueuedSince(item.Ticker, capturedAt) is var queued && queued < sessionOpen ? sessionOpen : queued)
            .ThenBy(item => firstLap.GetValueOrDefault(item.Ticker, double.MaxValue))
            .ThenBy(item => item.Ticker, StringComparer.Ordinal)
            .ToArray();
        IReadOnlyList<(Market Market, string Ticker)> Hot(IReadOnlyList<(Market Market, string Ticker)> list)
            => [.. list.Where(item => hot.Contains(item.Ticker))];

        return new IntradayRefreshPlan(
            Full: false,
            Reason: (closing ? "收盤" : "分層")
                + (slow ? $"，MIS 變慢只問前 {SlowEveryRoundCount} 名與持倉，其他熱門股輪流" : string.Empty),
            Stocks: Hot(stocks),
            Etfs: Hot(etfs),
            Tdrs: Hot(tdrs),
            Cold: cold,
            HoldingCount: holdingCount,
            OldestColdAge: cold
                .Where(item => states.ContainsKey(item.Ticker))
                .Select(item => Age(item.Ticker, capturedAt))
                .DefaultIfEmpty(TimeSpan.Zero)
                .Max(),
            CoreStocks: coreStocks)
        {
            // 最久沒更新的先問：上一輪時間到沒問完的，這一輪就排在最前面。
            Hot = [.. all.Where(item => hot.Contains(item.Ticker)).OrderBy(item => LastServed(item.Ticker))]
        };
    }

    /// <summary>平常的熱門層，除了核心個股與持倉以外的部分：ETF 前段、六碼 TDR、大漲大跌、還沒確認停牌的。</summary>
    private void AddNormalHot(
        HashSet<string> hot,
        IReadOnlyList<IntradayColdTicker> all,
        IReadOnlyList<(Market Market, string Ticker)> etfs,
        IReadOnlyList<(Market Market, string Ticker)> tdrs,
        bool includePreviousDay)
    {
        AddTopByTurnover(hot, etfs, HotEtfCount, TodayTurnover);

        // 名冊盤中才讀到時，今天還沒有任何 ETF 問過，也先用前一交易日的名次。
        if (includePreviousDay || !etfs.Any(item => states.ContainsKey(item.Ticker)))
        {
            AddTopByTurnover(hot, etfs, HotEtfCount, PreviousDayTurnover);
        }

        foreach (var (_, ticker) in tdrs)
        {
            hot.Add(ticker);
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

        hot.UnionWith(absent.Except(suspended));
    }

    // MIS 變慢時的前段：個股與 ETF 合在一起排。剛開盤時今天的成交值還不完整，取今天與前一交易日較大的那個。
    private HashSet<string> SlowTop(
        IReadOnlyList<(Market Market, string Ticker)> stocks,
        IReadOnlyList<(Market Market, string Ticker)> etfs,
        bool includePreviousDay)
    {
        var top = new HashSet<string>(StringComparer.Ordinal);
        AddTopByTurnover(top, [.. stocks, .. etfs], SlowEveryRoundCount, ticker => SlowTurnover(ticker, includePreviousDay));
        return top;
    }

    private decimal SlowTurnover(string ticker, bool includePreviousDay)
        => includePreviousDay || !states.ContainsKey(ticker) ? TurnoverWeight(ticker) : TodayTurnover(ticker);

    // MIS 變慢時輪流的那一份：平常每輪都問的前段裡，還沒排進這一輪的挑最久沒更新的，補到這一種的名額。
    private void AddSlowRotation(
        HashSet<string> hot,
        IReadOnlyList<(Market Market, string Ticker)> list,
        int top,
        int quota,
        bool includePreviousDay)
    {
        var pool = new HashSet<string>(StringComparer.Ordinal);
        AddTopByTurnover(pool, list, top, ticker => SlowTurnover(ticker, includePreviousDay));
        var room = Math.Max(SlowRotationMinimum, quota - list.Count(item => hot.Contains(item.Ticker)));

        foreach (var ticker in list
            .Select(item => item.Ticker)
            .Where(ticker => pool.Contains(ticker) && !hot.Contains(ticker))
            .OrderBy(LastServed)
            .Take(room)
            .ToArray())
        {
            hot.Add(ticker);
        }
    }

    /// <summary>
    /// 一檔的成交值份量：今天與前一交易日較大的那個。今天的累計值要問到才會更新，
    /// 只看今天的話，從開盤前就沒更新的股票份量會是 0，看不出漏了什麼。
    /// </summary>
    public decimal TurnoverWeight(string ticker) => Math.Max(TodayTurnover(ticker), PreviousDayTurnover(ticker));

    /// <summary>
    /// 熱門個股的核心：今天成交值前 <see cref="HotStockCount"/> 名、所有使用者持倉；
    /// <paramref name="includePreviousDay"/> 時另加前一交易日的前 <see cref="HotStockCount"/> 名。
    /// 分層時每輪都問，也是發布門檻的分母（<see cref="IntradayHotCoverage"/>）。
    /// </summary>
    public HashSet<string> CoreHotStocks(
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
    /// 分層輪用排程時的核心熱門股；全問的輪次（盤前、沒有報價可沿用的第一輪）
    /// 在收到報價後重算：今天的前段加前一交易日的前段與持倉，這樣第一輪就算有一批整批失敗，
    /// 前一交易日的大型股仍在分母裡，看得到缺漏。
    /// </summary>
    public IReadOnlySet<string> PublishGateStocks(
        IntradayRefreshPlan plan,
        IReadOnlyList<(Market Market, string Ticker)> stocks,
        IReadOnlySet<string> holdings)
        => !plan.Full && plan.CoreStocks is { } core
            ? core
            : CoreHotStocks(stocks, holdings, includePreviousDay: true);

    /// <summary>
    /// 記下一次 MIS 請求的結果。新鮮報價更新名次與漲跌；問了卻沒報價的代號列為「可能停牌」，
    /// 確認停牌前每輪都問；整批失敗的代號不算問過，只記下試過的時間（見 <see cref="FailedRetryAfter"/>）。
    /// </summary>
    public void Observe(
        DateOnly tradeDate,
        DateTimeOffset servedAt,
        IReadOnlyList<(Market Market, string Ticker)> asked,
        IReadOnlyList<IntradayQuote> fresh,
        IReadOnlyList<(Market Market, string Ticker)> failed)
    {
        ResetOnNewTradeDate(tradeDate);
        var received = new HashSet<string>(StringComparer.Ordinal);

        foreach (var quote in fresh)
        {
            received.Add(quote.Ticker);
            states[quote.Ticker] = new TickerState(servedAt, quote.EstimatedTradingValue, quote.ChangePercent);
            absent.Remove(quote.Ticker);
            absentAnswers.Remove(quote.Ticker);
            suspended.Remove(quote.Ticker);
            failedAt.Remove(quote.Ticker);
        }

        var failedTickers = failed.Select(item => item.Ticker).ToHashSet(StringComparer.Ordinal);

        foreach (var (_, ticker) in asked)
        {
            if (received.Contains(ticker))
            {
                continue;
            }

            if (failedTickers.Contains(ticker))
            {
                failedAt[ticker] = servedAt;
                continue;
            }

            // MIS 回答了、只是沒有這一檔的報價：算問過，名次與漲跌維持原樣。
            states[ticker] = states.TryGetValue(ticker, out var state)
                ? state with { LastServedAt = servedAt }
                : new TickerState(servedAt, 0m, null);

            // 盤前的空殼不算數：還沒開盤，不能拿來確認停牌。
            if (TimeOnly.FromDateTime(servedAt.ToOffset(TaipeiOffset).DateTime) >= TieredFrom)
            {
                absentAnswers[ticker] = absentAnswers.GetValueOrDefault(ticker) + 1;
            }

            if (absent.Count < AbsentLimit)
            {
                absent.Add(ticker);
            }
        }
    }

    /// <summary>發布之後問到一批冷門股：同 <see cref="Observe"/>，另外記得有報價還沒發布。</summary>
    public void ObserveCold(
        DateOnly tradeDate,
        DateTimeOffset servedAt,
        IReadOnlyList<(Market Market, string Ticker)> asked,
        IReadOnlyList<IntradayQuote> fresh,
        IReadOnlyList<(Market Market, string Ticker)> failed)
    {
        Observe(tradeDate, servedAt, asked, fresh, failed);
        unpublishedCold |= fresh.Count > 0;
    }

    /// <summary>
    /// 盤中換棒：用今天已發布的快照接續，第一輪就能分層，不必先問完全市場。
    /// <paramref name="halted"/> 是快照裡停止交易的代號，列為「沒有報價」，名單才不會中斷。
    /// </summary>
    public void Seed(DateOnly tradeDate, IEnumerable<IntradayQuote> quotes, IEnumerable<string> halted, DateTimeOffset snapshotAt)
    {
        ResetOnNewTradeDate(tradeDate);

        foreach (var quote in quotes)
        {
            states.TryAdd(quote.Ticker,
                new TickerState(quote.QuotedAt ?? snapshotAt, quote.EstimatedTradingValue, quote.ChangePercent));
        }

        foreach (var ticker in halted)
        {
            if (states.TryAdd(ticker, new TickerState(snapshotAt, 0m, null)) && absent.Count < AbsentLimit)
            {
                absent.Add(ticker);
            }
        }
    }

    /// <summary>這一輪已經寫入並發布。收盤後第一次帶著熱門股收盤價發布，之後就只剩冷門股要補。</summary>
    public void MarkPublished(IntradayRefreshPlan plan, DateTimeOffset startedAt)
    {
        unpublishedCold = false;

        if (plan.Total > 0 && startedAt >= ClosingCutoff(startedAt))
        {
            closingHotPublished = true;
        }
    }

    /// <summary>熱門股的收盤價已經發布，剩下的都是補冷門股的收盤價。</summary>
    public bool ClosingHotPublished => closingHotPublished;

    /// <summary>還沒問到收盤價的檔數。</summary>
    public int ClosingRemaining(DateTimeOffset now)
    {
        var from = ClosingCutoff(now);
        return known.Count(ticker => !suspended.Contains(ticker) && !ServedSince(ticker, from));
    }

    /// <summary>
    /// 過了 13:35 還要不要再跑一輪：熱門股收盤價還沒發布、還有代號沒問到收盤價，或問到了還沒發布。
    /// 舊版看到下一輪超過 13:35 就收工，前一輪拖過頭時最後一輪收盤價就不會收。
    /// </summary>
    public bool ClosingPending(DateOnly today, DateTimeOffset now)
    {
        if (!enabled || currentTradeDate != today)
        {
            return false;
        }

        var clock = TimeOnly.FromDateTime(now.DateTime);
        return clock < ClosingDeadline
            ? unpublishedCold || !closingHotPublished || ClosingRemaining(now) > 0
            : unpublishedCold && clock < ClosingDeadline.AddMinutes(5);
    }

    /// <summary>沒有冷門階段時，下一輪幾點開始。盤前或關閉分層時，維持原本的 2 分鐘格子。</summary>
    public DateTimeOffset NextRound(DateTimeOffset startedAt, DateTimeOffset finishedAt)
        => enabled && TimeOnly.FromDateTime(CollectionSchedule.NearestMinute(startedAt).DateTime) >= TieredFrom
            ? CollectionSchedule.NextTieredRound(startedAt, finishedAt)
            : CollectionSchedule.NextRound(finishedAt);

    /// <summary>前一交易日各檔成交值，只用來補開盤初期的熱門名單（見 <see cref="PreviousDayHotUntil"/>）。</summary>
    public void SeedPreviousDay(IReadOnlyDictionary<string, decimal> turnover) => previousDayTurnover = turnover;

    private void ResetOnNewTradeDate(DateOnly tradeDate)
    {
        if (currentTradeDate == tradeDate)
        {
            return;
        }

        states.Clear();
        failedAt.Clear();
        absent.Clear();
        absentAnswers.Clear();
        suspended.Clear();
        slow = false;
        closingHotPublished = false;
        unpublishedCold = false;
        currentTradeDate = tradeDate;
    }

    // 減一秒：Task.Delay 常提早幾十毫秒醒來，13:33 那輪記到的是 13:32:59.98。
    private static DateTimeOffset ClosingCutoff(DateTimeOffset local)
        => new DateTimeOffset(DateOnly.FromDateTime(local.DateTime).ToDateTime(ClosingPriceFrom), local.Offset).AddSeconds(-1);

    private bool ServedSince(string ticker, DateTimeOffset from)
        => states.TryGetValue(ticker, out var state) && state.LastServedAt >= from;

    private DateTimeOffset LastServed(string ticker)
        => states.TryGetValue(ticker, out var state) ? state.LastServedAt : DateTimeOffset.MinValue;

    private TimeSpan Age(string ticker, DateTimeOffset now)
        => states.TryGetValue(ticker, out var state) ? now - state.LastServedAt : NeverAsked;

    // 冷門股的排隊順位：最後問到的時間。剛失敗的暫時算剛問過，才不會每輪都排第一、擋住其他冷門股。
    private DateTimeOffset QueuedSince(string ticker, DateTimeOffset now)
    {
        var served = LastServed(ticker);
        return failedAt.TryGetValue(ticker, out var failed) && failed > served && now - failed < FailedRetryAfter
            ? failed
            : served;
    }

    /// <summary>
    /// 今天的成交值，依問到的時刻換算成全天（<see cref="IntradayTurnoverCalibration.Fallback"/>）。
    /// 09:10 問到的累計值不能直接跟 10:00 問到的比，否則越久沒問的名次越低、越輪不到。只用來排名次，不顯示也不寫入。
    /// </summary>
    private decimal TodayTurnover(string ticker)
        => states.TryGetValue(ticker, out var state)
            ? state.Turnover / (decimal)Math.Max(MinimumElapsedShare, IntradayTurnoverCalibration.Fallback.FractionAt(
                TimeOnly.FromDateTime(state.LastServedAt.ToOffset(TaipeiOffset).DateTime)))
            : 0m;

    // 前一交易日名次除以這一種的熱門名額：個股第 450 名與 ETF 第 150 名一樣接近前段，排在一起。
    private IEnumerable<KeyValuePair<string, double>> FirstLapOrder(
        IReadOnlyList<(Market Market, string Ticker)> list, int hotCount)
        => list
            .Where(item => PreviousDayTurnover(item.Ticker) > 0)
            .OrderByDescending(item => PreviousDayTurnover(item.Ticker))
            .Select((item, index) => KeyValuePair.Create(item.Ticker, (index + 1d) / hotCount));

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

/// <summary>發布之後才問的一檔。<paramref name="Kind"/> 是它來自哪一份清單（個股、ETF、六碼 TDR）。</summary>
public readonly record struct IntradayColdTicker(Market Market, string Ticker, StockKind Kind);

/// <summary>
/// 一輪要問 MIS 的代號。<see cref="Stocks"/>／<see cref="Etfs"/>／<see cref="Tdrs"/> 在發布前問：
/// 分層時只有熱門層，全問（<see cref="Full"/>）時是整份清單；三者都空代表熱門股收盤價已發布，這一輪只發布剛補到的冷門股。
/// <see cref="Cold"/> 在發布後才問，由舊到新。<see cref="CoreStocks"/> 是發布門檻的核心熱門個股，全問時為 null。
/// </summary>
public sealed record IntradayRefreshPlan(
    bool Full,
    string Reason,
    IReadOnlyList<(Market Market, string Ticker)> Stocks,
    IReadOnlyList<(Market Market, string Ticker)> Etfs,
    IReadOnlyList<(Market Market, string Ticker)> Tdrs,
    IReadOnlyList<IntradayColdTicker> Cold,
    int HoldingCount = 0,
    TimeSpan OldestColdAge = default,
    IReadOnlySet<string>? CoreStocks = null)
{
    /// <summary>分層輪發布前要問的代號，三種混在一起、最久沒更新的在前；全問時是空的。</summary>
    public IReadOnlyList<IntradayColdTicker> Hot { get; init; } = [];

    /// <summary>發布前要問幾檔。</summary>
    public int Total => Stocks.Count + Etfs.Count + Tdrs.Count;

    public static IntradayRefreshPlan All(
        IReadOnlyList<(Market Market, string Ticker)> stocks,
        IReadOnlyList<(Market Market, string Ticker)> etfs,
        IReadOnlyList<(Market Market, string Ticker)> tdrs,
        string reason)
        => new(true, reason, stocks, etfs, tdrs, []);

    /// <summary>
    /// 發布之後要問的代號：熱門股先補，再來才是冷門股。時間到沒問到的（<paramref name="unasked"/>）排在讀取失敗的前面，
    /// 剛失敗的那批很可能再卡滿一次逾時。
    /// </summary>
    public IReadOnlyList<IntradayColdTicker> AfterPublish(IReadOnlySet<string> failed, IReadOnlySet<string>? unasked = null)
        =>
        [
            .. Hot.Where(item => unasked?.Contains(item.Ticker) == true),
            .. Hot.Where(item => failed.Contains(item.Ticker) && unasked?.Contains(item.Ticker) != true),
            .. Cold
        ];

    /// <summary>這一路實際問了誰：扣掉時間到沒問到的。</summary>
    public static IReadOnlyList<(Market Market, string Ticker)> Asked(
        IReadOnlyList<(Market Market, string Ticker)> list, IReadOnlySet<string> unasked)
        => unasked.Count == 0 ? list : [.. list.Where(item => !unasked.Contains(item.Ticker))];

    /// <summary>給補洞用的「這一路實際問了誰」；全問時為 null（整群都問了）。</summary>
    public IReadOnlySet<string>? Requested(
        IReadOnlyList<(Market Market, string Ticker)> list, IReadOnlySet<string>? unasked = null)
        => Full ? null : list.Select(item => item.Ticker).Where(ticker => unasked?.Contains(ticker) != true)
            .ToHashSet(StringComparer.Ordinal);
}
