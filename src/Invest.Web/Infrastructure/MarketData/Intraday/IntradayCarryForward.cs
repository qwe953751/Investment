using Invest.Web.Domain.Stocks;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 這一輪沒讀到的代號，沿用同一檔「剛剛才收到」的報價補洞，不要為了一批的抖動丟掉整輪。
///
/// 背景（2026-10-05 盤中實測）：全市場分十四批請求，單批重試三次仍失敗的機率約 2%，
/// 一輪就約有四分之一的機率至少一批失敗、整輪 2,400 檔作廢——當天 125 輪裡有 30 輪這樣丟掉，
/// 最長一次畫面停了 12 分鐘。失敗多半是 MIS 一陣子（數分鐘）的內部錯誤（只回空白行），
/// 重試救不回來，但那一批的報價其實只是「晚了一兩輪」，不是「錯的」。
///
/// <para>
/// 補洞有兩種來源，規則都刻意保守，補洞不能掩蓋真正的故障：
/// </para>
/// <list type="number">
/// <item><description>
/// <b>整批讀取失敗</b>（<see cref="IntradaySnapshot.MissingTickers"/>）：缺席代號至少
/// <see cref="MinCarryShare"/> 補得到才算過（停牌個股本來就沒有報價可補），
/// 補不齊（第一輪、換棒重啟、同一批持續失敗超過 <see cref="MaxAge"/>）且呼叫端要求必須完整時，這輪照舊作廢。
/// </description></item>
/// <item><description>
/// <b>悄悄消失</b>：上一輪還有報價、這一輪沒有，而且不在失敗清單裡（MIS 回應正常但少了幾十檔，
/// 2026-10-06 實測過一輪少 121 檔）。這種情況原本只有 80% 的整體健康門檻擋得住大範圍缺漏，
/// 小於兩成的缺漏會被默默寫進快照。一次消失的代號超過 <see cref="MaxVanishedShare"/>
/// 代表 MIS 大範圍異常，不補，交給健康門檻判斷。
/// </description></item>
/// </list>
///
/// 補進來的是 MIS 原始報價（累計量沒有變）。後面逐輪累加金額的
/// <see cref="IntradayTurnoverAccumulator"/> 因此視為「這段時間沒有新成交」，
/// 等下一輪新鮮資料回來，新增的量會一次用當時的價補上，金額不會少算也不會重複算。
/// 只補同一交易日、<see cref="MaxAge"/> 以內剛收到的報價。
///
/// <para>
/// <b>第三種來源：排程沿用</b>（2026-12-18 起）。分層抓取（<see cref="IntradayRefreshPlanner"/>）
/// 每輪只問熱門股與一部分冷門股，這一輪沒排到的代號沿用最後一次收到的報價，
/// 並記下報價時間（<see cref="IntradayQuote.QuotedAt"/>）讓網站標示。2026-12-22 使用者定案：超過
/// <see cref="MaxAge"/> 也保留、不從排行消失，只記在 <see cref="CarryReport.Expired"/> 用來通知。沒排到的代號不參與「悄悄消失」的比較——沒問就不會有回應，不是 MIS 異常。
/// </para>
///
/// <para>
/// <b>上限從 5 分鐘改成 15 分鐘的原因</b>（使用者 2026-12-18 定案）：12/17 開盤後每輪要 8 分鐘以上，
/// 上一輪的報價一律超過 5 分鐘，任何一批失敗都「補回 0 檔」而整輪不發布，
/// 量能曲線上 10:27→11:14 空了 47 分鐘。改成 15 分鐘後，再加一道防線：同一檔<b>連續兩次</b>
/// 被問都整批失敗就不再補（<see cref="MaxConsecutiveFailuresToCarry"/>），持續故障仍會現形。
/// </para>
///
/// <para>
/// <b>2026-12-21 使用者定案改成 20 分鐘</b>：當天 MIS 開盤後每秒只答約 2 檔，15 分鐘內輪不完冷門股，
/// 分層抓取只能整輪全問（一輪 21 分鐘）。放寬到 20 分鐘，讓冷門股輪流的時間多一些、熱門股更常更新。
/// </para>
///
/// <para>
/// <b>連續失敗的也保留、但不算補回</b>（2026-12-23 使用者定案）：當天 10:35 那一輪少了 95 檔，
/// 連續失敗的代號直接從排行消失。現在保留最後報價並標示時間（<see cref="KeptFailures"/>），
/// 發布門檻與通知仍把它們當缺漏——否則 MIS 壞掉時，舊報價會被當成最新行情一直發布。
/// </para>
/// </summary>
public sealed class IntradayCarryForward
{
    /// <summary>補洞用的報價最多可以舊到多久（以輪次開始時間計）。也是分層抓取冷門股的年齡上限。</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(20);

