using Invest.Web.Infrastructure.Database;
using Invest.Web.Domain.Stocks;
using Invest.Web.Features.TradingValueRanking.Models;
using Invest.Web.Infrastructure.MarketData;
using Npgsql;
using NpgsqlTypes;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 把盤中快照寫進 Supabase 上的 PostgreSQL。資料表定義在 db/001_intraday.sql。
///
/// 盤中明細只保留最新交易日：下一個較新交易日的族群衍生資料成功保存後，
/// 才刪除舊日期。raw 休市、來源失敗、族群分類失敗或壞資料都不會先把舊資料清空。
///
/// 唯一留下來的是 intraday_curve：每輪一列的全市場成交額合計，
/// 用來累積台股的日內量能曲線。定義在 db/004_intraday_curve.sql。
/// </summary>
public sealed class IntradayQuoteStore(ILogger<IntradayQuoteStore> logger)
{
    private bool indexKlineSchemaWarningLogged;

    // 這個程序最後存進資料庫的一輪，已換算成「從資料庫讀回來會長的樣子」。
    // 族群熱度每兩分鐘要用一次全市場約 2,700 列，直接用這份就不必再讀回來（2026-11 Egress 最大宗）。
    private StoredIntradaySnapshot? lastSavedRun;

    private readonly KnownSecurityIds knownSecurities = new();

    /// <summary>
    /// 全市場累計成交金額只能往上走，這是這份資料最硬的一條性質：
    /// 09:06 的數字不可能比 09:04 小。
    ///
    /// 但我們寫進去的是「現價 × 累計成交量」的估算值，不是官方的累計金額，
    /// 所以量沒怎麼增加、價格卻普遍下跌的那幾分鐘，合計是有可能小幅回落的。
    /// 單檔漲跌幅上限是 10%，全市場在一輪之內整體跌 10% 實務上不會發生，
    /// 所以用 10% 當界線：以內當成價格波動，超過就是收集出了問題。
    /// 輪距縮短只會讓這條線更寬鬆，不必跟著間隔調。
    ///
    /// 2026-08-18 出事那天的回落是 27% 到 74%，這條線抓得到。
    /// </summary>
    private const decimal MaxAcceptableDrop = 0.10m;

    internal const string DeleteSupersededRunsCommandText =
        "delete from intraday_runs where trade_date < @tradeDate";

    /// <summary>
    /// 這一輪的全市場合計是不是倒退到不合理。今天的第一輪沒有比較基準，一律放行。
    /// </summary>
    public static bool IsRegression(decimal total, decimal? previousTotal)
        => previousTotal is { } baseline
            && baseline > 0
            && total < baseline * (1m - MaxAcceptableDrop);

    public async Task<IntradaySaveResult> SaveAsync(
        IntradaySnapshot snapshot,
        DateTimeOffset capturedAt,
        string source,
        CancellationToken cancellationToken = default)
        => await SaveAsync(snapshot, capturedAt, source, recordCurve: true, cancellationToken);

