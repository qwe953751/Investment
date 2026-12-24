using System.Globalization;
using System.Text;
using System.Text.Json;
using Invest.Web.Domain.Stocks;
using Invest.Web.Features.TradingValueRanking.Models;
using Invest.Web.Infrastructure.MarketData;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 讀取證交所的盤中即時報價（MIS）。上市與上櫃共用同一支端點，靠代號前綴區分。
///
/// 這支 API 必須逐檔指名，一次最多約 200 檔（實測 150 可以、250 會回「參數不足」），
/// 所以全市場要拆成十幾次請求。回傳的成交量是自開盤累計，
/// 因此任何時間點開始抓都拿得到當日完整數字，不必從九點就掛著。
/// </summary>
public sealed class MisIntradayClient(
    HttpClient httpClient,
    ILogger<MisIntradayClient> logger,
    IConfiguration? configuration = null)
{
    private const int BatchSize = 150;

    /// <summary>
    /// 復原模式一批幾檔。2026-12-21 開盤後 MIS 回 100 檔要 40 秒上下，幾乎每一批 100 檔都在
    /// <see cref="AttemptTimeout"/>（當時 35 秒）被自己取消、再拆成兩批 50 檔重送：每 100 檔白白多花 35 秒，
    /// 09:13 那一輪全市場 1,292 秒裡約 500 秒是這樣丟掉的，網站停在 09:13 半小時以上。
    /// 50 檔一批同一時段約 20 秒回應，所以一開始就送 50 檔，不再先試 100 檔。
    /// </summary>
    private const int RecoveryBatchSize = 50;

    /// <summary>復原模式事後補抓的上限：同一輪缺席不超過這麼多檔才補（維持 12/16 定案的 100 檔）。</summary>
    private const int RecoveryRepairLimit = 100;
    private const int RecoverySplitThreshold = 50;
    private const int RecoveryRepairBatchSize = 25;
    private const int BatchDelayMilliseconds = 300;

    internal bool RecoveryMode { get; } = bool.TryParse(configuration?["IntradayMis:Recovery"], out var enabled) && enabled;

    /// <summary>
    /// 單次請求 <c>ex_ch</c> 參數的長度上限。MIS 對查詢字串有硬上限：
    /// 實測 1998 字元可以、2003 字元起一律回 rtmessage「參數不足」（msgArray 整個消失）。
    ///
    /// 一批能放幾檔取決於代號長度：四碼個股 150 檔約 1800 字元沒事，
    /// 但 ETF 多是五、六碼，150 檔約 2100 字元，整批被拒。
    /// 2026-09-15 ETF 盤中上線以來，355 檔 ETF 裡只有最後一批的 58 檔上櫃債券 ETF 讀得到，
    /// 0050、0056、00878 這些上市 ETF 的盤中報價從來沒有收進來過，而警告只有一行，沒人發現。
    /// 所以改成依字串長度切批（上限抓 1800 留約 10% 餘裕），檔數上限 <see cref="BatchSize"/> 仍然保留。
    /// </summary>
    internal const int MaxChannelLength = 1800;

    private const string IndexChannels = "tse_t00.tw|otc_o00.tw";
    private const string RejectedMessage = "參數不足";

    /// <summary>
    /// 個股整批失敗超過這個比例時通知維運。成功回來的報價仍交給收集器檢查。
    /// </summary>
    internal const double BatchLossWarningShare = 0.25;

    /// <summary>
    /// 一批重試之間的間隔單位，第 n 次失敗後等 n 倍。10/05 實測空白回應（只有空白行、
    /// 沒有 JSON）是 MIS 一陣子內部失敗，舊版只隔 0.5 與 1 秒，三次幾乎同時失敗；
    /// 改成 2 秒與 4 秒。測試可以設成零。
    /// </summary>
    internal TimeSpan RetryDelayUnit { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 查不到 MIS 網址（DNS 失敗）或連線建立不起來（SSL 等）時隔多久再試。這種失敗很快就回來，跟 MIS 忙不忙無關，不占一般的重試次數；
    /// 2026-12-23 整批失敗的 37 批裡有 19 批是這樣，舊版只隔 2 秒試一次就放棄，冷門股更是一秒內連丟四批。
    /// 2026-12-24 12:03 連線有一分多鐘都建立不起來，六批各隔 2 秒試兩次就全部放棄，整輪沒有發布，所以比照辦理。
    /// 測試可以設成零。
    /// </summary>
    internal IReadOnlyList<TimeSpan> ConnectRetryDelays { get; init; }
        = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(8)];

    /// <summary>
    /// 單次請求的上限。共用的 HttpClient 設 60 秒是為了盤後那些大報表，
    /// 對這裡太長了：單批一次卡住就會讓整輪無法完成。實測一批 150 檔約 0.3～2 秒，
    /// 15 秒已經是八倍餘裕，超過就當它不會回來了，重試比等它划算。
    /// </summary>
    // 2026-12-16 實測 25／50 檔在 21～28 秒才完整回應，復原模式先訂 35 秒。
    // 2026-12-23 10:30 實測 10 檔 30 秒、50 檔 38～48 秒：慢的是排隊而不是檔數，縮小批次沒有用，
    // 35 秒等於快回來時就丟掉重問，冷門股整輪一檔都沒更新。改成 60 秒（使用者當天核准）。
    internal TimeSpan AttemptTimeout => RecoveryMode ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(15);

    /// <summary>
    /// 冷門股單批的上限要比冷門階段的最低時間（<see cref="CollectionSchedule.MinimumColdPhase"/>）短：
    /// 階段到點取消的那批會留在最前面下一輪再問，若單批可以占滿整段，一批一直不回就會每輪都卡在同一批。
    /// </summary>
    internal TimeSpan ColdAttemptTimeout
        => TimeSpan.FromTicks(Math.Min(AttemptTimeout.Ticks, (CollectionSchedule.MinimumColdPhase - TimeSpan.FromSeconds(10)).Ticks));

    /// <summary>
    /// 一批最多打幾次。
    ///
    /// 全市場要拆成十四批，任何一批掛掉，整輪一千九百多檔就全部作廢——
    /// 實測 MIS 偶爾會回傳被截斷的 JSON 或整個卡住不回，而且是隨機的：
    /// 同一分鐘手動重打就正常。為了一批的抖動丟掉整輪太貴，就地重試便宜得多。
    /// </summary>
    private const int MaxAttempts = 3;

    /// <summary>台股一張等於 1000 股，API 給的累計量單位是張。</summary>
    private const decimal SharesPerLot = 1000m;

    /// <summary>
    /// 收集器的兩分鐘是「下一輪排程節奏」，不是整輪 API 的取消期限。
    /// 因此一輪若在 13:34 開始、MIS 到 13:40 才完成，仍須讓它完成並保存；
    /// 每批仍由 <see cref="AttemptTimeout"/> 與 <see cref="MaxAttempts"/> 控制傳輸層重試，
    /// 不會因單一請求永久卡住。慢輪完成後，呼叫端依牆上時鐘決定下一輪，不會把族群處理混進來阻塞。
    /// </summary>
    public async Task<IntradaySnapshot> GetQuotesAsync(
        IReadOnlyList<(Market Market, string Ticker)> universe,
        CancellationToken cancellationToken = default)
        => await GetQuotesCoreAsync(
            universe,
            StockKind.CommonStock,
            includeMarketIndices: true,
            cancellationToken);

    public async Task<IntradaySnapshot> GetEtfQuotesAsync(
        IReadOnlyList<(Market Market, string Ticker)> universe,
        CancellationToken cancellationToken = default)
        => await GetQuotesCoreAsync(
            universe,
            StockKind.Etf,
            includeMarketIndices: false,
            cancellationToken);

    /// <summary>
    /// 六碼 TDR（910322 這類）不在公司基本資料名單裡，要用日行情已知的 TDR 清單另外問。
    /// 四碼 TDR 在主清單的同一輪裡就會被解析成 <see cref="StockKind.Tdr"/>，不必重複查。
    /// </summary>
    public async Task<IntradaySnapshot> GetTdrQuotesAsync(
        IReadOnlyList<(Market Market, string Ticker)> universe,
        CancellationToken cancellationToken = default)
        => await GetQuotesCoreAsync(
            universe,
            StockKind.Tdr,
            includeMarketIndices: false,
            cancellationToken);

    /// <summary>
    /// 分層輪發布前問熱門股：個股、ETF、TDR 依 <paramref name="hot"/> 的順序（最久沒更新的在前）混在一起問，
    /// 時間到就先回傳已經收到的（2026-12-24 使用者定案），才不會每次都是排在最後的 ETF 被犧牲。
    ///
    /// <para>
    /// 問滿 <paramref name="lastStart"/> 就不再開始新的一批；滿 <paramref name="limit"/> 連正在等的那批也取消。
    /// 沒問到的列在 <see cref="IntradayHotRound.Unasked"/>：不是失敗，沿用上一次的報價，發布後最先補問。
    /// 失敗的批次排到最後面再試一次（一次逾時就要 60 秒，先讓其他批次問），還是失敗才列為缺席；來不及重試的算沒問完。
    /// </para>
    /// </summary>
    public async Task<IntradayHotRound> CollectHotAsync(
        IReadOnlyList<IntradayColdTicker> hot,
        TimeSpan lastStart,
        TimeSpan limit,
        CancellationToken cancellationToken = default)
    {
        var queue = new LinkedList<(StockKind Kind, (Market Market, string Ticker)[] Tickers, int Failures)>(
            BuildQueue(hot).Select(batch => (batch.Kind, batch.Tickers, 0)));
        var quotes = new List<(StockKind Kind, IntradayQuote Quote)>(hot.Count);
        var dates = new Dictionary<StockKind, DateOnly>();
        var marketIndices = new Dictionary<Market, MarketIndexQuote>();
        var missing = new List<IntradayColdTicker>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var connectFailures = 0;
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(limit);

        while (queue.First is { } node && watch.Elapsed < lastStart && !phase.IsCancellationRequested)
        {
            queue.RemoveFirst();
            var (kind, tickers, failures) = node.Value;

            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(phase.Token);
                attempt.CancelAfter(AttemptTimeout);
                var (batchQuotes, batchDate, batchIndices) = await ReadBatchOnceAsync(
                    tickers, kind == StockKind.CommonStock && marketIndices.Count == 0, kind, attempt.Token);
                connectFailures = 0;
                quotes.AddRange(batchQuotes.Select(quote => (kind, quote)));

                foreach (var index in batchIndices)
                {
                    marketIndices[index.Market] = index;
                }

                if (batchDate is { } date && (!dates.TryGetValue(kind, out var known) || date > known))
                {
                    dates[kind] = date;
                }

                await Task.WhenAny(Task.Delay(BatchDelayMilliseconds, phase.Token));
            }
            catch (BatchRejectedException) when (tickers.Length > 1)
            {
                var half = tickers.Length / 2;
                queue.AddFirst((kind, tickers[half..], failures));
                queue.AddFirst((kind, tickers[..half], failures));
            }
            catch (OperationCanceledException) when (phase.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                queue.AddFirst(node.Value);
            }
            catch (HttpRequestException exception) when (IsConnectFailure(exception))
            {
                // 換一批問也一樣連不上：留在最前面等一下再試，時間到就算沒問到，不記成失敗。
                queue.AddFirst(node.Value);
                var wait = ConnectRetryDelays[Math.Min(connectFailures++, ConnectRetryDelays.Count - 1)];
                logger.LogWarning(
                    "{Problem}（{Message}），這批 {Count} 檔 {Seconds:0} 秒後再試。",
                    ConnectProblem(exception), exception.Message, tickers.Length, wait.TotalSeconds);
                await Task.WhenAny(Task.Delay(wait, phase.Token));
            }
            catch (Exception exception) when (IsTransient(exception, cancellationToken))
            {
                if (failures > 0)
                {
                    logger.LogWarning(
                        "盤中{Kind}這批 {Count} 檔重試用盡仍失敗，記為缺席：{Message}",
                        KindLabel(kind), tickers.Length, exception.Message);
                    missing.AddRange(tickers.Select(item => new IntradayColdTicker(item.Market, item.Ticker, kind)));
                    continue;
                }

                logger.LogWarning(
                    "盤中 API 這批 {Count} 檔第 {Attempt} 次失敗（{Message}），重試。",
                    tickers.Length, failures + 1, exception.Message);
                queue.AddLast((kind, tickers, failures + 1));

                if (queue.Count == 1)
                {
                    await Task.WhenAny(Task.Delay(RetryDelayUnit, phase.Token));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (dates.Count == 0)
        {
            throw new InvalidOperationException("盤中 API 沒有回傳任何可用的報價，無法判斷交易日。");
        }

        // 失敗過一次、時間到還沒輪到重試的也算沒問完：連續兩輪都算失敗的話，補洞會認定是持續故障，
        // 只因為一批就讓整輪不發布。真的一直讀不到時，報價超過 20 分鐘就不算有報價，警報與發布門檻照樣會擋。
        var unasked = queue
            .SelectMany(batch => batch.Tickers.Select(item => new IntradayColdTicker(item.Market, item.Ticker, batch.Kind)))
            .ToArray();

        IntradaySnapshot Of(StockKind kind)
        {
            var requested = hot.Count(item => item.Kind == kind) - unasked.Count(item => item.Kind == kind);
            var snapshot = new IntradaySnapshot
            {
                TradeDate = dates.TryGetValue(kind, out var date) ? date : dates.Values.Max(),
                Quotes = [.. quotes.Where(item => item.Kind == kind).Select(item => item.Quote)],
                MarketIndices = kind == StockKind.CommonStock ? [.. marketIndices.Values.OrderBy(index => index.Market)] : [],
                MissingTickers = [.. missing.Where(item => item.Kind == kind).Select(item => (item.Market, item.Ticker))]
            };

            if (requested > 0)
            {
                LogSummary(kind, snapshot, requested);
            }

            return snapshot;
        }

        return new IntradayHotRound(
            Of(StockKind.CommonStock),
            Of(StockKind.Etf),
            Of(StockKind.Tdr),
            unasked.Select(item => item.Ticker).ToHashSet(StringComparer.Ordinal));
    }

    // 依種類切批，再照每批第一檔在原清單裡的位置排回去。
    private IEnumerable<(StockKind Kind, (Market Market, string Ticker)[] Tickers)> BuildQueue(
        IReadOnlyList<IntradayColdTicker> list)
    {
        var order = list.Select((item, index) => (item.Ticker, index))
            .GroupBy(item => item.Ticker, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.Ordinal);

        return list
            .GroupBy(item => item.Kind)
            .SelectMany(group => BuildBatches(
                    [.. group.Select(item => (item.Market, item.Ticker))],
                    includeMarketIndices: false,
                    RecoveryMode ? RecoveryBatchSize : BatchSize)
                .Select(batch => (Kind: group.Key, Tickers: batch)))
            .OrderBy(batch => order[batch.Tickers[0].Ticker]);
    }

    /// <summary>
    /// 發布之後接著問冷門股：依 <paramref name="cold"/> 的順序（最久沒更新的在前）一批一批問，
    /// 每問完一批就交給 <paramref name="onBatch"/>。
    ///
    /// <para>
    /// <paramref name="budget"/> 用完就停，正在等的那一批也直接取消——冷門股不能拖到下一輪熱門股
    /// （2026-12-22 使用者定案）。剩下的時間不夠再問一批（以這一段問到的平均耗時判斷）也提早停。
    /// 每批只試一次；失敗的交給呼叫端記下，之後的輪次再問。被取消與沒輪到的都算「留到下一輪」。
    /// </para>
    /// </summary>
    /// <returns>留到下一輪的檔數。</returns>
    public async Task<int> CollectColdAsync(
        IReadOnlyList<IntradayColdTicker> cold,
        TimeSpan budget,
        Action<IntradayColdBatch> onBatch,
        CancellationToken cancellationToken = default)
    {
        if (cold.Count == 0 || budget <= TimeSpan.Zero)
        {
            return cold.Count;
        }

        var queue = new LinkedList<(StockKind Kind, (Market Market, string Ticker)[] Tickers)>(BuildQueue(cold));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var answered = 0;
        var answeredTime = TimeSpan.Zero;
        var connectFailures = 0;
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(budget);

        while (queue.First is { } node)
        {
            if (phase.IsCancellationRequested
                || (answered > 0 && budget - watch.Elapsed < answeredTime / answered))
            {
                break;
            }

            queue.RemoveFirst();
            var (kind, tickers) = node.Value;
            var startedAt = watch.Elapsed;
            var delivered = false;

            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(phase.Token);
                attempt.CancelAfter(ColdAttemptTimeout);
                var (quotes, tradeDate, _) = await ReadBatchOnceAsync(tickers, false, kind, attempt.Token);
                answered++;
                connectFailures = 0;
                answeredTime += watch.Elapsed - startedAt;
                onBatch(new IntradayColdBatch(kind, tickers, quotes, tradeDate));
                delivered = true;
                await Task.Delay(BatchDelayMilliseconds, phase.Token);
            }
            catch (BatchRejectedException) when (tickers.Length > 1)
            {
                var half = tickers.Length / 2;
                queue.AddFirst((kind, tickers[half..]));
                queue.AddFirst((kind, tickers[..half]));
            }
            catch (OperationCanceledException) when (phase.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 只有還在等回應的那一批要留到下一輪；停頓時被取消，那一批已經交出去了。
                if (!delivered)
                {
                    queue.AddFirst(node.Value);
                }

                break;
            }
            catch (HttpRequestException exception) when (IsConnectFailure(exception))
            {
                // 換一批問也一樣連不上：留在最前面等一下再試，到點就留給下一輪，不記成失敗。
                queue.AddFirst(node.Value);
                var wait = ConnectRetryDelays[Math.Min(connectFailures++, ConnectRetryDelays.Count - 1)];
                logger.LogWarning("冷門股{Problem}，{Seconds:0} 秒後再試。", ConnectProblem(exception), wait.TotalSeconds);
                await Task.WhenAny(Task.Delay(wait, phase.Token));
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception exception) when (IsTransient(exception, cancellationToken))
            {
                logger.LogWarning("冷門股這批 {Count} 檔失敗（{Message}），之後的輪次再問。", tickers.Length, exception.Message);
                onBatch(new IntradayColdBatch(kind, tickers, [], null));
            }
        }

        return queue.Sum(batch => batch.Tickers.Length);
    }

    private async Task<IntradaySnapshot> GetQuotesCoreAsync(
        IReadOnlyList<(Market Market, string Ticker)> universe,
        StockKind expectedKind,
        bool includeMarketIndices,
        CancellationToken cancellationToken)
    {
        var quotes = new List<IntradayQuote>(universe.Count);
        var tradeDate = default(DateOnly?);
        var marketIndices = new Dictionary<Market, MarketIndexQuote>();
        var missing = new List<(Market Market, string Ticker)>();

        await CollectBatchesAsync(universe, includeMarketIndices, RecoveryMode ? RecoveryBatchSize : BatchSize);

        // 開盤後首次復原沒有新鮮的上一輪可補洞。等全市場收完後，只補抓少量失敗的代號。
        if (RecoveryMode && expectedKind == StockKind.CommonStock && tradeDate is { } roundDate
            && missing.Count is > 0 and <= RecoveryRepairLimit && missing.Count <= universe.Count * BatchLossWarningShare)
        {
            var repairUniverse = missing.ToArray();
            missing.Clear();
            logger.LogInformation("MIS 復原：本輪缺席 {Count} 檔，改以 {BatchSize} 檔補抓。",
                repairUniverse.Length, RecoveryRepairBatchSize);
            await CollectBatchesAsync(repairUniverse, includeMarketIndices && marketIndices.Count < 2,
                RecoveryRepairBatchSize, roundDate);
        }

        if (tradeDate is null)
        {
            throw new InvalidOperationException("盤中 API 沒有回傳任何可用的報價，無法判斷交易日。");
        }

        var snapshot = new IntradaySnapshot
        {
            TradeDate = tradeDate.Value,
            Quotes = quotes,
            MarketIndices = [.. marketIndices.Values.OrderBy(index => index.Market)],
            MissingTickers = missing
        };
        LogSummary(expectedKind, snapshot, universe.Count);
        return snapshot;

        async Task CollectBatchesAsync(
            IReadOnlyList<(Market Market, string Ticker)> tickers,
            bool fetchIndices,
            int maxBatchSize,
            DateOnly? requiredDate = null)
        {
            foreach (var batch in BuildBatches(tickers, fetchIndices, maxBatchSize))
            {
                await CollectBatchAsync(batch, fetchIndices, requiredDate);
                fetchIndices = false;
                await Task.Delay(BatchDelayMilliseconds, cancellationToken);
            }
        }

        async Task CollectBatchAsync((Market Market, string Ticker)[] batch, bool fetchIndices, DateOnly? requiredDate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var (batchQuotes, batchDate, batchIndices) = await ReadBatchWithRetryAsync(
                    batch, fetchIndices, expectedKind, cancellationToken);
                if (requiredDate is not null && batchDate != requiredDate)
                {
                    logger.LogWarning("MIS 復原補抓 {Count} 檔未回傳本輪 {Expected:yyyy-MM-dd} 的報價。",
                        batch.Length, requiredDate);
                    missing.AddRange(batch);
                    return;
                }

                quotes.AddRange(batchQuotes);
                foreach (var index in batchIndices)
                {
                    marketIndices[index.Market] = index;
                }

                // 少數停牌個股不回報價，交易日取實際回應中的最新日期。
                if (batchDate is { } date && (tradeDate is null || date > tradeDate))
                {
                    tradeDate = date;
                }
            }
            catch (Exception exception) when (batch.Length > 1 && (exception is BatchRejectedException
                || (RecoveryMode && batch.Length > RecoverySplitThreshold && IsTransient(exception, cancellationToken))))
            {
                logger.LogWarning(
                    "盤中 API 這批 {Count} 檔失敗（{Message}），拆成兩半重送。",
                    batch.Length, exception.Message);
                var half = batch.Length / 2;
                // 分別收下兩半的成功結果，某一半失敗只列出該半的代號。
                await CollectBatchAsync(batch[..half], fetchIndices, requiredDate);
                await CollectBatchAsync(batch[half..], false, requiredDate);
            }
            catch (Exception exception) when (IsTransient(exception, cancellationToken))
            {
                logger.LogWarning(
                    "盤中{Kind}這批 {Count} 檔重試用盡仍失敗，記為缺席：{Message}",
                    KindLabel(expectedKind), batch.Length, exception.Message);
                missing.AddRange(batch);
            }
        }
    }

    // 現價的來源分布是這支收集器最重要的健康指標：
    // 只要「有量卻沒價」不是 0，全市場成交金額就會少算而且每輪跳動。
    private void LogSummary(StockKind kind, IntradaySnapshot snapshot, int requested)
    {
        var pricelessWithVolume = snapshot.Quotes.Count(quote => quote.Price is null && quote.TradingVolume > 0);

        logger.LogInformation(
            "盤中{Kind}報價 {Date:yyyy-MM-dd}：查詢 {Requested} 檔、取得 {Received} 檔，"
            + "現價來源 成交價 {LastTrade}／買賣中價 {BidAskMid}／高低中價 {HighLowMid}／開盤 {Open}／昨收 {PreviousClose}，"
            + "有量卻沒價 {PricelessWithVolume} 檔，整批失敗缺席 {Missing} 檔。",
            KindLabel(kind),
            snapshot.TradeDate,
            requested,
            snapshot.Quotes.Count,
            snapshot.Quotes.Count(quote => quote.PriceSource is IntradayPriceSource.LastTrade or IntradayPriceSource.PreviousTrade),
            snapshot.Quotes.Count(quote => quote.PriceSource is IntradayPriceSource.BidAskMid),
            snapshot.Quotes.Count(quote => quote.PriceSource is IntradayPriceSource.HighLowMid),
            snapshot.Quotes.Count(quote => quote.PriceSource is IntradayPriceSource.Open),
            snapshot.Quotes.Count(quote => quote.PriceSource is IntradayPriceSource.PreviousClose),
            pricelessWithVolume,
            snapshot.MissingTickers.Count);

        if (pricelessWithVolume > 0)
        {
            logger.LogWarning(
                "有 {Count} 檔拿得到成交量卻拿不到任何價格，這些檔的成交金額會被算成 0。",
                pricelessWithVolume);
        }
    }

    /// <summary>日誌用的種類標籤：ETF／TDR 加後置空格，個股不加（維持原本的訊息格式）。</summary>
    private static string KindLabel(StockKind kind) => kind switch
    {
        StockKind.Etf => "ETF ",
        StockKind.Tdr => "TDR ",
        _ => string.Empty
    };

    /// <summary>
    /// 只問一檔（台積電），確認 MIS 現在給的交易日期。
    ///
    /// 用來回答「今天到底有沒有開盤」：休市時 MIS 照樣回應，只是日期停在
    /// 上一個交易日；判斷這件事不需要全市場清單，一檔就夠，成本比
    /// <see cref="GetQuotesAsync"/> 低得多。打不通或重試用盡一律回傳 null，
    /// 交給呼叫端維持「不確定就不下判斷」的保守行為。
    /// </summary>
    public async Task<DateOnly?> ProbeTradeDateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var (_, tradeDate, _) = await ReadBatchWithRetryAsync(
                [(Market.Twse, "2330")],
                includeMarketIndices: false,
                expectedKind: StockKind.CommonStock,
                cancellationToken: cancellationToken);

            return tradeDate;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "探測交易日失敗，視為無法判斷。");
            return null;
        }
    }

    private async Task<(
        IReadOnlyList<IntradayQuote> Quotes,
        DateOnly? TradeDate,
        IReadOnlyList<MarketIndexQuote> MarketIndices)> ReadBatchWithRetryAsync(
        (Market Market, string Ticker)[] batch,
        bool includeMarketIndices,
        StockKind expectedKind,
        CancellationToken cancellationToken)
    {
        var maxAttempts = RecoveryMode && batch.Length > RecoverySplitThreshold ? 1 : MaxAttempts;
        var connectFailures = 0;
        for (var attempt = 1; ; attempt++)
        {
            // 每一次嘗試自己有上限，卡住的那一次不會把整輪的預算吃光。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            timeout.CancelAfter(AttemptTimeout);

            try
            {
                return await ReadBatchOnceAsync(batch, includeMarketIndices, expectedKind, timeout.Token);
            }
            catch (HttpRequestException exception) when (IsConnectFailure(exception) && connectFailures < ConnectRetryDelays.Count)
            {
                var wait = ConnectRetryDelays[connectFailures++];
                attempt--;
                logger.LogWarning(
                    "{Problem}（{Message}），這批 {Count} 檔 {Seconds:0} 秒後再試。",
                    ConnectProblem(exception), exception.Message, batch.Length, wait.TotalSeconds);
                await Task.Delay(wait, cancellationToken);
            }
            catch (Exception exception) when (IsTransient(exception, cancellationToken) && attempt < maxAttempts)
            {
                logger.LogWarning(
                    "盤中 API 這批 {Count} 檔第 {Attempt} 次失敗（{Message}），重試。",
                    batch.Length,
                    attempt,
                    exception.Message);

                await Task.Delay(RetryDelayUnit * attempt, cancellationToken);
            }
        }
    }

    /// <summary>
    /// 值得重試的失敗：逾時與連線問題（<see cref="HttpRequestException"/>、
    /// 被自己的 <see cref="AttemptTimeout"/> 取消）、以及讀到一半被切斷的 JSON。
    ///
    /// 外層真的要求停止（Ctrl-C 或程序收工）時一律不重試，否則就停不下來了。
    /// </summary>
    private static bool IsTransient(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or JsonException or OperationCanceledException;

    // Linux 上 .NET 把「暫時查不到」（EAI_AGAIN）歸成一般連線錯誤，所以也看內層的 socket 錯誤碼。
    private static bool IsNameFailure(HttpRequestException exception)
        => exception.HttpRequestError == HttpRequestError.NameResolutionError
            || exception.InnerException is System.Net.Sockets.SocketException
            {
                SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.TryAgain
            };

    // 連線還沒建立就失敗：查不到網址，或 SSL 等連線建立錯誤。換一批問也一樣，要等一下再試。
    private static bool IsConnectFailure(HttpRequestException exception)
        => IsNameFailure(exception)
            || exception.HttpRequestError is HttpRequestError.SecureConnectionError or HttpRequestError.ConnectionError;

    private static string ConnectProblem(HttpRequestException exception)
        => IsNameFailure(exception) ? "查不到 MIS 的網址" : "連不上 MIS";

    private async Task<(
        IReadOnlyList<IntradayQuote> Quotes,
        DateOnly? TradeDate,
        IReadOnlyList<MarketIndexQuote> MarketIndices)> ReadBatchOnceAsync(
        (Market Market, string Ticker)[] batch,
        bool includeMarketIndices,
        StockKind expectedKind,
        CancellationToken cancellationToken)
    {
        var channels = new StringBuilder();

        if (includeMarketIndices)
        {
            channels.Append(IndexChannels);
        }

        foreach (var (market, ticker) in batch)
        {
            if (channels.Length > 0)
            {
                channels.Append('|');
            }

            channels.Append(ChannelOf(market, ticker));
        }

        var url = "https://mis.twse.com.tw/stock/api/getStockInfo.jsp"
            + $"?ex_ch={channels}&json=1&delay=0";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        // 沒帶 Referer 會被當成非網頁來源擋掉。
        request.Headers.Referrer = new Uri("https://mis.twse.com.tw/stock/index.jsp");

        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("msgArray", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            var message = document.RootElement.TryGetProperty("rtmessage", out var rtmessage)
                ? rtmessage.GetString()
                : "沒有 msgArray";

            // 「參數不足」是查詢字串過長被拒，不是這批沒有資料：交給呼叫端拆批重送，不能略過。
            // 單一代號還被拒就沒得拆了，才當成這檔查不到。
            if (batch.Length > 1 && string.Equals(message, RejectedMessage, StringComparison.Ordinal))
            {
                throw new BatchRejectedException(message);
            }

            logger.LogWarning("盤中 API 回應異常（{Message}），這批 {Count} 檔略過。", message, batch.Length);
            return ([], null, []);
        }

        var quotes = new List<IntradayQuote>(batch.Length);
        var marketIndices = new List<MarketIndexQuote>(2);
        var tradeDate = default(DateOnly?);

        foreach (var item in items.EnumerateArray())
        {
            if (ParseMarketIndex(item) is { } index)
            {
                marketIndices.Add(index);
            }
            else if (ParseQuote(item, expectedKind) is { } quote)
            {
                quotes.Add(quote);
            }

            if (ParseTradeDate(item) is { } date && (tradeDate is null || date > tradeDate))
            {
                tradeDate = date;
            }
        }

        return (quotes, tradeDate, marketIndices);
    }

    private static string ChannelOf(Market market, string ticker)
        => (market == Market.Twse ? "tse_" : "otc_") + ticker + ".tw";

    /// <summary>
    /// 依 <c>ex_ch</c> 字串長度把清單切成請求批次，每批長度不超過 <see cref="MaxChannelLength"/>、
    /// 檔數不超過 <paramref name="maxBatchSize"/>。第一批要先放進指數頻道的長度。
    /// 保持原本的順序，每一檔剛好出現在一個批次裡。
    /// </summary>
    internal static List<(Market Market, string Ticker)[]> BuildBatches(
        IReadOnlyList<(Market Market, string Ticker)> universe,
        bool includeMarketIndices,
        int maxBatchSize = BatchSize)
    {
        var batches = new List<(Market Market, string Ticker)[]>();
        var current = new List<(Market Market, string Ticker)>();
        var length = includeMarketIndices ? IndexChannels.Length : 0;

        foreach (var (market, ticker) in universe)
        {
            var channelLength = ChannelOf(market, ticker).Length;
            var added = channelLength + (length > 0 ? 1 : 0);

            if (current.Count > 0 && (current.Count >= maxBatchSize || length + added > MaxChannelLength))
            {
                batches.Add([.. current]);
                current.Clear();
                length = 0;
                added = channelLength;
            }

            current.Add((market, ticker));
            length += added;
        }

        if (current.Count > 0)
        {
            batches.Add([.. current]);
        }

        return batches;
    }

    /// <summary>MIS 回 rtmessage「參數不足」：查詢字串超過上限，這一批要拆小再送。</summary>
    private sealed class BatchRejectedException(string? message) : Exception(message);

    /// <summary>
    /// MIS 的 t00／o00 是兩個大盤指數頻道，不是個股，不能交給個股解析器。
    /// z 是目前指數，y 是前一日收盤；非交易時段退回昨收時漲跌幅自然為 0%。
    /// </summary>
    private static MarketIndexQuote? ParseMarketIndex(JsonElement item)
    {
        var ticker = ReadString(item, "c")?.Trim().ToLowerInvariant();
        var exchange = ReadString(item, "ex")?.Trim().ToLowerInvariant();

        var market = (exchange, ticker) switch
        {
            ("tse", "t00") => Market.Twse,
            ("otc", "o00") => Market.Tpex,
            _ => (Market?)null
        };

        if (market is not { } validMarket)
        {
            return null;
        }

        var value = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "z"))
            ?? QuoteFieldParser.ParseNullableDecimal(ReadString(item, "pz"))
            ?? QuoteFieldParser.ParseNullableDecimal(ReadString(item, "y"));
        var previousClose = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "y"));

        if (value is not { } indexValue)
        {
            return null;
        }

        return new MarketIndexQuote
        {
            Market = validMarket,
            Value = indexValue,
            OpenPrice = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "o")),
            HighPrice = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "h")),
            LowPrice = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "l")),
            ChangePercent = indexValue is { } current
                && previousClose is { } baseline
                && baseline > 0
                ? decimal.Round((current - baseline) / baseline * 100m, 2)
                : null
        };
    }

    /// <summary>
    /// 欄位：c 代號、n 簡稱、z 當盤成交價、pz 前一盤成交價、a／b 最佳五檔賣／買價、
    /// o 開盤、h 最高、l 最低、y 昨收、v 累計成交量（張）、ex 市場別。
    /// </summary>
    private static IntradayQuote? ParseQuote(JsonElement item, StockKind expectedKind)
    {
        var ticker = ReadString(item, "c");

        var isExpectedTicker = expectedKind switch
        {
            StockKind.CommonStock => QuoteFieldParser.IsCommonStockTicker(ticker),
            StockKind.Tdr => TaiwanSecurityRules.IsTdrTickerShape(ticker),
            _ => QuoteFieldParser.IsTaiwanEtfTicker(ticker)
        };

        if (!isExpectedTicker)
        {
            return null;
        }

        var name = ReadString(item, "n")?.Trim() ?? ticker!;

        // 四碼 TDR（9103 這類）跟普通股走同一份清單與同一個形狀檢查，只能靠名稱（-DR）分出來。
        var kind = expectedKind == StockKind.CommonStock && TaiwanSecurityRules.IsTdrName(name)
            ? StockKind.Tdr
            : expectedKind;

        // 六碼 TDR 的查詢結果必須真的是 TDR；名稱不是 -DR 的代號不收，避免誤收同代號的其他商品。
        if (expectedKind == StockKind.Tdr && !TaiwanSecurityRules.IsTdrName(name))
        {
            return null;
        }

        var (price, priceSource) = ResolvePrice(item);

        var open = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "o"));
        var high = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "h"));
        var low = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "l"));
        var previousClose = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "y"));
        var volume = QuoteFieldParser.ParseDecimal(ReadString(item, "v")) * SharesPerLot;

        return new IntradayQuote
        {
            Market = ReadString(item, "ex") == "otc" ? Market.Tpex : Market.Twse,
            Ticker = ticker!,
            Name = name,
            Kind = kind,
            Price = price,
            PriceSource = priceSource,
            OpenPrice = open,
            HighPrice = high,
            LowPrice = low,
            TradingVolume = volume,
            EstimatedTradingValue = price is { } value ? decimal.Round(value * volume, 0) : 0m,
            ReferencePrice = previousClose is > 0m ? previousClose : null,
            RawPreviousClose = previousClose is > 0m ? previousClose : null,
            ChangePercent = price is { } current && previousClose is { } baseline && baseline > 0
                ? decimal.Round((current - baseline) / baseline * 100m, 2)
                : null
        };
    }

    /// <summary>
    /// 取現價。
    ///
    /// 這裡不能只看 z。MIS 的 z 與 pz 是「這次快照的那一瞬間有沒有成交」，
    /// 不是「最後成交價」——連台積電在盤中被連續查詢時 z 也整段是 "-"，
    /// 但同一筆回應裡的 v（累計成交量）持續在跳。
    /// 早期只看 z／pz 的寫法會讓九成個股的現價變成 null，
    /// 成交金額跟著被算成 0，全市場合計因此每輪劇烈跳動而且會倒退。
    ///
    /// 所以缺 z／pz 時依序退到還在更新的欄位：
    /// 最佳買賣中價（盤中一直有）→ 當日最高最低中價 → 開盤 → 昨收。
    /// 退到昨收通常代表這檔今天真的沒成交，這時 v 也是 0，乘起來一樣是 0。
    /// </summary>
    private static (decimal? Price, IntradayPriceSource Source) ResolvePrice(JsonElement item)
    {
        if (QuoteFieldParser.ParseNullableDecimal(ReadString(item, "z")) is { } last)
        {
            return (last, IntradayPriceSource.LastTrade);
        }

        if (QuoteFieldParser.ParseNullableDecimal(ReadString(item, "pz")) is { } previous)
        {
            return (previous, IntradayPriceSource.PreviousTrade);
        }

        var bid = ReadBestLevel(item, "b");
        var ask = ReadBestLevel(item, "a");

        if (bid is { } bidPrice && ask is { } askPrice)
        {
            return (decimal.Round((bidPrice + askPrice) / 2m, 4), IntradayPriceSource.BidAskMid);
        }

        // 漲停時沒有賣方、跌停時沒有買方，剩下的那一邊就是現價。
        if ((bid ?? ask) is { } oneSided)
        {
            return (oneSided, IntradayPriceSource.BidAskMid);
        }

        var high = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "h"));
        var low = QuoteFieldParser.ParseNullableDecimal(ReadString(item, "l"));

        if (high is { } highPrice && low is { } lowPrice)
        {
            return (decimal.Round((highPrice + lowPrice) / 2m, 4), IntradayPriceSource.HighLowMid);
        }

        if (QuoteFieldParser.ParseNullableDecimal(ReadString(item, "o")) is { } open)
        {
            return (open, IntradayPriceSource.Open);
        }

        if (QuoteFieldParser.ParseNullableDecimal(ReadString(item, "y")) is { } previousClose)
        {
            return (previousClose, IntradayPriceSource.PreviousClose);
        }

        return (null, IntradayPriceSource.None);
    }

    /// <summary>
    /// 五檔是用底線串起來的一整串（"2380.0000_2385.0000_..."），第一個就是最佳一檔。
    /// </summary>
    private static decimal? ReadBestLevel(JsonElement item, string propertyName)
    {
        var raw = ReadString(item, propertyName);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var separator = raw.IndexOf('_');

        var price = QuoteFieldParser.ParseNullableDecimal(separator < 0 ? raw : raw[..separator]);

        // MIS 會用 0.0000 代表該側沒有有效掛單；不能把它當成零元現價。
        return price is > 0m ? price : null;
    }

    private static DateOnly? ParseTradeDate(JsonElement item)
    {
        var raw = ReadString(item, "d");

        return DateOnly.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    private static string? ReadString(JsonElement item, string propertyName)
        => item.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>
/// 發布之後問到的一批冷門股。<paramref name="TradeDate"/> 是這批回應的交易日；null 代表讀取失敗或沒有可用內容。
/// </summary>
public sealed record IntradayColdBatch(
    StockKind Kind,
    IReadOnlyList<(Market Market, string Ticker)> Asked,
    IReadOnlyList<IntradayQuote> Quotes,
    DateOnly? TradeDate);

/// <summary>
/// 一輪盤中收集的結果。
/// </summary>
public sealed record IntradaySnapshot
{
    public required DateOnly TradeDate { get; init; }

    public Invest.Web.Features.TradingValueRanking.Services.IntradayRankingDocument? Ranking { get; init; }

    public required IReadOnlyList<IntradayQuote> Quotes { get; init; }

    public IReadOnlyList<MarketIndexQuote> MarketIndices { get; init; } = [];

    /// <summary>
    /// 這一輪「整批重試用盡仍讀不到」的代號。跟 MIS 本來就沒有回傳的停牌個股不同：
    /// 那些只是這一輪沒有報價，而這裡是查詢失敗，由呼叫端決定沿用上一輪剛收到的報價補洞
    /// （<see cref="IntradayCarryForward"/>）還是放棄本輪。
    /// </summary>
    public IReadOnlyList<(Market Market, string Ticker)> MissingTickers { get; init; } = [];

    /// <summary>
    /// 與這一輪個股與指數同時算出的市場熱絡程度；舊版收集器未提供時可為 null。
    /// </summary>
    public MarketHeatMetrics? MarketHeat { get; init; }

    /// <summary>
    /// 上市櫃、ETF、TDR 的報價是在什麼時間收到的。興櫃交易到 15:00，13:35 之後的尾段輪次
    /// 只更新興櫃，其餘凍結成最後一輪的樣子——此時快照的收集時間是尾段那一輪，
    /// 這個欄位保留凍結資料真正的時間，畫面才不會把 13:30 的上市價標成 14:20。
    /// 一般輪次為 null（等於收集時間）。
    /// </summary>
    public DateTimeOffset? ListedCapturedAt { get; init; }

    /// <summary>
    /// 這一輪確定停止交易的標的與停牌前最後收盤。<b>null 代表這一輪沒有判斷</b>（還原權息沒準備好、
    /// 缺席代號多到不像停牌、公開名單退回資料庫備援……），空清單才代表「判斷過了，沒有停牌」。
    /// 前端只在這個欄位不是 null 時才信任它，不能把「沒有判斷」當成「沒有停牌」。
    /// </summary>
    public IReadOnlyList<IntradaySuspendedQuote>? Suspended { get; init; }
}

/// <summary>
/// 分層輪發布前問熱門股的結果，三種標的各一份（<see cref="MisIntradayClient.CollectHotAsync"/>）。
/// <paramref name="Unasked"/> 是時間到還沒問完的代號：不算讀取失敗，沿用上一次的報價並標示時間，發布後最先補問。
/// </summary>
public sealed record IntradayHotRound(
    IntradaySnapshot Stocks,
    IntradaySnapshot Etfs,
    IntradaySnapshot Tdrs,
    IReadOnlySet<string> Unasked);