    /// <summary>同一檔連續整批失敗幾次以內才補。第二次連續失敗就不補，算缺漏。</summary>
    public const int MaxConsecutiveFailuresToCarry = 1;

    /// <summary>整批失敗的缺席代號中，補得到的比例下限。留 10% 是因為停牌個股本來就沒有報價可補。</summary>
    public const double MinCarryShare = 0.9;

    /// <summary>一次悄悄消失的代號最多占這一群的多少比例才補；超過代表 MIS 大範圍異常，不補。</summary>
    public const double MaxVanishedShare = 0.25;

    private readonly Dictionary<string, Dictionary<string, (IntradayQuote Quote, DateTimeOffset FreshAt)>> groups
        = new(StringComparer.Ordinal);

    private readonly Dictionary<Market, (MarketIndexQuote Quote, DateTimeOffset FreshAt)> latestIndices = [];

    // 每一檔連續整批失敗的次數；收到新鮮報價就歸零。
    private readonly Dictionary<string, Dictionary<string, int>> failureStreaks = new(StringComparer.Ordinal);

    private DateOnly? currentTradeDate;

    /// <summary>最近一次 <see cref="Complete"/> 的補洞結果，給呼叫端寫日誌用。</summary>
    public CarryReport LastReport { get; private set; } = new(0, 0, 0, 0);

    /// <summary>
    /// 最近一次 <see cref="Complete"/> 裡連續失敗或報價太舊、只為了不從畫面消失而保留的代號。
    /// 有報價可以顯示，但不能算進發布門檻。
    /// </summary>
    public IReadOnlySet<string> KeptFailures { get; private set; } = new HashSet<string>();

    /// <summary>目前記著幾檔（所有群組合計）。診斷與測試用。</summary>
    public int TrackedCount => groups.Values.Sum(group => group.Count);

    /// <summary>
    /// 一次補洞的結果：整批失敗缺席幾檔、補回幾檔；悄悄消失幾檔、補回幾檔；
    /// 這一輪沒排到（分層抓取）的有報價代號幾檔、其中沿用的報價還在 <see cref="MaxAge"/> 以內的幾檔；
    /// 整批失敗又補不回來、只保留最後報價供顯示的幾檔（<see cref="KeptFailures"/>，不算在補回）。
    /// </summary>
    public readonly record struct CarryReport(
        int Missing,
        int CarriedMissing,
        int Vanished,
        int CarriedVanished,
        int Scheduled = 0,
        int CarriedScheduled = 0,
        int KeptMissing = 0)
    {
        /// <summary>沒排到、報價又已超過 <see cref="MaxAge"/> 的檔數。仍沿用最後報價並標示時間，太多時才通知。</summary>
        public int Expired => Scheduled - CarriedScheduled;
    }

    /// <summary>換一天就重來：昨天的報價與指數不能拿來補今天。</summary>
    private void ResetOnNewTradeDate(DateOnly tradeDate)
    {
        if (currentTradeDate == tradeDate)
        {
            return;
        }

        groups.Clear();
        latestIndices.Clear();
        failureStreaks.Clear();
        currentTradeDate = tradeDate;
    }