    /// <param name="recordCurve">
    /// 是否把這一輪的全市場成交額寫進校準用的量能曲線。興櫃尾段（13:35 之後）不寫。
    /// </param>
    public async Task<IntradaySaveResult> SaveAsync(
        IntradaySnapshot snapshot,
        DateTimeOffset capturedAt,
        string source,
        bool recordCurve,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await SupabaseConnection.OpenAsync(cancellationToken);

        // ETF 跟一般股票共用同一輪快照，但全市場成交額曲線是個股口徑，
        // 不能讓 ETF 的成交值改變既有熱度、校準與回退資料。
        var commonQuotes = snapshot.Quotes
            .Where(quote => quote.Kind == StockKind.CommonStock)
            .ToArray();
        var total = commonQuotes.Sum(quote => quote.EstimatedTradingValue);
        var previousTotal = await ReadPreviousTotalAsync(
            connection, snapshot.TradeDate, capturedAt, cancellationToken);

        // 寧可這一輪不寫，也不要讓一輪壞資料進去。
        // 明細下一輪就會補上，但 intraday_curve 是唯一活過 sync 的表，
        // 混進倒退的點會直接污染之後拿來校正成交額預估的量能曲線。
        if (IsRegression(total, previousTotal))
        {
            var baseline = previousTotal!.Value;

            logger.LogError(
                "全市場估算成交金額從 {Previous:N0} 掉到 {Total:N0}（少了 {Drop:P1}），"
                + "累計金額不可能倒退，這一輪判定為壞資料，不寫入。",
                baseline, total, (baseline - total) / baseline);

            return new IntradaySaveResult
            {
                Written = false,
                QuoteCount = 0,
                Total = total,
                PreviousTotal = previousTotal
            };
        }

        var hasIndexKlineColumns = await HasIndexKlineColumnsAsync(connection, cancellationToken);
        if (!hasIndexKlineColumns && !indexKlineSchemaWarningLogged)
        {
            indexKlineSchemaWarningLogged = true;
            logger.LogWarning(
                "資料庫尚未套用 db/021_market_index_kline.sql；先寫入盤中基本資料，指數當日 OHLC 暫不保存。");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long runId;
        int written;

        try
        {
            // 每輪重查全市場代號約 0.07 MB；只有新股票或改名才需要碰 securities。
            IReadOnlyList<(Market Market, string Ticker, string Name)> securities =
                [.. snapshot.Quotes.Select(quote => (quote.Market, quote.Ticker, quote.Name))];
            var changed = knownSecurities.FindChanged(securities);
            var freshIds = changed.Count == 0
                ? []
                : await SecurityCatalog.UpsertAsync(connection, changed, cancellationToken);
            var securityIds = knownSecurities.Resolve(securities, freshIds);

            runId = await InsertRunAsync(
                connection,
                snapshot,
                capturedAt,
                source,
                hasIndexKlineColumns,
                cancellationToken);
            written = await InsertQuotesAsync(connection, runId, snapshot.Quotes, securityIds, cancellationToken);

            if (recordCurve)
            {
                await InsertCurveAsync(
                    connection,
                    snapshot.TradeDate,
                    capturedAt,
                    total,
                    commonQuotes.Length,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);

            // 交易確定成功才記住：交易回滾時，新股票的 id 根本不存在。
            knownSecurities.Remember(changed, freshIds);
        }
        catch
        {
            // 失敗原因可能就是 id 過期（例如外鍵錯誤），下一輪重新查一次全市場。
            knownSecurities.Clear();
            throw;
        }

        // 交易確定成功才記住，交易失敗時不會留下資料庫沒有的一輪。
        Volatile.Write(ref lastSavedRun, AsStored(runId, capturedAt, snapshot));

        logger.LogInformation("寫入 {Count} 檔盤中報價（run {RunId}）。", written, runId);

        return new IntradaySaveResult
        {
            Written = true,
            RunId = runId,
            QuoteCount = written,
            Total = total,
            PreviousTotal = previousTotal
        };
    }

    /// <summary>
    /// 在新交易日的第一輪族群熱度成功保存後，才清理更舊的盤中資料。
    ///
    /// 原始報價與族群熱度現在是非同步兩階段：若在 raw Save 立刻刪除舊日資料，
    /// 族群分類或 CDN 暫時失敗時，資料庫 fallback 會連上一份完整族群快照都沒有。
    /// 因此清理延後到衍生資料成功後；失敗時保留資料，下一次仍可補做。
    /// </summary>
    public async Task<int> DeleteSupersededRunsAsync(
        DateOnly tradeDate,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await SupabaseConnection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var deleted = await DeleteSupersededRunsAsync(connection, tradeDate, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (deleted > 0)
        {
            logger.LogInformation(
                "新交易日 {TradeDate:yyyy-MM-dd} 的族群熱度已完成，刪除 {Count} 輪舊盤中快照。",
                tradeDate,
                deleted);
        }

        return deleted;
    }

    /// <summary>
    /// 讀取目前網站會顯示的最新一輪盤中快照，供 migration 後補回衍生欄位。
    /// 這裡只讀既有資料，不會動到明細或量能曲線。
    /// </summary>
    public Task<StoredIntradaySnapshot?> LoadLatestSnapshotAsync(
        CancellationToken cancellationToken = default)
        => LoadSnapshotAsync(
            """
            order by trade_date desc, captured_at desc
            limit 1
            """,
            cancellationToken);

    /// <summary>
    /// 讀取最早一輪尚未產生族群熱度的原始快照，作為衍生處理器的 durable 待辦。
    /// 記憶體喚醒遺失或 Collector 重啟時，仍可從這裡補回，不依賴單次通知。
    /// </summary>
    public Task<StoredIntradaySnapshot?> LoadOldestSnapshotMissingTopicHeatAsync(
        CancellationToken cancellationToken = default)
        => LoadSnapshotAsync(
            """
            where not exists (
                select 1
                from intraday_topic_heat heat
                where heat.run_id = intraday_runs.id)
            order by trade_date asc, captured_at asc, id asc
            limit 1
            """,
            cancellationToken);

    internal const string NewestRunMissingTopicHeatCommandText =
        """
        select id
        from intraday_runs
        where not exists (
            select 1
            from intraday_topic_heat heat
            where heat.run_id = intraday_runs.id)
        order by trade_date desc, captured_at desc, id desc
        limit 1
        """;

    /// <summary>
    /// 讀取最新一輪尚未產生族群熱度的原始快照。
    /// 背景 consumer 有 backlog 時先追最新輪，讓公開 topic-latest 儘快接近 raw；
    /// 舊輪次仍留在 durable 待辦，稍後再補算。
    ///
    /// 待辦仍由資料庫決定，但先只查輪次編號：正好是這個程序剛存的那一輪，就不必再把
    /// 全市場讀回來；程序重啟、另一個 Collector 存的輪次或漏掉的舊輪次才走資料庫。
    /// </summary>
    public async Task<StoredIntradaySnapshot?> LoadNewestSnapshotMissingTopicHeatAsync(
        CancellationToken cancellationToken = default)
    {
        long? runId;

        await using (var connection = await SupabaseConnection.OpenAsync(cancellationToken))
        await using (var command = new NpgsqlCommand(NewestRunMissingTopicHeatCommandText, connection))
        {
            runId = await command.ExecuteScalarAsync(cancellationToken) as long?;
        }

        if (runId is not { } pendingRunId)
        {
            return null;
        }

        return RecallSavedRun(pendingRunId)
            ?? await LoadSnapshotAsync($"where id = {pendingRunId}", cancellationToken);
    }

    /// <summary>只有編號完全相同才回傳記住的一輪，其餘一律交回資料庫。</summary>
    internal StoredIntradaySnapshot? RecallSavedRun(long runId)
        => Volatile.Read(ref lastSavedRun) is { } saved && saved.RunId == runId ? saved : null;

    internal void RememberSavedRun(StoredIntradaySnapshot saved)
        => Volatile.Write(ref lastSavedRun, saved);

    /// <summary>
    /// 把剛寫入的一輪換算成 <see cref="LoadSnapshotAsync"/> 會讀回來的內容，兩條路算出的族群熱度才會相同：
    /// 價格與漲跌幅是 numeric 兩位小數（資料庫四捨五入，小數位數固定兩位）、成交額取整數、
    /// 興櫃在 securities 存成 TPEX、種類依代號與名稱重判、時間是 UTC 微秒。週月漲跌額外保留在記憶體供族群成員使用。
    /// </summary>
    internal static StoredIntradaySnapshot AsStored(
        long runId,
        DateTimeOffset capturedAt,
        IntradaySnapshot snapshot)
        => new(
            runId,
            new DateTimeOffset(capturedAt.UtcTicks - (capturedAt.UtcTicks % 10), TimeSpan.Zero),
            new IntradaySnapshot
            {
                TradeDate = snapshot.TradeDate,
                MarketIndices = snapshot.MarketIndices,
                Quotes = [.. snapshot.Quotes.Select(quote => new IntradayQuote
                {
                    Ticker = quote.Ticker,
                    Name = quote.Name,
                    Market = quote.Market == Market.Emerging ? Market.Tpex : quote.Market,
                    Kind = StoredKind(quote.Ticker, quote.Name),
                    Price = AsStoredNumeric(quote.Price),
                    EstimatedTradingValue = (long)quote.EstimatedTradingValue,
                    ChangePercent = AsStoredNumeric(quote.ChangePercent),
                    WeeklyChangePercent = quote.WeeklyChangePercent,
                    MonthlyChangePercent = quote.MonthlyChangePercent,
                    MonthlyFromListing = quote.MonthlyFromListing,
                    OpenPrice = AsStoredNumeric(quote.OpenPrice),
                    HighPrice = AsStoredNumeric(quote.HighPrice),
                    LowPrice = AsStoredNumeric(quote.LowPrice),
                    PriceSource = IntradayPriceSource.None,
                    TradingVolume = 0m
                })]
            });

    // 加 0.00m 是把小數位數補滿兩位：資料庫讀回來的 12.30 不是 12.3，輸出成 JSON 時看得出差別。
    private static decimal? AsStoredNumeric(decimal? value)
        => value is { } number ? Math.Round(number, 2, MidpointRounding.AwayFromZero) + 0.00m : null;

    // 資料庫沒有種類欄位：0 開頭是 ETF，其餘依名稱把 TDR（-DR）分出來。
    // 興櫃在這裡會讀回 TPEX（securities.market 有 check constraint，見 SecurityCatalog），
    // 種類仍是一般股票，族群熱度只需要代號，不受影響。
    private static StockKind StoredKind(string ticker, string name)
        => QuoteFieldParser.IsTaiwanEtfTicker(ticker)
            ? StockKind.Etf
            : TaiwanSecurityRules.Reclassify(StockKind.CommonStock, ticker, name);

    private async Task<StoredIntradaySnapshot?> LoadSnapshotAsync(
        string runSelection,
        CancellationToken cancellationToken)
    {
        await using var connection = await SupabaseConnection.OpenAsync(cancellationToken);
        var hasIndexKlineColumns = await HasIndexKlineColumnsAsync(connection, cancellationToken);
        // 021 已套用時把指數 OHLC 帶進 CTE；未套用時仍建立同名 NULL 欄位，
        // 讓同一份查詢可在新舊資料庫 schema 讀取，不會在外層引用不存在的 CTE 欄位。
        var indexKlineRunColumns = hasIndexKlineColumns
            ? "twse_index_open, twse_index_high, twse_index_low,\n"
                + "                       tpex_index_open, tpex_index_high, tpex_index_low"
            : "null::numeric as twse_index_open, null::numeric as twse_index_high,\n"
                + "                       null::numeric as twse_index_low, null::numeric as tpex_index_open,\n"
                + "                       null::numeric as tpex_index_high, null::numeric as tpex_index_low";
        await using var command = new NpgsqlCommand(
            $"""
            with latest as (
                select id, trade_date,
                       captured_at, twse_index, twse_change_percent,
                       tpex_index, tpex_change_percent,
                       {indexKlineRunColumns}
                from intraday_runs
                {runSelection}
            )
            select latest.id, latest.trade_date,
                   latest.twse_index, latest.twse_change_percent,
                   latest.tpex_index, latest.tpex_change_percent,
                   s.symbol, s.name, s.market,
                   q.price, q.turnover, q.change_percent,
                   q.open_price, q.high_price, q.low_price,
                   latest.captured_at,
                   latest.twse_index_open, latest.twse_index_high, latest.twse_index_low,
                   latest.tpex_index_open, latest.tpex_index_high, latest.tpex_index_low
            from latest
            join intraday_quotes q on q.run_id = latest.id
            join securities s on s.id = q.security_id
            order by q.security_id
            """,
            connection);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var quotes = new List<IntradayQuote>();
        long? runId = null;
        DateOnly tradeDate = default;
        DateTimeOffset capturedAt = default;
        IReadOnlyList<MarketIndexQuote>? marketIndices = null;

        while (await reader.ReadAsync(cancellationToken))
        {
            runId ??= reader.GetInt64(0);
            tradeDate = reader.GetFieldValue<DateOnly>(1);
            capturedAt = reader.GetFieldValue<DateTimeOffset>(15);
            marketIndices ??= ReadMarketIndices(reader);
            var ticker = reader.GetString(6);

            quotes.Add(new IntradayQuote
            {
                Ticker = ticker,
                Name = reader.GetString(7),
                Market = ParseMarket(reader.GetString(8)),
                Kind = StoredKind(ticker, reader.GetString(7)),
                Price = ReadNullableDecimal(reader, 9),
                EstimatedTradingValue = reader.GetFieldValue<long>(10),
                ChangePercent = ReadNullableDecimal(reader, 11),
                OpenPrice = ReadNullableDecimal(reader, 12),
                HighPrice = ReadNullableDecimal(reader, 13),
                LowPrice = ReadNullableDecimal(reader, 14),
                PriceSource = IntradayPriceSource.None,
                TradingVolume = 0m
            });
        }

        return runId is null
            ? null
            : new StoredIntradaySnapshot(
                runId.Value,
                capturedAt,
                new IntradaySnapshot
                {
                    TradeDate = tradeDate,
                    Quotes = quotes,
                    MarketIndices = marketIndices ?? []
                });
    }

    /// <summary>
    /// 回填衍生的市場熱絡欄位；不觸碰原始報價、時間戳或盤中量能曲線。
    /// </summary>
    public async Task UpdateMarketHeatAsync(
        long runId,
        MarketHeatMetrics heat,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await SupabaseConnection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            update intraday_runs
            set market_heat_score = @marketHeatScore,
                market_heat_short_trend_score = @marketHeatShortTrendScore,
                market_heat_breadth_score = @marketHeatBreadthScore,
                market_heat_volume_score = @marketHeatVolumeScore,
                market_heat_index_daily_change_percent = @marketHeatIndexDailyChangePercent,
                market_heat_index_weekly_change_percent = @marketHeatIndexWeeklyChangePercent,
                market_heat_up_count = @marketHeatUpCount,
                market_heat_down_count = @marketHeatDownCount,
                market_heat_flat_count = @marketHeatFlatCount,
                market_heat_compared_stock_count = @marketHeatComparedStockCount,
                market_heat_turnover = @marketHeatTurnover,
                market_heat_previous_turnover = @marketHeatPreviousTurnover,
                market_heat_turnover_change = @marketHeatTurnoverChange,
                market_heat_turnover_change_rate = @marketHeatTurnoverChangeRate,
                market_heat_average_turnover = @marketHeatAverageTurnover,
                market_heat_volume_ratio = @marketHeatVolumeRatio
            where id = @runId
            """,
            connection);

        AddNullableDecimal(command, "marketHeatScore", heat.Score);
        AddNullableDecimal(command, "marketHeatShortTrendScore", heat.ShortTrendScore);
        AddNullableDecimal(command, "marketHeatBreadthScore", heat.BreadthScore);
        AddNullableDecimal(command, "marketHeatVolumeScore", heat.VolumeScore);
        AddNullableDecimal(command, "marketHeatIndexDailyChangePercent", heat.IndexDailyChangePercent);
        AddNullableDecimal(command, "marketHeatIndexWeeklyChangePercent", heat.IndexWeeklyChangePercent);
        AddNullableInt(command, "marketHeatUpCount", heat.UpCount);
        AddNullableInt(command, "marketHeatDownCount", heat.DownCount);
        AddNullableInt(command, "marketHeatFlatCount", heat.FlatCount);
        AddNullableInt(command, "marketHeatComparedStockCount", heat.ComparedStockCount);
        AddNullableDecimal(command, "marketHeatTurnover", heat.MarketTurnover);
        AddNullableDecimal(command, "marketHeatPreviousTurnover", heat.PreviousMarketTurnover);
        AddNullableDecimal(command, "marketHeatTurnoverChange", heat.MarketTurnoverChange);
        AddNullableDecimal(command, "marketHeatTurnoverChangeRate", heat.MarketTurnoverChangeRate);
        AddNullableDecimal(command, "marketHeatAverageTurnover", heat.AverageMarketTurnover);
        AddNullableDecimal(command, "marketHeatVolumeRatio", heat.VolumeRatio);
        command.Parameters.AddWithValue("runId", runId);

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"找不到要回填的盤中快照 run {runId}。");
        }
    }

    /// <summary>
    /// 同一個交易日、這一輪之前最後一次寫進去的全市場合計。
    /// 讀資料庫而不是記在記憶體裡，收集器中途重啟才不會失去比較基準。
    /// </summary>
    private static async Task<decimal?> ReadPreviousTotalAsync(
        NpgsqlConnection connection,
        DateOnly tradeDate,
        DateTimeOffset capturedAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select turnover_total
            from intraday_curve
            where trade_date = @tradeDate and captured_at < @capturedAt
            order by captured_at desc
            limit 1
            """,
            connection);

        command.Parameters.AddWithValue("tradeDate", tradeDate);
        command.Parameters.AddWithValue("capturedAt", capturedAt);

        var value = await command.ExecuteScalarAsync(cancellationToken);

        return value is null or DBNull ? null : Convert.ToDecimal(value);
    }

    private static async Task<int> DeleteSupersededRunsAsync(
        NpgsqlConnection connection,
        DateOnly tradeDate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteSupersededRunsCommandText, connection);
        command.Parameters.AddWithValue("tradeDate", tradeDate);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> HasIndexKlineColumnsAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            select count(*) = 6
            from information_schema.columns
            where table_schema = 'public'
              and table_name = 'intraday_runs'
              and column_name in (
                  'twse_index_open', 'twse_index_high', 'twse_index_low',
                  'tpex_index_open', 'tpex_index_high', 'tpex_index_low')
            """,
            connection);

        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task UpdateIndexKlineAsync(
        NpgsqlConnection connection,
        long runId,
        MarketIndexQuote? twse,
        MarketIndexQuote? tpex,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            update intraday_runs
            set twse_index_open = @twseIndexOpen,
                twse_index_high = @twseIndexHigh,
                twse_index_low = @twseIndexLow,
                tpex_index_open = @tpexIndexOpen,
                tpex_index_high = @tpexIndexHigh,
                tpex_index_low = @tpexIndexLow
            where id = @runId
            """,
            connection);

        AddNullableDecimal(command, "twseIndexOpen", twse?.OpenPrice);
        AddNullableDecimal(command, "twseIndexHigh", twse?.HighPrice);
        AddNullableDecimal(command, "twseIndexLow", twse?.LowPrice);
        AddNullableDecimal(command, "tpexIndexOpen", tpex?.OpenPrice);
        AddNullableDecimal(command, "tpexIndexHigh", tpex?.HighPrice);
        AddNullableDecimal(command, "tpexIndexLow", tpex?.LowPrice);
        command.Parameters.AddWithValue("runId", runId);

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"找不到要更新指數 K 線的盤中快照 run {runId}。");
        }
    }

    /// <summary>
    /// 同一個時間戳重跑時覆寫，不會留下半套資料。
    /// </summary>
    private static async Task<long> InsertRunAsync(
        NpgsqlConnection connection,
        IntradaySnapshot snapshot,
        DateTimeOffset capturedAt,
        string source,
        bool hasIndexKlineColumns,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into intraday_runs (
                trade_date, captured_at, source, quote_count,
                twse_index, twse_change_percent, twse_year_to_date_change_percent,
                tpex_index, tpex_change_percent, tpex_year_to_date_change_percent,
                market_heat_score, market_heat_short_trend_score, market_heat_breadth_score,
                market_heat_volume_score, market_heat_index_daily_change_percent,
                market_heat_index_weekly_change_percent, market_heat_up_count,
                market_heat_down_count, market_heat_flat_count, market_heat_compared_stock_count,
                market_heat_turnover, market_heat_previous_turnover, market_heat_turnover_change,
                market_heat_turnover_change_rate, market_heat_average_turnover, market_heat_volume_ratio)
            values (
                @tradeDate, @capturedAt, @source, @quoteCount,
                @twseIndex, @twseChangePercent, @twseYearToDateChangePercent,
                @tpexIndex, @tpexChangePercent, @tpexYearToDateChangePercent,
                @marketHeatScore, @marketHeatShortTrendScore, @marketHeatBreadthScore,
                @marketHeatVolumeScore, @marketHeatIndexDailyChangePercent,
                @marketHeatIndexWeeklyChangePercent, @marketHeatUpCount,
                @marketHeatDownCount, @marketHeatFlatCount, @marketHeatComparedStockCount,
                @marketHeatTurnover, @marketHeatPreviousTurnover, @marketHeatTurnoverChange,
                @marketHeatTurnoverChangeRate, @marketHeatAverageTurnover, @marketHeatVolumeRatio)
            on conflict (trade_date, captured_at, source)
                do update set quote_count = excluded.quote_count,
                              twse_index = excluded.twse_index,
                              twse_change_percent = excluded.twse_change_percent,
                              twse_year_to_date_change_percent = excluded.twse_year_to_date_change_percent,
                              tpex_index = excluded.tpex_index,
                              tpex_change_percent = excluded.tpex_change_percent,
                              tpex_year_to_date_change_percent = excluded.tpex_year_to_date_change_percent,
                              market_heat_score = excluded.market_heat_score,
                              market_heat_short_trend_score = excluded.market_heat_short_trend_score,
                              market_heat_breadth_score = excluded.market_heat_breadth_score,
                              market_heat_volume_score = excluded.market_heat_volume_score,
                              market_heat_index_daily_change_percent = excluded.market_heat_index_daily_change_percent,
                              market_heat_index_weekly_change_percent = excluded.market_heat_index_weekly_change_percent,
                              market_heat_up_count = excluded.market_heat_up_count,
                              market_heat_down_count = excluded.market_heat_down_count,
                              market_heat_flat_count = excluded.market_heat_flat_count,
                              market_heat_compared_stock_count = excluded.market_heat_compared_stock_count,
                              market_heat_turnover = excluded.market_heat_turnover,
                              market_heat_previous_turnover = excluded.market_heat_previous_turnover,
                              market_heat_turnover_change = excluded.market_heat_turnover_change,
                              market_heat_turnover_change_rate = excluded.market_heat_turnover_change_rate,
                              market_heat_average_turnover = excluded.market_heat_average_turnover,
                              market_heat_volume_ratio = excluded.market_heat_volume_ratio
            returning id
            """,
            connection);

        command.Parameters.AddWithValue("tradeDate", snapshot.TradeDate);
        command.Parameters.AddWithValue("capturedAt", capturedAt);
        command.Parameters.AddWithValue("source", source);
        command.Parameters.AddWithValue("quoteCount", snapshot.Quotes.Count);

        var twse = snapshot.MarketIndices.FirstOrDefault(index => index.Market == Market.Twse);
        var tpex = snapshot.MarketIndices.FirstOrDefault(index => index.Market == Market.Tpex);

        AddNullableDecimal(command, "twseIndex", twse?.Value);
        AddNullableDecimal(command, "twseChangePercent", twse?.ChangePercent);
        AddNullableDecimal(command, "twseYearToDateChangePercent", twse?.YearToDateChangePercent);
        AddNullableDecimal(command, "tpexIndex", tpex?.Value);
        AddNullableDecimal(command, "tpexChangePercent", tpex?.ChangePercent);
        AddNullableDecimal(command, "tpexYearToDateChangePercent", tpex?.YearToDateChangePercent);

        var heat = snapshot.MarketHeat;
        AddNullableDecimal(command, "marketHeatScore", heat?.Score);
        AddNullableDecimal(command, "marketHeatShortTrendScore", heat?.ShortTrendScore);
        AddNullableDecimal(command, "marketHeatBreadthScore", heat?.BreadthScore);
        AddNullableDecimal(command, "marketHeatVolumeScore", heat?.VolumeScore);
        AddNullableDecimal(command, "marketHeatIndexDailyChangePercent", heat?.IndexDailyChangePercent);
        AddNullableDecimal(command, "marketHeatIndexWeeklyChangePercent", heat?.IndexWeeklyChangePercent);
        AddNullableInt(command, "marketHeatUpCount", heat?.UpCount);
        AddNullableInt(command, "marketHeatDownCount", heat?.DownCount);
        AddNullableInt(command, "marketHeatFlatCount", heat?.FlatCount);
        AddNullableInt(command, "marketHeatComparedStockCount", heat?.ComparedStockCount);
        AddNullableDecimal(command, "marketHeatTurnover", heat?.MarketTurnover);
        AddNullableDecimal(command, "marketHeatPreviousTurnover", heat?.PreviousMarketTurnover);
        AddNullableDecimal(command, "marketHeatTurnoverChange", heat?.MarketTurnoverChange);
        AddNullableDecimal(command, "marketHeatTurnoverChangeRate", heat?.MarketTurnoverChangeRate);
        AddNullableDecimal(command, "marketHeatAverageTurnover", heat?.AverageMarketTurnover);
        AddNullableDecimal(command, "marketHeatVolumeRatio", heat?.VolumeRatio);

        var runId = (long)(await command.ExecuteScalarAsync(cancellationToken))!;

        if (hasIndexKlineColumns)
        {
            await UpdateIndexKlineAsync(connection, runId, twse, tpex, cancellationToken);
        }

        await using var cleanup = new NpgsqlCommand(
            "delete from intraday_quotes where run_id = @runId",
            connection);

        cleanup.Parameters.AddWithValue("runId", runId);

        await cleanup.ExecuteNonQueryAsync(cancellationToken);

        return runId;
    }

    private static void AddNullableDecimal(
        NpgsqlCommand command,
        string name,
        decimal? value)
    {
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Numeric)
        {
            Value = value is { } number ? number : DBNull.Value
        });
    }

    private static void AddNullableInt(
        NpgsqlCommand command,
        string name,
        int? value)
    {
        command.Parameters.AddWithValue(name, value is { } number ? number : DBNull.Value);
    }

    private static IReadOnlyList<MarketIndexQuote> ReadMarketIndices(NpgsqlDataReader reader)
    {
        var indices = new List<MarketIndexQuote>(2);

        AddMarketIndex(
            indices,
            Market.Twse,
            ReadNullableDecimal(reader, 2),
            ReadNullableDecimal(reader, 3),
            ReadNullableDecimal(reader, 16),
            ReadNullableDecimal(reader, 17),
            ReadNullableDecimal(reader, 18));
        AddMarketIndex(
            indices,
            Market.Tpex,
            ReadNullableDecimal(reader, 4),
            ReadNullableDecimal(reader, 5),
            ReadNullableDecimal(reader, 19),
            ReadNullableDecimal(reader, 20),
            ReadNullableDecimal(reader, 21));

        return indices;
    }

    private static void AddMarketIndex(
        ICollection<MarketIndexQuote> indices,
        Market market,
        decimal? value,
        decimal? changePercent,
        decimal? openPrice,
        decimal? highPrice,
        decimal? lowPrice)
    {
        if (value is not { } indexValue)
        {
            return;
        }

        indices.Add(new MarketIndexQuote
        {
            Market = market,
            Value = indexValue,
            OpenPrice = openPrice,
            HighPrice = highPrice,
            LowPrice = lowPrice,
            ChangePercent = changePercent
        });
    }

    private static Market ParseMarket(string raw)
        => raw switch
        {
            "TWSE" => Market.Twse,
            "TPEX" => Market.Tpex,
            _ => throw new InvalidOperationException($"未知市場：{raw}。")
        };

    private static decimal? ReadNullableDecimal(NpgsqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<decimal>(ordinal);

    /// <summary>
    /// 明細會在盤後資料補齊後整批刪除，但全市場的累計成交額曲線刪掉就算不回來，
    /// 所以每輪留一列合計。直接從剛寫進去的明細加總，數字保證跟明細一致。
    /// </summary>
    private static async Task InsertCurveAsync(
        NpgsqlConnection connection,
        DateOnly tradeDate,
        DateTimeOffset capturedAt,
        decimal turnoverTotal,
        int quoteCount,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into intraday_curve (trade_date, captured_at, turnover_total, quote_count)
            values (@tradeDate, @capturedAt, @turnoverTotal, @quoteCount)
            on conflict (trade_date, captured_at)
                do update set turnover_total = excluded.turnover_total,
                              quote_count = excluded.quote_count
            """,
            connection);

        command.Parameters.AddWithValue("tradeDate", tradeDate);
        command.Parameters.AddWithValue("capturedAt", capturedAt);
        command.Parameters.AddWithValue("turnoverTotal", turnoverTotal);
        command.Parameters.AddWithValue("quoteCount", quoteCount);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// 近兩千列一次送出。
    ///
    /// 不用 COPY 是因為 PostgreSQL 對啟用了 row-level security 的角色直接拒絕
    /// （COPY FROM not supported with row-level security），
    /// 改用單一 INSERT 展開陣列，同樣只有一次來回。
    /// </summary>
    private static async Task<int> InsertQuotesAsync(
        NpgsqlConnection connection,
        long runId,
        IReadOnlyList<IntradayQuote> quotes,
        Dictionary<string, int> securityIds,
        CancellationToken cancellationToken)
    {
        var rows = quotes.Where(quote => securityIds.ContainsKey(quote.Ticker)).ToArray();

        if (rows.Length == 0)
        {
            return 0;
        }

        await using var command = new NpgsqlCommand(
            """
            insert into intraday_quotes (
                run_id, security_id, price, turnover, change_percent,
                open_price, high_price, low_price)
            select @runId, * from unnest(
                @securityIds::int[], @prices::numeric[], @turnovers::bigint[], @changePercents::numeric[],
                @openPrices::numeric[], @highPrices::numeric[], @lowPrices::numeric[])
            """,
            connection);

        command.Parameters.AddWithValue("runId", runId);
        command.Parameters.AddWithValue("securityIds", rows.Select(row => securityIds[row.Ticker]).ToArray());
        command.Parameters.Add(new NpgsqlParameter("prices", NpgsqlDbType.Array | NpgsqlDbType.Numeric)
        {
            Value = rows.Select(row => row.Price).ToArray()
        });
        command.Parameters.AddWithValue("turnovers", rows.Select(row => (long)row.EstimatedTradingValue).ToArray());
        command.Parameters.Add(new NpgsqlParameter("changePercents", NpgsqlDbType.Array | NpgsqlDbType.Numeric)
        {
            Value = rows.Select(row => row.ChangePercent).ToArray()
        });
        command.Parameters.Add(new NpgsqlParameter("openPrices", NpgsqlDbType.Array | NpgsqlDbType.Numeric)
        {
            Value = rows.Select(row => row.OpenPrice).ToArray()
        });
        command.Parameters.Add(new NpgsqlParameter("highPrices", NpgsqlDbType.Array | NpgsqlDbType.Numeric)
        {
            Value = rows.Select(row => row.HighPrice).ToArray()
        });
        command.Parameters.Add(new NpgsqlParameter("lowPrices", NpgsqlDbType.Array | NpgsqlDbType.Numeric)
        {
            Value = rows.Select(row => row.LowPrice).ToArray()
        });

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// 一輪盤中收集寫進資料庫的結果。<see cref="Written"/> 是 false 代表這一輪的數字
/// 過不了「累計成交金額不會倒退」這關，整輪被擋下來沒有寫。
/// </summary>
public sealed record IntradaySaveResult
{
    public required bool Written { get; init; }

    /// <summary>成功寫入時這一輪在 <c>intraday_runs</c> 的識別碼；被拒絕時為 null。</summary>
    public long? RunId { get; init; }

    public required int QuoteCount { get; init; }

    /// <summary>這一輪估算的全市場成交金額，單位為元。沒寫進去的時候也留著，方便對照。</summary>
    public required decimal Total { get; init; }

    /// <summary>同一天上一輪的全市場成交金額。今天的第一輪是 null。</summary>
    public decimal? PreviousTotal { get; init; }
}

/// <summary>
/// 資料庫裡最新一輪的原始盤中快照與其 run id。
/// </summary>
/// <summary>
/// 這個程序已確認存在 securities 的代號與 id。代號、名稱、市場都沒變的列不必再寫入或查詢；
/// 新股票與改名照舊走 <see cref="SecurityCatalog.UpsertAsync"/>。只活在單一程序內，
/// 每次接力重新啟動的第一輪仍會完整寫入一次，所以其他流程改到的名稱會在下一棒同步回來。
/// </summary>
internal sealed class KnownSecurityIds
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, (Market Market, string Name, int Id)> known = new(StringComparer.Ordinal);

    public IReadOnlyList<(Market Market, string Ticker, string Name)> FindChanged(
        IReadOnlyList<(Market Market, string Ticker, string Name)> securities)
    {
        lock (gate)
        {
            return
            [
                .. securities.Where(security =>
                    !known.TryGetValue(security.Ticker, out var existing)
                    || existing.Market != security.Market
                    || !string.Equals(existing.Name, security.Name, StringComparison.Ordinal))
            ];
        }
    }

    /// <summary>這一輪全部代號的 id：剛查到的優先。兩邊都沒有的代號不會出現，寫入時會略過，和原本查不到 id 時相同。</summary>
    public Dictionary<string, int> Resolve(
        IReadOnlyList<(Market Market, string Ticker, string Name)> securities,
        IReadOnlyDictionary<string, int> fresh)
    {
        lock (gate)
        {
            var ids = new Dictionary<string, int>(securities.Count, StringComparer.Ordinal);

            foreach (var security in securities)
            {
                if (fresh.TryGetValue(security.Ticker, out var id))
                {
                    ids[security.Ticker] = id;
                }
                else if (known.TryGetValue(security.Ticker, out var existing))
                {
                    ids[security.Ticker] = existing.Id;
                }
            }

            return ids;
        }
    }

    public void Remember(
        IReadOnlyList<(Market Market, string Ticker, string Name)> changed,
        IReadOnlyDictionary<string, int> fresh)
    {
        lock (gate)
        {
            foreach (var security in changed)
            {
                if (fresh.TryGetValue(security.Ticker, out var id))
                {
                    known[security.Ticker] = (security.Market, security.Name, id);
                }
            }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            known.Clear();
        }
    }
}

public sealed record StoredIntradaySnapshot(
    long RunId,
    DateTimeOffset CapturedAt,
    IntradaySnapshot Snapshot);
