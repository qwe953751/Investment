using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Invest.Web.Infrastructure.Database;
using Invest.Web.Infrastructure.MarketData;
using Npgsql;
using NpgsqlTypes;
using static Invest.Web.Features.Assets.Services.StockReviewCalculator;

namespace Invest.Web.Infrastructure.Assets;

/// <summary>
/// 每日資產快照。日期一律是帳戶所屬市場自己的日期：台股帳戶用台北日期（週末與休市沿用前一收盤），
/// 美股帳戶只有美國交易日才有快照，金額就是那一天的美股收盤。總覽用台北日期，
/// 美股部分取那一天以前最近一個美國交易日；缺那一天的美股快照就沒有總覽，不拿別天的數字代替。
/// </summary>
internal static class AssetSnapshotSync
{
    private const string WaitingForRate = "等待當日官方匯率";
    private static readonly TimeZoneInfo Taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record Job(Guid Account, Guid Owner, DateOnly Date, DateTime Revision,
        string Market, Holding[]? Holdings, decimal? Cash, decimal? SavedCash, bool UseSavedCash)
    {
        public bool Us => IsUs(Market);
    }

    /// <summary>Provisional＝當天的官方匯率還沒公布，先用前一筆匯率，公布後同一份工作會再算一次。</summary>
    private sealed record Outcome(Estimate? Value, string? Reason, bool Provisional = false);
    internal sealed record Estimate(decimal Total, decimal MarketValue, decimal Cash, decimal? Cost, decimal? Unrealized);

    internal static async Task RunAsync(string[] args, CancellationToken token = default)
    {
        var dryRun = args is ["preview", _, _, ..];
        if (!dryRun && args.Length != 0)
            throw new ArgumentException("asset-snapshot-sync [preview <帳戶名稱> <yyyy-MM-dd> ...]");

        await using var connection = await SupabaseConnection.OpenAsync(token);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var dataRef = Environment.GetEnvironmentVariable("ASSET_SNAPSHOT_DATA_REF");
        if (dataRef is null || dataRef.Length != 40 || !dataRef.All(Uri.IsHexDigit))
            throw new InvalidOperationException("需要已核對的 data 分支提交。");
        var quotes = new ClosingQuotes(http, dataRef);
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Taipei);
        var today = DateOnly.FromDateTime(now.DateTime);

        if (dryRun)
        {
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using (var readOnly = new NpgsqlCommand("set transaction read only", connection, transaction))
                await readOnly.ExecuteNonQueryAsync(token);
            foreach (var day in args[2..].Select(date => DateOnly.ParseExact(date, "yyyy-MM-dd")))
            {
                var jobs = await ReadJobsAsync(connection, transaction, day, args[1], token);
                var job = jobs.Single();
                if (job.Us && UsSessionFor(day) != day)
                {
                    Console.WriteLine($"{day:yyyy-MM-dd} 美股休市，不產生快照。");
                    continue;
                }
                var result = await EstimateAsync(connection, transaction, quotes, job, token);
                if (result.Value is not { } value)
                {
                    Console.WriteLine($"{day:yyyy-MM-dd} {result.Reason}，保留原快照。");
                    continue;
                }

                var overview = await PreviewOverviewAsync(connection, transaction, job, value, token);
                var ownerText = overview is { } total ? $"{total:N2} TWD" : "缺同日子帳戶估值";
                Console.WriteLine($"{day:yyyy-MM-dd} 帳戶試算 {value.Total:N2} TWD，總覽試算 {ownerText}。沿用留存現金，待核對交割。");
            }
            return;
        }

        // Use the account's recorded cash and inventory during its market day. An overnight
        // retry uses these saved inputs, not the cash and stock list of the next day.
        if (now.TimeOfDay >= TimeSpan.FromHours(18))
            await CaptureAsync(connection, "台股", today, false, token);
        var (usSession, late) = StockReviewSync.SessionFor(now, "美股", NoClosures);
        await CaptureAsync(connection, "美股", usSession, late, token);
        await CloseUsHolidayJobsAsync(connection, token);