    /// <summary>
    /// 加權與櫃買指數跟著第一批一起請求，那一批失敗時這一輪就沒有指數，
    /// 市場熱絡程度的趨勢分數會缺一塊。指數沒收到時沿用 <see cref="MaxAge"/> 內最近一次的值。
    /// </summary>
    public IReadOnlyList<MarketIndexQuote> CompleteIndices(
        DateOnly tradeDate,
        DateTimeOffset capturedAt,
        IReadOnlyList<MarketIndexQuote> fresh)
    {
        ResetOnNewTradeDate(tradeDate);

        foreach (var index in fresh)
        {
            latestIndices[index.Market] = (index, capturedAt);
        }

        var result = new List<MarketIndexQuote>(fresh);

        foreach (var market in new[] { Market.Twse, Market.Tpex })
        {
            if (result.All(index => index.Market != market)
                && latestIndices.TryGetValue(market, out var entry)
                && capturedAt - entry.FreshAt <= MaxAge)
            {
                result.Add(entry.Quote);
            }
        }

        return result.Count == fresh.Count ? fresh : [.. result.OrderBy(index => index.Market)];
    }

    /// <summary>
    /// 記下這一輪新鮮收到的報價，並把沒讀到的代號中能補的補回來。
    /// </summary>
    /// <param name="group">
    /// 報價群組（例如個股、ETF、TDR）。「悄悄消失」只在同一群組內比較，
    /// 否則 ETF 沒有出現在個股那一路的回應裡就會被誤當成消失。
    /// </param>
    /// <param name="tradeDate">這一輪的交易日；換日時所有快取清空。</param>
    /// <param name="capturedAt">這一輪開始抓的時間，用來判斷舊報價是否還能補。</param>
    /// <param name="fresh">這一輪實際從 MIS 收到的報價。</param>
    /// <param name="missing">這一輪整批讀取失敗的代號（<see cref="IntradaySnapshot.MissingTickers"/>）。</param>
    /// <param name="required">
    /// true 表示整批失敗的缺漏不補齊就不能寫入這一輪（個股）；補不齊時丟例外。
    /// false 表示額外資料源（ETF、TDR），補不齊就是這輪缺那幾檔，不影響其他資料。
    /// </param>
    /// <param name="requested">
    /// 這一輪實際問 MIS 的代號（分層抓取時只是一部分）。null 代表整群都問了（原本的行為）。
    /// 不在這裡面的代號沿用最後一次收到的報價（排程沿用），不當成悄悄消失。
    /// </param>
    public IReadOnlyList<IntradayQuote> Complete(
        string group,
        DateOnly tradeDate,
        DateTimeOffset capturedAt,
        IReadOnlyList<IntradayQuote> fresh,
        IReadOnlyList<(Market Market, string Ticker)> missing,
        bool required,
        IReadOnlySet<string>? requested = null)
    {
        ResetOnNewTradeDate(tradeDate);

        if (!groups.TryGetValue(group, out var latest))
        {
            latest = new Dictionary<string, (IntradayQuote, DateTimeOffset)>(StringComparer.Ordinal);
            groups[group] = latest;
        }

        if (!failureStreaks.TryGetValue(group, out var streaks))
        {
            streaks = new Dictionary<string, int>(StringComparer.Ordinal);
            failureStreaks[group] = streaks;
        }

        var freshTickers = fresh.Select(quote => quote.Ticker).ToHashSet(StringComparer.Ordinal);
        var missingTickers = missing.Select(item => item.Ticker).ToHashSet(StringComparer.Ordinal);

        bool WasRequested(string ticker) => requested is null || requested.Contains(ticker);

        // 先挑出「上一輪還有、這一輪沒有」的代號，要在用這一輪的報價覆寫快取之前。
        // 這一輪沒問的代號（分層抓取沒排到）另外算排程沿用。
        var vanished = latest
            .Where(pair => !freshTickers.Contains(pair.Key)
                && !missingTickers.Contains(pair.Key)
                && WasRequested(pair.Key)
                && capturedAt - pair.Value.FreshAt <= MaxAge)
            .Select(pair => AsOf(pair.Value))
            .ToArray();
        var scheduled = latest
            .Where(pair => !freshTickers.Contains(pair.Key)
                && !missingTickers.Contains(pair.Key)
                && !WasRequested(pair.Key))
            .Select(pair => pair.Value)
            .ToArray();

        foreach (var quote in fresh)
        {
            latest[quote.Ticker] = (quote, capturedAt);
            streaks.Remove(quote.Ticker);
        }

        // 一、整批失敗的代號。同一檔若另一批已經有新鮮報價（理論上不會發生），以新鮮的為準，不算缺席。
        // 連續第二次整批失敗就不算補回：持續故障要讓缺漏與通知現形，不能一直拿舊報價撐著。
        // 只是最後報價仍留在快照裡並標示時間，不讓那幾檔從畫面消失。
        var stillMissing = missing.Where(item => !freshTickers.Contains(item.Ticker)).ToArray();
        var carried = new List<IntradayQuote>(stillMissing.Length);
        var kept = new Dictionary<string, IntradayQuote>(StringComparer.Ordinal);

        foreach (var (_, ticker) in stillMissing)
        {
            var streak = streaks.GetValueOrDefault(ticker) + 1;
            streaks[ticker] = streak;

            if (!latest.TryGetValue(ticker, out var entry))
            {
                continue;
            }

            if (streak <= MaxConsecutiveFailuresToCarry && capturedAt - entry.FreshAt <= MaxAge)
            {
                carried.Add(AsOf(entry));
            }
            else
            {
                kept[ticker] = AsOf(entry);
            }
        }

        if (required && stillMissing.Length > 0 && carried.Count < stillMissing.Length * MinCarryShare)
        {
            throw new InvalidOperationException(
                $"有 {stillMissing.Length} 檔整批讀取失敗，但只有 {carried.Count} 檔有 {MaxAge.TotalMinutes:0} 分鐘內、"
                + $"而且不是連續失敗的報價可以沿用（至少要 {MinCarryShare:P0}）；這一輪不寫入，避免寫進殘缺的快照。");
        }

        // 二、悄悄消失的代號：一次消失太多代表 MIS 大範圍異常，不補，讓整體健康門檻去判斷。
        var carriedFromMissing = carried.Count;
        var groupSize = freshTickers.Count + vanished.Length;

        if (vanished.Length > 0 && vanished.Length <= groupSize * MaxVanishedShare)
        {
            carried.AddRange(vanished);
        }

        var carriedFromVanished = carried.Count - carriedFromMissing;

        // 三、排程沿用：這一輪沒排到的代號一律沿用最後一次收到的報價，並帶著報價時間；超過上限的只多記一筆。
        carried.AddRange(scheduled.Select(AsOf));
        carried.AddRange(kept.Values);
        KeptFailures = kept.Keys.ToHashSet(StringComparer.Ordinal);
        var scheduledInTime = scheduled.Count(entry => capturedAt - entry.FreshAt <= MaxAge);

        LastReport = new CarryReport(
            stillMissing.Length,
            carriedFromMissing,
            vanished.Length,
            carriedFromVanished,
            scheduled.Length,
            scheduledInTime,
            kept.Count);

        return carried.Count == 0 ? fresh : [.. fresh, .. carried];
    }

