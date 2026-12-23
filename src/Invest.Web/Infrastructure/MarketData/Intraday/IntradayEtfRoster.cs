using Invest.Web.Domain.Stocks;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 盤中收集要問哪些 ETF。上市、上櫃的官方名冊分開讀，讀不到的那一邊先用備援清單頂著，
/// 每 <see cref="RetryInterval"/> 再試官方名冊，讀到就換回來（2026-12-23 使用者定案）。
///
/// <para>
/// 背景：2026-12-23 盤中換棒時櫃買中心的名冊回 HTTP 525。舊寫法要求兩邊都成功，任一邊失敗就整輪不收 ETF、
/// 10 分鐘後才再試，結果 11:32～11:55 的快照一檔 ETF 都沒有。
/// </para>
/// </summary>
public sealed class IntradayEtfRoster
{
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(2);

    private static readonly Market[] Markets = [Market.Twse, Market.Tpex];

    private readonly Dictionary<Market, string[]> official = [];
    private readonly Dictionary<Market, string[]> backup = [];
    private readonly Dictionary<Market, string> failures = [];
    private DateTimeOffset retryAt = DateTimeOffset.MinValue;
    private bool tried;

    /// <summary>單次讀取的上限。名冊只是輔助，卡住時不能拖住熱門股的發布。</summary>
    internal TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>要問的 ETF；一檔都沒有時是 null（這一輪不收 ETF）。</summary>
    public IReadOnlyList<(Market Market, string Ticker)>? Universe { get; private set; }

    /// <summary>目前靠備援清單頂著的代號。這些只是「可能還在名冊上」，沒有報價時不能判成停止交易。</summary>
    public IReadOnlySet<string> BackupTickers { get; private set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>官方名冊讀不到的原因，例如「上櫃名冊讀取失敗（HTTP 525）」；兩邊都讀到時是 null。</summary>
    public string? FailureSummary => failures.Count == 0
        ? null
        : string.Join("、", Markets.Where(failures.ContainsKey).Select(market => $"{Label(market)}名冊讀取失敗（{failures[market]}）"));

    /// <summary>有市場連備援清單都沒有：那個市場的 ETF 這一輪完全不會收，一定要算缺漏。</summary>
    public bool HasMissingMarket => Markets.Any(market => !official.ContainsKey(market) && !backup.ContainsKey(market));

    /// <summary>還有市場讀不到、又沒有備援清單可用。呼叫端據此決定要不要去載入備援來源。</summary>
    public bool NeedsBackup => tried && HasMissingMarket;

    public bool ShouldRead(DateTimeOffset now) => official.Count < Markets.Length && now >= retryAt;

    /// <summary>
    /// 只讀還沒成功的市場。第一次當場多試一次；之後已經隔 <see cref="RetryInterval"/> 再試，每次只打一次。
    /// 除了外層要求停止之外不丟例外。
    /// </summary>
    public async Task ReadAsync(
        Func<Market, CancellationToken, Task<IReadOnlyList<TaiwanEtf>>> read,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var attempts = tried ? 1 : 2;
        var pending = Markets.Where(market => !official.ContainsKey(market)).ToArray();
        var results = await Task.WhenAll(pending.Select(market => ReadMarketAsync(read, market, attempts, cancellationToken)));
        tried = true;

        foreach (var (market, tickers, failure) in results)
        {
            if (tickers is null)
            {
                failures[market] = failure!;
                continue;
            }

            official[market] = tickers;
            failures.Remove(market);
            backup.Remove(market);
        }

        retryAt = now + RetryInterval;
        Rebuild();
    }

    /// <summary>
    /// 給讀不到的市場補上備援清單：今天已發布快照裡的 ETF，加上前一交易日行情裡的 ETF。
    /// 兩個來源取聯集——快照可能剛好缺了幾檔，前一交易日的清單補得回來。已經有備援的市場不重算。
    /// </summary>
    public void UseBackup(
        IEnumerable<(Market Market, string Ticker)> published,
        IEnumerable<(Market Market, string Ticker)> previousDay)
    {
        var candidates = published.Concat(previousDay).ToArray();

        foreach (var market in Markets.Where(market => !official.ContainsKey(market) && !backup.ContainsKey(market)))
        {
            var tickers = Clean(candidates.Where(item => item.Market == market).Select(item => item.Ticker));

            if (tickers.Length > 0)
            {
                backup[market] = tickers;
            }
        }

        Rebuild();
    }

    private async Task<(Market Market, string[]? Tickers, string? Failure)> ReadMarketAsync(
        Func<Market, CancellationToken, Task<IReadOnlyList<TaiwanEtf>>> read,
        Market market,
        int attempts,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AttemptTimeout);

            try
            {
                return (market, Clean((await read(market, timeout.Token)).Select(security => security.Ticker)), null);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= attempts)
                {
                    return (market, null, Describe(exception));
                }
            }

            await Task.Delay(RetryDelay, cancellationToken);
        }
    }

    private void Rebuild()
    {
        (Market Market, string Ticker)[] all = [.. Markets.SelectMany(market =>
            (official.GetValueOrDefault(market) ?? backup.GetValueOrDefault(market) ?? []).Select(ticker => (market, ticker)))];
        Universe = all.Length > 0 ? all : null;
        BackupTickers = backup.Values.SelectMany(tickers => tickers).ToHashSet(StringComparer.Ordinal);
    }

    // 外幣交易線（K／C 結尾）台股頁籤不顯示，也就不必每輪白問。
    private static string[] Clean(IEnumerable<string> tickers)
        => [.. tickers.Where(ticker => !TaiwanSecurityRules.IsForeignCurrencyEtfLine(ticker))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    // 原因會顯示在公開網站的警報裡，只寫狀態碼或種類，不放例外原文。
    private static string Describe(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        HttpRequestException => "連線失敗",
        OperationCanceledException => "逾時",
        InvalidDataException or System.Text.Json.JsonException => "回應格式不符",
        _ => exception.GetType().Name
    };

    private static string Label(Market market) => market == Market.Twse ? "上市" : "上櫃";
}