        var jobsToRun = await ReadJobsAsync(connection, null, null, null, token);
        foreach (var group in jobsToRun.Where(job => IsDue(job.Market, job.Date, now)).GroupBy(job => (job.Owner, job.Date)))
        {
            var estimates = new Dictionary<Guid, Outcome>();
            foreach (var job in group)
            {
                try
                {
                    estimates.Add(job.Account, await EstimateAsync(connection, null, quotes, job, token));
                }
                catch (Exception error) when (error is HttpRequestException or JsonException
                    || error is TaskCanceledException && !token.IsCancellationRequested)
                {
                    estimates.Add(job.Account, new(null, "盤後行情暫時無法取得"));
                }
            }
            await SaveDayAsync(connection, group.ToArray(), estimates, today, token);
        }
    }

    private static readonly IReadOnlySet<DateOnly> NoClosures = new HashSet<DateOnly>();

    private static bool IsUs(string market) => market == "美股";

    /// <summary>那一天收盤了沒。台股帳戶等台北 18:00，美股帳戶等美東收盤。</summary>
    internal static bool IsDue(string market, DateOnly day, DateTimeOffset instant)
    {
        if (IsUs(market))
            return day <= StockReviewSync.SessionFor(instant, market, NoClosures).Date;
        var now = TimeZoneInfo.ConvertTime(instant, Taipei);
        var today = DateOnly.FromDateTime(now.DateTime);
        return day < today || day == today && now.TimeOfDay >= TimeSpan.FromHours(18);
    }

    /// <summary>總覽在台北日期 day 要用哪一個美國交易日的美股快照：當天，休市就往前找。</summary>
    internal static DateOnly UsSessionFor(DateOnly day)
    {
        while (!MarketHolidayCalendar.IsTradingDay("us", day)) day = day.AddDays(-1);
        return day;
    }

    /// <summary>這一天的快照改變時，哪些台北日期的總覽要跟著重算：美股要連同後面的休市日。</summary>
    internal static DateOnly[] OverviewDays(DateOnly day, bool includesUs, DateOnly today)
    {
        var days = new List<DateOnly> { day };
        for (var next = day.AddDays(1); includesUs && next <= today && UsSessionFor(next) == day; next = next.AddDays(1))
            days.Add(next);
        return [.. days];
    }

    /// <summary>補登持股的日期區間可能含美股週末或假日；那些天沒有收盤，不產生快照。</summary>
    private static async Task CloseUsHolidayJobsAsync(NpgsqlConnection connection, CancellationToken token)
    {
        await using var read = new NpgsqlCommand("""
            select distinct snapshot_date from public.asset_snapshot_jobs where market = '美股' and status <> 'complete'
            """, connection);
        var closed = new List<DateOnly>();
        await using (var reader = await read.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                if (reader.GetFieldValue<DateOnly>(0) is var day && UsSessionFor(day) != day)
                    closed.Add(day);
        if (closed.Count == 0) return;
        await using var update = new NpgsqlCommand("""
            update public.asset_snapshot_jobs set status = 'complete', reason = '美股休市'
            where market = '美股' and status <> 'complete' and snapshot_date = any(@days)
            """, connection);
        update.Parameters.AddWithValue("days", closed.ToArray());
        await update.ExecuteNonQueryAsync(token);
    }

    private static async Task<decimal?> PreviewOverviewAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Job job, Estimate value, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            select case when count(a.id) = count(s.account_id) then coalesce(sum(s.total_value_twd), 0) end
            from public.asset_accounts a
            left join public.asset_account_value_snapshots s on s.account_id = a.id
                and s.snapshot_date = case when a.market = '美股' then @session else @day end
            where a.owner_id = @owner and a.id <> @account
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", job.Owner);
        command.Parameters.AddWithValue("day", job.Date);
        command.Parameters.AddWithValue("session", UsSessionFor(job.Date));
        command.Parameters.AddWithValue("account", job.Account);
        return await command.ExecuteScalarAsync(token) is decimal siblings ? siblings + value.Total : null;
    }

    /// <param name="late">下一個交易日已經開盤，持股可能含新的買賣：只補沒有紀錄的日子，不覆蓋。</param>
    private static async Task CaptureAsync(NpgsqlConnection connection, string market, DateOnly day, bool late, CancellationToken token)
    {
        await using var tx = await connection.BeginTransactionAsync(token);
        await using (var owners = new NpgsqlCommand("""
            select pg_advisory_xact_lock(hashtextextended(id::text, 0))
            from (select id from public.asset_owners order by id) ordered
            """, connection, tx))
            await owners.ExecuteNonQueryAsync(token);
        await using var command = new NpgsqlCommand("""
            insert into public.asset_snapshot_jobs (account_id, snapshot_date, revision, market, holdings, cash_native)
            select a.id, @day, statement_timestamp(), a.market, coalesce(h.holdings, '[]'::jsonb), a.cash
            from public.asset_accounts a
            left join lateral (
                select jsonb_agg(to_jsonb(p) order by p.ticker collate "C") as holdings
                from (
                    select upper(btrim(ticker)) as ticker, (array_agg(name order by id))[1] as name,
                        case when count(quantity) = count(*) then sum(quantity) end as quantity,
                        case when count(cost) = count(*) then sum(cost) end as cost
                    from public.asset_holdings
                    where account_id = a.id and nullif(btrim(ticker), '') is not null
                        and (quantity is null or quantity > 0)
                    group by upper(btrim(ticker))
                ) p
            ) h on true
            where a.market = @market
            on conflict (account_id, snapshot_date) do update
            set revision = excluded.revision, market = excluded.market, holdings = excluded.holdings,
                cash_native = excluded.cash_native, status = 'pending', reason = null
            where not @late and asset_snapshot_jobs.revision < excluded.revision
              and (asset_snapshot_jobs.market, asset_snapshot_jobs.holdings, asset_snapshot_jobs.cash_native)
                is distinct from (excluded.market, excluded.holdings, excluded.cash_native)
            """, connection, tx);
        command.Parameters.AddWithValue("day", day);
        command.Parameters.AddWithValue("market", market);
        command.Parameters.AddWithValue("late", late);
        await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    private static async Task<Job[]> ReadJobsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        DateOnly? date, string? account, CancellationToken token)
    {
        const string queued = """
            select a.id, a.owner_id, j.snapshot_date, j.revision, j.market, j.holdings, j.cash_native, s.cash_twd, j.use_saved_cash
            from public.asset_snapshot_jobs j join public.asset_accounts a on a.id = j.account_id
            left join public.asset_account_value_snapshots s on s.account_id = j.account_id and s.snapshot_date = j.snapshot_date
            where j.status <> 'complete'
            order by j.snapshot_date desc, a.id
            """;
        const string preview = """
            select a.id, a.owner_id, @day, coalesce(r.captured_at, statement_timestamp()), a.market,
                r.holdings, null::numeric, s.cash_twd, true
            from public.asset_accounts a join public.asset_owners o on o.id = a.owner_id
            left join public.asset_stock_review r on r.account_id = a.id and r.snapshot_date = @day
            left join public.asset_account_value_snapshots s on s.account_id = a.id and s.snapshot_date = @day
            where o.name = 'Frank' and a.name = @account
            """;
        await using var command = new NpgsqlCommand(date is null ? queued : preview, connection, transaction);
        if (date is { } day)
        {
            command.Parameters.AddWithValue("day", day);
            command.Parameters.AddWithValue("account", account!);
        }
        await using var reader = await command.ExecuteReaderAsync(token);
        var jobs = new List<Job>();
        while (await reader.ReadAsync(token))
            jobs.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateOnly>(2), reader.GetDateTime(3),
                reader.GetString(4), reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<Holding[]>(reader.GetString(5), Json),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6), reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                reader.GetBoolean(8)));
        return [.. jobs];
    }

    private static async Task<Outcome> EstimateAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, ClosingQuotes source, Job job, CancellationToken token)
    {
        if (job.Holdings is null || job.Holdings.Any(row => row.Quantity is null))
            return new(null, "缺當日完整持股");
        if (job.Cash is null && (!job.UseSavedCash || job.SavedCash is null))
            return new(null, "缺已核對的當日現金及交割資料");

        var usd = job.Us;
        var rate = 1m;
        var provisional = false;
        if (usd)
        {
            await using var fx = new NpgsqlCommand("""
                select r.rate, r.rate_date < @day and not exists (
                    select 1 from public.exchange_rates later
                    where later.base_currency = 'USD' and later.quote_currency = 'TWD' and later.rate_date > @day and later.rate > 0)
                from public.exchange_rates r
                where r.base_currency = 'USD' and r.quote_currency = 'TWD' and r.rate_date <= @day and r.rate > 0
                order by r.rate_date desc limit 1
                """, connection, transaction);
            fx.Parameters.AddWithValue("day", job.Date);
            await using var reader = await fx.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                return new(null, "缺當時可用匯率");
            rate = reader.GetDecimal(0);
            provisional = reader.GetBoolean(1);
        }
        var closes = job.Holdings.Length == 0 ? null : await source.ReadAsync(job.Date, usd, token);
        var cash = job.Cash is { } native ? Round(native * rate) : job.SavedCash!.Value;
        var result = Calculate(job.Holdings, closes, cash, rate);
        return result is null ? new(null, "等待完整盤後行情") : new(result, null, provisional);
    }

    internal static Estimate? Calculate(Holding[] holdings, IReadOnlyDictionary<string, decimal>? closes, decimal cash, decimal rate)
    {
        decimal totalMarket = 0;
        decimal? totalCost = 0;
        foreach (var holding in holdings)
        {
            if (holding.Quantity is not { } quantity || closes is null || !closes.TryGetValue(holding.Ticker, out var close))
                return null;
            totalMarket += Round(quantity * close);
            totalCost += holding.Cost;
        }
        var marketValue = Round(totalMarket * rate);
        var cost = totalCost is { } nativeCost ? Round(nativeCost * rate) : (decimal?)null;
        return new(marketValue + cash, marketValue, cash, cost, marketValue - cost);
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static async Task SaveDayAsync(NpgsqlConnection connection, Job[] jobs,
        IReadOnlyDictionary<Guid, Outcome> estimates, DateOnly today, CancellationToken token)
    {
        var day = jobs[0].Date;
        var owner = jobs[0].Owner;
        var days = OverviewDays(day, jobs.Any(job => job.Us), today);
        await using var tx = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("", connection, tx);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("day", day);
        command.Parameters.AddWithValue("session", UsSessionFor(day));
        command.Parameters.AddWithValue("days", days);
        command.Parameters.AddWithValue("sessions", days.Select(UsSessionFor).ToArray());
        command.Parameters.AddWithValue("accounts", jobs.Select(job => job.Account).ToArray());
        command.Parameters.AddWithValue("versions", jobs.Select(job => job.Revision).ToArray());
        command.Parameters.AddWithValue("rateReason", WaitingForRate);
        command.CommandText = "select pg_advisory_xact_lock(hashtextextended(@owner::uuid::text, 0))";
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = """
            select count(*) from public.asset_snapshot_jobs j
            join public.asset_accounts a on a.id = j.account_id
            where a.owner_id = @owner and j.snapshot_date = @day and j.status <> 'complete'
                and exists (select 1 from unnest(@accounts, @versions) as expected(account_id, revision)
                    where expected.account_id = j.account_id and expected.revision = j.revision)
            """;
        if ((long)(await command.ExecuteScalarAsync(token))! != jobs.Length)
            return;

        // 已經有總覽的日子，同一使用者的帳戶要一起更新，總覽才會一直等於子帳戶合計。
        // 還沒有總覽時各帳戶先存自己的：美股收盤比台股晚半天以上，不讓台股帳戶等它；最後到齊的那次寫總覽。
        command.CommandText = "select exists(select 1 from public.asset_value_snapshots where owner_id = @owner and snapshot_date = any(@days))";
        var published = (bool)(await command.ExecuteScalarAsync(token))!;
        var incomplete = false;
        var historicalScopeMismatch = false;
        if (published)
        {
            command.CommandText = """
                select exists(select 1 from public.asset_accounts a
                    cross join lateral (select case when a.market = '美股' then @session else @day end as day) d
                    left join public.asset_account_value_snapshots s on s.account_id = a.id and s.snapshot_date = d.day
                    left join public.asset_snapshot_jobs j on j.account_id = a.id and j.snapshot_date = d.day
                        and j.status <> 'complete' and j.reason is distinct from @rateReason
                    where a.owner_id = @owner and not (a.id = any(@accounts))
                        and (s.account_id is null or j.account_id is not null))
                """;
            incomplete = (bool)(await command.ExecuteScalarAsync(token))!;
            if (!incomplete && jobs.Any(job => job.UseSavedCash))
            {
                command.CommandText = """
                    select exists (
                        select 1 from public.asset_value_snapshots v
                        where v.owner_id = @owner and v.snapshot_date = @day and
                            abs(v.total_value_twd - (
                                select coalesce(sum(s.total_value_twd), 0) from public.asset_accounts a
                                join public.asset_account_value_snapshots s on s.account_id = a.id
                                    and s.snapshot_date = case when a.market = '美股' then @session else @day end
                                where a.owner_id = @owner
                            )) > 0.02
                    )
                    """;
                historicalScopeMismatch = (bool)(await command.ExecuteScalarAsync(token))!;
            }
        }
        var blocked = published && (incomplete || historicalScopeMismatch || estimates.Values.Any(x => x.Value is null));
        var rows = jobs.Select(job =>
        {
            var (value, reason, provisional) = estimates[job.Account];
            return new
            {
                id = job.Account, total = value?.Total, market = value?.MarketValue,
                cash = value?.Cash, cost = value?.Cost, unrealized = value?.Unrealized,
                save = value is not null && !blocked,
                reason = reason ?? (historicalScopeMismatch ? "當日總覽與子帳戶舊快照範圍待核對"
                    : blocked ? "等待總覽其他帳戶的同日估值"
                    : provisional ? WaitingForRate : null)
            };
        }).ToArray();
        command.Parameters.AddWithValue("rows", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(rows, Json));
        if (rows.Any(row => row.save))
        {
            // 金額沒變就不留新的歷程：等匯率的工作每天會重跑好幾次。
            command.CommandText = """
                update public.asset_snapshot_jobs j
                set history = history || jsonb_build_array(jsonb_build_object('revision', j.revision,
                    'superseded_at', now(), 'account', (
                        select to_jsonb(s) from public.asset_account_value_snapshots s
                        where s.account_id = j.account_id and s.snapshot_date = @day
                    ), 'overview', (
                        select jsonb_agg(to_jsonb(v) order by v.snapshot_date) from public.asset_value_snapshots v
                        where v.owner_id = @owner and v.snapshot_date = any(@days)
                    )))
                from jsonb_to_recordset(@rows) as r(id uuid, total numeric, market numeric, cash numeric, cost numeric, save boolean)
                where r.save and j.account_id = r.id and j.snapshot_date = @day and not exists (
                    select 1 from public.asset_account_value_snapshots s
                    where s.account_id = r.id and s.snapshot_date = @day
                        and (s.total_value_twd, s.market_value_twd, s.cash_twd, s.cost_twd)
                            is not distinct from (r.total, r.market, r.cash, r.cost));

                insert into public.asset_account_value_snapshots
                    (account_id, snapshot_date, total_value_twd, market_value_twd, cash_twd, cost_twd, unrealized_twd, updated_at)
                select r.id, @day, r.total, r.market, r.cash, r.cost, r.unrealized, now()
                from jsonb_to_recordset(@rows) as r(id uuid, total numeric, market numeric, cash numeric, cost numeric,
                    unrealized numeric, save boolean)
                where r.save
                on conflict (account_id, snapshot_date) do update
                set total_value_twd = excluded.total_value_twd, market_value_twd = excluded.market_value_twd,
                    cash_twd = excluded.cash_twd, cost_twd = excluded.cost_twd, unrealized_twd = excluded.unrealized_twd,
                    updated_at = excluded.updated_at;

                insert into public.asset_value_snapshots
                    (owner_id, snapshot_date, total_value_twd, market_value_twd, cash_twd, cost_twd, unrealized_twd, updated_at)
                select @owner, d.day, sum(s.total_value_twd), sum(s.market_value_twd), sum(s.cash_twd),
                    case when count(s.cost_twd) = count(*) then sum(s.cost_twd) end,
                    case when count(s.unrealized_twd) = count(*) then sum(s.unrealized_twd) end, now()
                from unnest(@days, @sessions) as d(day, session)
                cross join public.asset_accounts a
                left join public.asset_account_value_snapshots s on s.account_id = a.id
                    and s.snapshot_date = case when a.market = '美股' then d.session else d.day end
                where a.owner_id = @owner
                group by d.day
                having count(s.account_id) = count(*)
                on conflict (owner_id, snapshot_date) do update
                set total_value_twd = excluded.total_value_twd, market_value_twd = excluded.market_value_twd,
                    cash_twd = excluded.cash_twd, cost_twd = excluded.cost_twd, unrealized_twd = excluded.unrealized_twd,
                    updated_at = excluded.updated_at;
                """;
            await command.ExecuteNonQueryAsync(token);
        }

        command.CommandText = """
            update public.asset_snapshot_jobs j set status = case when r.reason is null then 'complete' else 'waiting' end,
                reason = r.reason
            from jsonb_to_recordset(@rows) as r(id uuid, reason text)
            where j.account_id = r.id and j.snapshot_date = @day
            """;
        await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    private sealed class ClosingQuotes(HttpClient http, string dataRef)
    {
        private readonly Dictionary<(DateOnly, bool), DailyQuoteSnapshot?> cache = new();

        public async Task<Dictionary<string, decimal>?> ReadAsync(DateOnly day, bool usd, CancellationToken token)
        {
            var session = day;
            var directory = usd ? "imports-us" : "imports";
            for (var lookback = 0; lookback < 8; lookback++, session = session.AddDays(-1))
            {
                if (!usd && session.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                    continue;
                if (!cache.TryGetValue((session, usd), out var snapshot))
                {
                    using var response = await http.GetAsync(
                        $"https://raw.githubusercontent.com/qwe953751/Investment/{dataRef}/{directory}/{session:yyyy-MM-dd}.json", token);
                    snapshot = response.StatusCode == HttpStatusCode.NotFound
                        ? null
                        : await response.Content.ReadFromJsonAsync<DailyQuoteSnapshot>(Json, token);
                    cache.Add((session, usd), snapshot);
                }

                if (snapshot is null || snapshot.TradingDate != session)
                    return null;
                // 美股快照的金額必須是那一天的收盤，不往前找別天代替。
                if (!snapshot.IsTradingDay && usd)
                    return null;
                if (!snapshot.IsTradingDay)
                    continue;
                return snapshot.Quotes.Where(quote => quote.ClosePrice > 0)
                    .GroupBy(quote => quote.Ticker, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Select(quote => quote.ClosePrice).Distinct().Count() == 1)
                    .ToDictionary(group => group.Key, group => group.First().ClosePrice!.Value,
                        StringComparer.OrdinalIgnoreCase);
            }
            return null;
        }
    }
}