    /// <summary>
    /// 收下發布之後才問到的冷門股報價：只更新「最後一次收到的報價」，下一次發布時由
    /// <see cref="Complete"/> 當成排程沿用帶上去。
    /// </summary>
    public void Absorb(string group, DateOnly tradeDate, DateTimeOffset receivedAt, IReadOnlyList<IntradayQuote> quotes)
    {
        ResetOnNewTradeDate(tradeDate);

        if (!groups.TryGetValue(group, out var latest))
        {
            groups[group] = latest = new Dictionary<string, (IntradayQuote, DateTimeOffset)>(StringComparer.Ordinal);
        }

        var streaks = failureStreaks.GetValueOrDefault(group);

        foreach (var quote in quotes)
        {
            latest[quote.Ticker] = (quote, receivedAt);
            streaks?.Remove(quote.Ticker);
        }
    }

    /// <summary>
    /// 盤中換棒：把今天已發布的快照放回來當「最後一次收到的報價」，已經有報價的代號不動。
    /// 快照裡的基準價與漲跌已經用權息規則換算過，要先還原成 MIS 的昨收，後面重算一次才不會重複換算。
    /// </summary>
    public int Seed(string group, DateOnly tradeDate, IEnumerable<IntradayQuote> quotes, DateTimeOffset snapshotAt)
    {
        ResetOnNewTradeDate(tradeDate);
        var known = groups.GetValueOrDefault(group);
        var seeded = 0;

        foreach (var quote in quotes.Where(quote => known?.ContainsKey(quote.Ticker) != true).ToArray())
        {
            Absorb(group, tradeDate, quote.QuotedAt ?? snapshotAt, [WithoutAdjustment(quote)]);
            seeded++;
        }

        return seeded;
    }

