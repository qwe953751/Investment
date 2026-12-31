using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Invest.Web.Infrastructure.Database;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.MarketData.UsStocks;
using Npgsql;
using NpgsqlTypes;
using static Invest.Web.Features.Assets.Services.StockReviewCalculator;

namespace Invest.Web.Infrastructure.Assets;

internal static class AssetSnapshotSync
{
    private static readonly TimeZoneInfo Taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record Job(Guid Account, Guid Owner, DateOnly Date, DateTime Revision,
        string Market, Holding[]? Holdings, decimal? Cash, decimal? SavedCash, bool UseSavedCash);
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

        // Use the account's recorded cash and inventory during this Taipei day. An overnight
        // retry uses these saved inputs, not the cash and stock list of the next day.
        if (now.TimeOfDay >= TimeSpan.FromHours(18))
            await CaptureTodayAsync(connection, today, token);

        var jobsToRun = await ReadJobsAsync(connection, null, null, null, token);
        foreach (var group in jobsToRun.GroupBy(job => (job.Owner, job.Date)))
        {
            if (group.Key.Date > today || (group.Key.Date == today && now.TimeOfDay < TimeSpan.FromHours(18)))
                continue;
            var estimates = new Dictionary<Guid, (Estimate? Value, string? Reason)>();
            foreach (var job in group)
            {
                try
                {
                    estimates.Add(job.Account, await EstimateAsync(connection, null, quotes, job, token));
                }
                catch (Exception error) when (error is HttpRequestException or JsonException
                    || error is TaskCanceledException && !token.IsCancellationRequested)
                {
                    estimates.Add(job.Account, (null, "盤後行情暫時無法取得"));
                }
            }
            await SaveDayAsync(connection, group.ToArray(), estimates, token);
        }
    }

    private static async Task<decimal?> PreviewOverviewAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Job job, Estimate value, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            select case when count(a.id) = count(s.account_id) then coalesce(sum(s.total_value_twd), 0) end
            from public.asset_accounts a
            left join public.asset_account_value_snapshots s on s.account_id = a.id and s.snapshot_date = @day
            where a.owner_id = @owner and a.id <> @account
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", job.Owner);
        command.Parameters.AddWithValue("day", job.Date);
        command.Parameters.AddWithValue("account", job.Account);
        return await command.ExecuteScalarAsync(token) is decimal siblings ? siblings + value.Total : null;
    }

    private static async Task CaptureTodayAsync(NpgsqlConnection connection, DateOnly day, CancellationToken token)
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
            on conflict (account_id, snapshot_date) do update
            set revision = excluded.revision, market = excluded.market, holdings = excluded.holdings,
                cash_native = excluded.cash_native, status = 'pending', reason = null
            where asset_snapshot_jobs.revision < excluded.revision
              and (asset_snapshot_jobs.market, asset_snapshot_jobs.holdings, asset_snapshot_jobs.cash_native)
                is distinct from (excluded.market, excluded.holdings, excluded.cash_native)
            """, connection, tx);
        command.Parameters.AddWithValue("day", day);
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

    private static async Task<(Estimate? Value, string? Reason)> EstimateAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, ClosingQuotes source, Job job, CancellationToken token)
    {
        if (job.Holdings is null || job.Holdings.Any(row => row.Quantity is null))
            return (null, "缺當日完整持股");
        if (job.Cash is null && (!job.UseSavedCash || job.SavedCash is null))
            return (null, "缺已核對的當日現金及交割資料");

        var usd = job.Market == "美股";
        var rate = 1m;
        if (usd)
        {
            await using var fx = new NpgsqlCommand("""
                select rate from public.exchange_rates
                where base_currency = 'USD' and quote_currency = 'TWD' and rate_date <= @day and rate > 0
                order by rate_date desc limit 1
                """, connection, transaction);
            fx.Parameters.AddWithValue("day", job.Date);
            if (await fx.ExecuteScalarAsync(token) is not decimal found)
                return (null, "缺當時可用匯率");
            rate = found;
        }
        var closes = job.Holdings.Length == 0 ? null : await source.ReadAsync(job.Date, usd, token);
        var cash = job.Cash is { } native ? Round(native * rate) : job.SavedCash!.Value;
        var result = Calculate(job.Holdings, closes, cash, rate);
        return result is null ? (null, "等待完整盤後行情") : (result, null);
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
        IReadOnlyDictionary<Guid, (Estimate? Value, string? Reason)> estimates, CancellationToken token)
    {
        var day = jobs[0].Date;
        var owner = jobs[0].Owner;
        await using var tx = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("", connection, tx);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("day", day);
        command.Parameters.AddWithValue("accounts", jobs.Select(job => job.Account).ToArray());
        command.Parameters.AddWithValue("versions", jobs.Select(job => job.Revision).ToArray());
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

        command.CommandText = """
            select exists(select 1 from public.asset_accounts a
                left join public.asset_account_value_snapshots s on s.account_id = a.id and s.snapshot_date = @day
                left join public.asset_snapshot_jobs j on j.account_id = a.id and j.snapshot_date = @day and j.status <> 'complete'
                where a.owner_id = @owner and not (a.id = any(@accounts))
                    and (s.account_id is null or j.account_id is not null))
            """;
        var incomplete = (bool)(await command.ExecuteScalarAsync(token))!;
        var historicalScopeMismatch = false;
        if (!incomplete && jobs.Any(job => job.UseSavedCash))
        {
            command.CommandText = """
                select not exists (
                    select 1 from public.asset_value_snapshots v
                    where v.owner_id = @owner and v.snapshot_date = @day and
                        abs(v.total_value_twd - (
                            select sum(s.total_value_twd) from public.asset_accounts a
                            join public.asset_account_value_snapshots s on s.account_id = a.id and s.snapshot_date = @day
                            where a.owner_id = @owner
                        )) <= 0.02
                )
                """;
            historicalScopeMismatch = (bool)(await command.ExecuteScalarAsync(token))!;
        }
        var ready = !incomplete && !historicalScopeMismatch && estimates.Values.All(x => x.Value is not null);
        var rows = jobs.Select(job =>
        {
            var (value, reason) = estimates[job.Account];
            return new
            {
                id = job.Account, total = value?.Total, market = value?.MarketValue,
                cash = value?.Cash, cost = value?.Cost, unrealized = value?.Unrealized,
                reason = ready ? null : reason ?? (historicalScopeMismatch
                    ? "當日總覽與子帳戶舊快照範圍待核對" : "等待總覽其他帳戶的同日估值")
            };
        });
        command.Parameters.AddWithValue("rows", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(rows, Json));
        if (ready)
        {
            command.CommandText = """
                update public.asset_snapshot_jobs j
                set history = history || jsonb_build_array(jsonb_build_object('revision', j.revision,
                    'superseded_at', now(), 'account', (
                        select to_jsonb(s) from public.asset_account_value_snapshots s
                        where s.account_id = j.account_id and s.snapshot_date = @day
                    ), 'overview', (
                        select to_jsonb(v) from public.asset_value_snapshots v
                        where v.owner_id = @owner and v.snapshot_date = @day
                    )))
                where j.account_id = any(@accounts) and j.snapshot_date = @day;

                insert into public.asset_account_value_snapshots
                    (account_id, snapshot_date, total_value_twd, market_value_twd, cash_twd, cost_twd, unrealized_twd, updated_at)
                select r.id, @day, r.total, r.market, r.cash, r.cost, r.unrealized, now()
                from jsonb_to_recordset(@rows) as r(id uuid, total numeric, market numeric, cash numeric, cost numeric, unrealized numeric)
                on conflict (account_id, snapshot_date) do update
                set total_value_twd = excluded.total_value_twd, market_value_twd = excluded.market_value_twd,
                    cash_twd = excluded.cash_twd, cost_twd = excluded.cost_twd, unrealized_twd = excluded.unrealized_twd,
                    updated_at = excluded.updated_at;

                insert into public.asset_value_snapshots
                    (owner_id, snapshot_date, total_value_twd, market_value_twd, cash_twd, cost_twd, unrealized_twd, updated_at)
                select @owner, @day, sum(s.total_value_twd), sum(s.market_value_twd), sum(s.cash_twd),
                    case when count(s.cost_twd) = count(*) then sum(s.cost_twd) end,
                    case when count(s.unrealized_twd) = count(*) then sum(s.unrealized_twd) end, now()
                from public.asset_accounts a join public.asset_account_value_snapshots s on s.account_id = a.id
                where a.owner_id = @owner and s.snapshot_date = @day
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
            var session = usd ? UsMarketCalendar.ExpectedLatestTradingDate(
                new DateTimeOffset(day.ToDateTime(new TimeOnly(23, 59)), TimeSpan.FromHours(8))) : day;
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
