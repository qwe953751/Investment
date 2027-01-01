using System.Net;
using System.Text.Json;
using Invest.Web.Features.Assets.Preview;
using Invest.Web.Infrastructure.Database;
using Invest.Web.Infrastructure.MarketData;
using Npgsql;
using NpgsqlTypes;
using static Invest.Web.Features.Assets.Preview.StockReviewJournal;
using static Invest.Web.Features.Assets.Services.StockReviewCalculator;

namespace Invest.Web.Infrastructure.Assets;

internal static class StockReviewSync
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task RunAsync(string[] args, CancellationToken token = default)
    {
        var import = args is ["import", _, _];
        if (!import && args is not ["all" or "tw" or "us" or "pending"])
            throw new ArgumentException("stock-review-sync <all|tw|us|pending> or import <date> <private-local-file>");
        if (import && !DateOnly.TryParseExact(args[1], "yyyy-MM-dd", out _))
            throw new ArgumentException("An explicit date is required for historical import.");

        await using var connection = await SupabaseConnection.OpenAsync(token);
        var accounts = await AccountsAsync(connection, token);
        var instant = DateTimeOffset.UtcNow;
        if (import)
            await ImportAsync(connection, accounts, DateOnly.ParseExact(args[1], "yyyy-MM-dd"), args[2], instant, token);
        else if (args[0] is "tw" or "us")
            accounts = accounts.Where(row => row.Market == (args[0] == "tw" ? "台股" : "美股")).ToArray();

        using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
            { Timeout = TimeSpan.FromSeconds(25) };
        var closedDates = await TaiwanClosedDatesAsync(http, token);
        using var calculator = new StockReviewPreview(http, "");
        var processed = 0;
        foreach (var account in accounts)
        {
            var today = DayOf(instant, account.Market);
            var pendingOnly = args[0] == "pending";
            if (!import && !pendingOnly)
            {
                var (session, late) = SessionFor(instant, account.Market, closedDates);
                await CaptureAsync(connection, account.Id, session, instant, late, token);
            }
            var (pendingFrom, pendingThrough) = await PendingDatesAsync(connection, account.Id, token);
            if (pendingOnly && pendingFrom is null) continue;

            // Older US entries were filed under the Taipei date, which can be tomorrow in New York.
            var reportThrough = pendingThrough > today ? pendingThrough.Value : today;
            var usualStart = today.AddDays(-60);
            var reportFrom = pendingFrom is { } first && (pendingOnly || first < usualStart) ? first : usualStart;
            var lookback = DateOnly.FromDayNumber(Math.Max(0, reportFrom.DayNumber - 60));
            var days = await ReadAsync(connection, account.Id, lookback, reportThrough, token);
            if (days.Length > 0)
            {
                var report = await calculator.AnalyzeDaysAsync(account.Market == "美股", days, days[0].Date, token);
                await SaveReportsAsync(connection, account.Id, reportFrom, reportThrough, report.Days, token);
                processed++;
            }
        }
        Console.WriteLine($"持倉復盤已處理 {processed} 個帳戶。");
    }

    /// <summary>
    /// 這一刻的持股屬於哪個交易日：最近一個已收盤的交易日，不是執行當下的日期。
    /// 排程常拖到隔天凌晨，用執行日期會把 D 日收盤的持股記成 D+1，週五的記成週六（2026-12-17 起發生）。
    /// Late＝下一個交易日已經開盤，持股可能已含新的買賣；那一天已有快照時不覆蓋。
    /// </summary>
    internal static (DateOnly Date, bool Late) SessionFor(DateTimeOffset instant, string market, IReadOnlySet<DateOnly> taiwanClosed)
    {
        var us = market == "美股";
        var local = LocalTime(instant, market);
        var today = DateOnly.FromDateTime(local.DateTime);
        var time = TimeOnly.FromDateTime(local.DateTime);
        var (open, close) = us ? (new TimeOnly(9, 30), new TimeOnly(16, 0)) : (new TimeOnly(9, 0), new TimeOnly(13, 30));
        if (IsTradingDay(today) && time >= close) return (today, false);

        var date = today.AddDays(-1);
        while (!IsTradingDay(date)) date = date.AddDays(-1);
        return (date, IsTradingDay(today) && time >= open);

        bool IsTradingDay(DateOnly day) => us
            ? MarketHolidayCalendar.IsTradingDay("us", day)
            : day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !taiwanClosed.Contains(day);
    }

    /// <summary>證交所休市日（daily-snapshot 每天更新到 data 分支）。讀不到就只排除週末，不擋快照。</summary>
    private static async Task<IReadOnlySet<DateOnly>> TaiwanClosedDatesAsync(HttpClient http, CancellationToken token)
    {
        try
        {
            using var document = JsonDocument.Parse(await http.GetStringAsync(
                "https://raw.githubusercontent.com/qwe953751/Investment/data/market-calendar.json", token));
            return document.RootElement.GetProperty("closedDates").EnumerateArray()
                .Select(item => DateOnly.ParseExact(item.GetString()!, "yyyy-MM-dd")).ToHashSet();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or KeyNotFoundException
            or FormatException or TaskCanceledException && !token.IsCancellationRequested)
        {
            Console.WriteLine($"::warning::讀不到證交所休市日，這次只排除週末：{exception.Message}");
            return new HashSet<DateOnly>();
        }
    }

    private static async Task<ReviewAccount[]> AccountsAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            select a.id, a.name, a.market
            from public.asset_accounts a join public.asset_owners o on o.id = a.owner_id
            where o.name = 'Frank' and (a.name, a.market) in
                (('台股操作', '台股'), ('台股存股', '台股'), ('美股', '美股'))
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(token);
        var accounts = new List<ReviewAccount>();
        while (await reader.ReadAsync(token))
            accounts.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        if (accounts.Count != 3 || accounts.Select(row => row.Name).Distinct().Count() != 3)
            throw new InvalidOperationException("The three registered stock-review accounts could not be uniquely matched.");
        return [.. accounts];
    }

    private static async Task ImportAsync(NpgsqlConnection connection, ReviewAccount[] accounts, DateOnly date,
        string path, DateTimeOffset instant, CancellationToken token)
    {
        using var journal = new StockReviewJournal(path);
        var local = await journal.LoadAsync(token);
        var seed = accounts.Select(account => (Account: account, Snapshot: local.GetValueOrDefault(account.Id)?.Days
            .SingleOrDefault(day => day.Date == date && !day.Simulated))).ToArray();
        if (seed.Any(row => row.Snapshot is not { CapturedAt: { } at } day || day.Holdings.Length == 0
            || DayOf(at, row.Account.Market) != date || date > DayOf(instant, row.Account.Market)))
            throw new InvalidOperationException("A dated, nonempty local snapshot is required for all three accounts.");

        await using var transaction = await connection.BeginTransactionAsync(token);
        foreach (var (account, day) in seed)
        {
            await using var command = new NpgsqlCommand("""
                insert into public.asset_stock_review
                    (account_id, snapshot_date, captured_at, holdings, reason, note, imported)
                values (@account, @date, @at, @holdings, @reason, @note, true)
                on conflict (account_id, snapshot_date) do update
                set captured_at = excluded.captured_at, holdings = excluded.holdings, reason = excluded.reason,
                    note = coalesce(asset_stock_review.note, excluded.note), imported = true,
                    comparison = null
                where asset_stock_review.captured_at is null
                """, connection, transaction);
            command.Parameters.AddWithValue("account", account.Id);
            command.Parameters.AddWithValue("date", date);
            command.Parameters.AddWithValue("at", day!.CapturedAt!.Value.ToUniversalTime());
            command.Parameters.AddWithValue("holdings", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(day.Holdings, Json));
            command.Parameters.AddWithValue("reason", day.Reason);
            command.Parameters.AddWithValue("note", NpgsqlDbType.Text, (object?)day.Note ?? DBNull.Value);
            if (await command.ExecuteNonQueryAsync(token) == 0)
            {
                await using var check = new NpgsqlCommand("""
                    select imported and holdings = @holdings
                    from public.asset_stock_review where account_id = @account and snapshot_date = @date
                    """, connection, transaction);
                check.Parameters.AddWithValue("account", account.Id);
                check.Parameters.AddWithValue("date", date);
                check.Parameters.AddWithValue("holdings", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(day.Holdings, Json));
                if (await check.ExecuteScalarAsync(token) is not true)
                    throw new InvalidOperationException("An existing snapshot conflicts with the requested import.");
            }
        }
        await transaction.CommitAsync(token);
        Console.WriteLine($"{date:yyyy-MM-dd} 已回補或核對：{seed.Length} 個帳戶，{seed.Sum(row => row.Snapshot!.Holdings.Length)} 筆。");
    }

    private static async Task CaptureAsync(NpgsqlConnection connection, Guid account, DateOnly date,
        DateTimeOffset instant, bool late, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            select upper(trim(ticker)), name, quantity, cost from public.asset_holdings
            where account_id = @account and nullif(trim(ticker), '') is not null order by id
            """, connection);
        command.Parameters.AddWithValue("account", account);
        var positions = new List<Holding>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                positions.Add(new(reader.GetString(0), reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetDecimal(2), reader.IsDBNull(3) ? null : reader.GetDecimal(3)));

        await using var insert = new NpgsqlCommand("""
            insert into public.asset_stock_review (account_id, snapshot_date, captured_at, holdings, reason)
            values (@account, @date, @at, @holdings, coalesce((
                select reason from public.asset_stock_review
                where account_id = @account and snapshot_date < @date and captured_at is not null
                order by snapshot_date desc limit 1), ''))
            on conflict (account_id, snapshot_date) do update
            set captured_at = excluded.captured_at, holdings = excluded.holdings,
                reason = case when asset_stock_review.captured_at is null then excluded.reason else asset_stock_review.reason end,
                comparison = case when asset_stock_review.holdings = excluded.holdings then asset_stock_review.comparison end
            where not asset_stock_review.imported and not asset_stock_review.ocr_applied and
                (asset_stock_review.captured_at is null or (not @late and asset_stock_review.captured_at <= excluded.captured_at))
            """, connection);
        insert.Parameters.AddWithValue("account", account);
        insert.Parameters.AddWithValue("date", date);
        insert.Parameters.AddWithValue("at", instant);
        insert.Parameters.AddWithValue("late", late);
        insert.Parameters.AddWithValue("holdings", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(Normalize(positions), Json));
        await insert.ExecuteNonQueryAsync(token);
    }

    private static async Task<(DateOnly? From, DateOnly? Through)> PendingDatesAsync(
        NpgsqlConnection connection, Guid account, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            select min(snapshot_date), max(snapshot_date)
            from public.asset_stock_review
            where account_id = @account and ocr_applied and captured_at is not null and comparison is null
            """, connection);
        command.Parameters.AddWithValue("account", account);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) && !reader.IsDBNull(0)
            ? (reader.GetFieldValue<DateOnly>(0), reader.GetFieldValue<DateOnly>(1)) : (null, null);
    }

    private static async Task<Day[]> ReadAsync(NpgsqlConnection connection, Guid account, DateOnly from,
        DateOnly through, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            select snapshot_date, captured_at, reason, holdings, comparison->'outcome'
            from public.asset_stock_review
            where account_id = @account and captured_at is not null and snapshot_date <= @through and (
                snapshot_date >= @from or snapshot_date = (
                    select max(snapshot_date) from public.asset_stock_review
                    where account_id = @account and captured_at is not null and snapshot_date < @from))
            order by snapshot_date
            """, connection);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("from", from);
        command.Parameters.AddWithValue("through", through);
        await using var reader = await command.ExecuteReaderAsync(token);
        var days = new List<Day>();
        while (await reader.ReadAsync(token))
            days.Add(new(reader.GetFieldValue<DateOnly>(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(2),
                JsonSerializer.Deserialize<Holding[]>(reader.GetString(3), Json)!,
                reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<Outcome>(reader.GetString(4), Json)));
        return [.. days];
    }

    private static async Task SaveReportsAsync(NpgsqlConnection connection, Guid account, DateOnly reportFrom,
        DateOnly today, Comparison[] comparisons, CancellationToken token)
    {
        var byDate = comparisons.ToDictionary(row => row.Day.Date);
        var from = DateOnly.FromDayNumber(Math.Max(comparisons.Min(row => row.Day.Date).DayNumber, reportFrom.DayNumber));
        var rows = new List<object>();
        for (var date = from; date <= today; date = date.AddDays(1))
        {
            byDate.TryGetValue(date, out var row);
            var summaries = new[] { 7, 30, 60 }.ToDictionary(range => range, range =>
            {
                var report = ReportFor(comparisons.Where(entry => entry.Day.Date <= date
                    && entry.Day.Date.DayNumber >= date.DayNumber + 1 - range).ToArray());
                return new { report.Summary, report.Strategies };
            });
            rows.Add(new
            {
                date, capturedAt = row?.Day.CapturedAt, summaries,
                comparison = row is null ? null : new { row.PreviousDate, row.Added, row.Removed, row.Adjusted, row.Outcome }
            });
        }
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("""
            insert into public.asset_stock_review (account_id, snapshot_date, comparison, summaries)
            select @account, r.date, r.comparison, r.summaries
            from jsonb_to_recordset(@rows) as r(date date, "capturedAt" timestamptz, comparison jsonb, summaries jsonb)
            on conflict (account_id, snapshot_date) do update
            set summaries = excluded.summaries, comparison = excluded.comparison
            where asset_stock_review.captured_at is not distinct from (
                select r."capturedAt" from jsonb_to_recordset(@rows) as r(date date, "capturedAt" timestamptz)
                where r.date = excluded.snapshot_date)
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("rows", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(rows, Json));
        if (await command.ExecuteNonQueryAsync(token) != rows.Count)
            throw new InvalidOperationException("A newer holdings snapshot arrived during calculation; retry the job.");
        await transaction.CommitAsync(token);
    }

    private sealed record ReviewAccount(Guid Id, string Name, string Market);
}