    private static IntradayQuote AsOf((IntradayQuote Quote, DateTimeOffset FreshAt) entry)
        => entry.Quote with { QuotedAt = entry.FreshAt };

    private static IntradayQuote WithoutAdjustment(IntradayQuote quote)
    {
        var reference = quote.RawPreviousClose ?? quote.ReferencePrice;

        return quote with
        {
            QuotedAt = null,
            ReferencePrice = reference,
            ChangePercent = reference is > 0m && quote.Price is { } price
                ? decimal.Round((price - reference.Value) / reference.Value * 100m, 2)
                : null,
            WeeklyChangePercent = null,
            MonthlyChangePercent = null,
            YearToDateChangePercent = null,
            WeeklyFromListing = false,
            MonthlyFromListing = false,
            YearToDateFromListing = false,
            AdjustmentFactor = null
        };
    }
}

/// <summary>
/// 熱門個股的報價齊不齊——這是盤中輪次能不能發布的門檻（2026-12-21 使用者定案：發布只以熱門股當分母）。
/// <paramref name="Count"/> 是熱門個股檔數（成交值前段與所有使用者持倉，見
/// <see cref="IntradayRefreshPlanner.PublishGateStocks"/>）；<paramref name="Available"/> 是其中有報價（新鮮或沿用）的檔數；
/// <paramref name="Missing"/>／<paramref name="CarriedMissing"/> 是其中整批讀取失敗、以及失敗後補回的檔數。
/// 冷門股輪不到、過期或整批失敗都不算進來，只發通知、不擋發布。
/// </summary>
internal readonly record struct IntradayHotCoverage(int Count, int Available, int Missing, int CarriedMissing)
{
    /// <summary>熱門個股八成有報價、整批失敗的九成補得回來，才算可以發布（比例與原本全市場門檻相同）。</summary>
    internal bool Passes => Count > 0
        && Available >= Math.Ceiling(Count * IntradayStockCoverage.MinimumQuoteShare)
        && CarriedMissing >= Missing * IntradayCarryForward.MinCarryShare;

    /// <param name="hot">熱門個股代號。</param>
    /// <param name="quotes">補洞之後這一輪的全部報價（新鮮＋沿用）。</param>
    /// <param name="batchMissing">這一輪 MIS 整批讀取失敗的代號（補洞之前）。</param>
    /// <param name="keptFailures">只為了顯示而保留舊報價的代號（<see cref="IntradayCarryForward.KeptFailures"/>），不算有報價。</param>
    /// <param name="staleBefore">
    /// 報價時間早於這個時刻的不算有報價。時間到沒問到的熱門股沿用舊報價，但 MIS 一直答不出來時，
    /// 不能把越來越舊的報價當成最新行情一直發布。
    /// </param>
    internal static IntradayHotCoverage Measure(
        IReadOnlySet<string> hot,
        IEnumerable<IntradayQuote> quotes,
        IEnumerable<(Market Market, string Ticker)> batchMissing,
        IReadOnlySet<string>? keptFailures = null,
        DateTimeOffset? staleBefore = null)
    {
        var quoted = quotes
            .Where(quote => staleBefore is null || quote.QuotedAt is null || quote.QuotedAt >= staleBefore)
            .Select(quote => quote.Ticker)
            .Where(ticker => hot.Contains(ticker) && keptFailures?.Contains(ticker) != true)
            .ToHashSet(StringComparer.Ordinal);
        var missing = batchMissing.Select(item => item.Ticker).Where(hot.Contains).ToHashSet(StringComparer.Ordinal);

        return new IntradayHotCoverage(
            hot.Count,
            quoted.Count,
            missing.Count,
            missing.Count(quoted.Contains));
    }
}

/// <summary>
/// 個股盤中輪次的通知與完整行情品質條件。
/// <paramref name="Requested"/> 是整份個股清單的檔數（全市場 80% 覆蓋的分母）；
/// <paramref name="Asked"/> 是這一輪實際問 MIS 的檔數（分層抓取時只是一部分，25% 整批缺漏通知的分母），
/// 0 代表整份清單都問了。<paramref name="HotAsked"/>／<paramref name="HotMissing"/> 是熱門層問了幾檔、
/// 其中幾檔整批失敗（2026-12-18 起：熱門層是排行與持倉的主體，缺漏門檻比全市場嚴）。
/// <paramref name="Hot"/> 是熱門個股的發布門檻（2026-12-21 起）；有給而且不是空的時候，能不能發布只看它，
/// 全市場是否齊全改成只決定通知與要不要寫進量能曲線（<see cref="WholeMarketComplete"/>）。
/// </summary>
internal readonly record struct IntradayStockCoverage(
    int Requested,
    int Available,
    IntradayCarryForward.CarryReport Carry,
    int Asked = 0,
    int HotAsked = 0,
    int HotMissing = 0,
    IntradayHotCoverage? Hot = null,
    double? FreshTurnoverShare = null)
{
    internal const double MinimumQuoteShare = 0.8;

    /// <summary>
    /// 量能曲線：報價夠新的個股至少要占全市場成交值這個比例（2026-12-24 使用者定案）。舊版要求檔數八成夠新，
    /// 冷門股一慢就不寫，當天缺 40／65 輪；但那些輪次夠新的個股都占成交值 95.7% 以上，總額約只少算 0.6%（開盤初期最多約 4%）。
    /// </summary>
    internal const double MinimumFreshTurnoverShare = 0.95;

    /// <summary>熱門層整批失敗超過這個比例就通知。</summary>
    internal const double HotLossWarningShare = 0.1;

    /// <summary>報價超過沿用上限還沒更新的檔數，超過清單的這個比例就通知（正常應為 0）。</summary>
    internal const double ExpiredWarningShare = 0.01;

    private int AskedCount => Asked > 0 ? Asked : Requested;

    /// <summary>報價夠新的檔數：扣掉過期的冷門股與連續失敗後只供顯示的報價。</summary>
    internal int Current => Available - Carry.Expired - Carry.KeptMissing;

    // 過期的冷門股仍留在快照裡，但不能算成「有報價」：全市場成交額偏舊，不該寫進校準用的量能曲線。
    // 有成交值比例時看比例；檔數那一關只確認清單大致齊全。
    internal bool HasMinimumQuotes => Requested > 0
        && (FreshTurnoverShare is { } share
            ? share >= MinimumFreshTurnoverShare
                && Available - Carry.KeptMissing >= Math.Ceiling(Requested * MinimumQuoteShare)
            : Current >= Math.Ceiling(Requested * MinimumQuoteShare));
    internal bool HasExcessiveBatchLoss => Carry.Missing > AskedCount * MisIntradayClient.BatchLossWarningShare;
    internal bool HasExcessiveHotLoss => HotAsked > 0 && HotMissing > HotAsked * HotLossWarningShare;
    internal bool HasExpiredQuotes => Carry.Expired > Requested * ExpiredWarningShare;

    /// <summary>
    /// 全市場齊全：整份清單八成有報價、整批失敗的九成補得回來（2026-12-21 改版前的發布門檻）。
    /// 現在只決定這一輪要不要寫進量能曲線——冷門股缺一塊時全市場成交額會偏低，寫進去會污染校準用的曲線。
    /// </summary>
    internal bool WholeMarketComplete => HasMinimumQuotes && Carry.CarriedMissing >= Carry.Missing * IntradayCarryForward.MinCarryShare;

    /// <summary>能不能發布：有熱門個股門檻就只看熱門個股；沒有（例如沒有前一日成交值也沒有持倉）才退回全市場。</summary>
    internal bool CanPublish => Hot is { Count: > 0 } hot ? hot.Passes : WholeMarketComplete;

    /// <summary>熱門個股超過一成沒有夠新的報價（太久沒問到、連續失敗或根本沒有）。</summary>
    internal bool HasStaleHotQuotes => Hot is { Count: > 0 } hot && hot.Count - hot.Available > hot.Count * HotLossWarningShare;

    /// <summary>
    /// 要不要在網站亮黃色警報：只看熱門股真的缺漏（2026-12-24 使用者定案）。冷門股過期或不寫量能曲線只記在日誌
    /// （<see cref="NeedsNotice"/>）——當天這則警報因此亮了將近四小時，等於沒有警報。
    /// </summary>
    internal bool NeedsWarning => HasExcessiveBatchLoss || HasExcessiveHotLoss || HasStaleHotQuotes || !CanPublish;

    /// <summary>網站警報的文字：說清楚缺多少、畫面上看到的是什麼。每輪更新，訊息才不會停在幾小時前的狀況。</summary>
    internal string DescribeWarning(DateTimeOffset localTime)
    {
        var parts = new List<string>();

        if (HotMissing > 0)
        {
            parts.Add($"這一輪有 {HotMissing}/{HotAsked} 檔熱門股沒有抓到新報價");
        }
        else if (Carry.Missing > 0)
        {
            parts.Add($"這一輪有 {Carry.Missing}/{AskedCount} 檔個股沒有抓到新報價");
        }

        if (HasStaleHotQuotes && Hot is { } hot)
        {
            parts.Add($"{hot.Count - hot.Available}/{hot.Count} 檔熱門股沒有 {IntradayCarryForward.MaxAge.TotalMinutes:0} 分鐘內的報價");
        }

        if (parts.Count == 0)
        {
            parts.Add($"個股只有 {Available}/{Requested} 檔有報價");
        }

        return $"{localTime:MM/dd HH:mm} {string.Join("；", parts)}。"
            + (CanPublish
                ? "先顯示上一次的價格並標示時間，發布後最先補問。"
                : "熱門股報價不足，這一輪沒有發布，網站停在上一次的內容，收集會繼續。");
    }

    /// <summary>要不要在日誌留一行說明。</summary>
    internal bool NeedsNotice => NeedsWarning || HasExpiredQuotes || !WholeMarketComplete;

    /// <summary>報價夠新的個股占全市場成交值的比例。清單上沒有報價、過期、或只供顯示的舊報價都算不夠新。</summary>
    /// <param name="weightOf">一檔的成交值份量（<see cref="IntradayRefreshPlanner.TurnoverWeight"/>）。</param>
    internal static double? MeasureFreshTurnover(
        IEnumerable<string> universe,
        IEnumerable<IntradayQuote> quotes,
        Func<string, decimal> weightOf,
        DateTimeOffset staleBefore,
        IReadOnlySet<string> keptFailures)
    {
        var fresh = quotes
            .Where(quote => (quote.QuotedAt is null || quote.QuotedAt >= staleBefore) && !keptFailures.Contains(quote.Ticker))
            .Select(quote => quote.Ticker)
            .ToHashSet(StringComparer.Ordinal);
        var total = 0m;
        var current = 0m;

        foreach (var ticker in universe)
        {
            var weight = weightOf(ticker);
            total += weight;
            current += fresh.Contains(ticker) ? weight : 0m;
        }

        // 完全沒有成交值可以比（讀不到前一交易日、今天也還沒成交）時退回看檔數。
        return total > 0m ? (double)(current / total) : null;
    }
}
