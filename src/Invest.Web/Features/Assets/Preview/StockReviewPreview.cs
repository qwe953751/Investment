using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using static Invest.Web.Features.Assets.Services.StockReviewCalculator;
using static Invest.Web.Features.Assets.Preview.StockReviewJournal;

namespace Invest.Web.Features.Assets.Preview;

// Reads public market data and only writes the loopback preview's private journal.
internal sealed class StockReviewPreview(HttpClient client, string journalPath) : IDisposable
{
    private const string Site = "https://frank-invest.github.io";
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 300 });
    private readonly StockReviewJournal journal = new(journalPath);
    private readonly HttpClient database = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15) };

    public async Task HandleAsync(HttpContext context)
    {
        if (context.Request.Host.Host is not ("localhost" or "127.0.0.1")
            || !context.Request.HasJsonContentType() || context.Request.ContentLength > 1_000_000)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var token = context.RequestAborted;
        var request = await context.Request.ReadFromJsonAsync<Request>(token);
        if (request is { Action: "capture", Accounts: { Length: > 0 and <= 40 } accounts, At: { } captured }
            && accounts.All(ValidBatch) && accounts.Select(batch => batch.Id).Distinct().Count() == accounts.Length)
        {
            await journal.CaptureAsync(accounts, captured, token);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (request is null || request.AccountId == Guid.Empty || !Supported(request.Market))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (request is { Action: "reason", Reason: { Length: <= 120 } reason })
        {
            await journal.SetReasonAsync(request.AccountId, request.Market!, reason.Trim(), DateTimeOffset.UtcNow, token);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        if (request is { Action: "note", Date: { } noteDate, Note: { Length: <= 1000 } text })
        {
            var stored = await journal.SetNoteAsync(request.AccountId, request.Market!, noteDate,
                text.Length == 0 ? null : text, token);
            context.Response.StatusCode = stored ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
            return;
        }
        if (request is not { Action: "report", Range: 7 or 30 or 60 })
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var account = (await journal.LoadAsync(token)).GetValueOrDefault(request.AccountId);
        if (account is not null && account.Market != request.Market)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var us = request.Market == "美股";
        var today = DayOf(DateTimeOffset.UtcNow, request.Market!);
        var anchor = request.Through is { } endDate && endDate < today ? endDate : today;
        var from = DateOnly.FromDayNumber(Math.Max(0, anchor.DayNumber + 1 - request.Range));
        var recorded = account?.Days ?? [];
        var firstRecorded = recorded.Length == 0 ? today : recorded.Min(day => day.Date);
        var calendar = request.Example ? (await GetMarketAsync(us, token)).Calendar : [];
        var days = (request.Example ? recorded.Concat(ExampleDays(us, firstRecorded, calendar, request.AccountId)) : recorded)
            .Where(day => day.Date <= anchor).ToArray();
        var report = await AnalyzeDaysAsync(us, days, from, token);

        if (!request.Example && report.Days.Any(row => row.Day.Valuation is null && row.Outcome.Status == "complete"))
            await journal.KeepValuationsAsync(request.AccountId, report.Days, token);

        var baselineDate = report.Days.LastOrDefault()?.PreviousDate;
        var baseline = days.FirstOrDefault(day => day.Date < from && day.Date == baselineDate);
        await context.Response.WriteAsJsonAsync(new
        {
            report.Days, report.Summary, report.Strategies, From = from, Through = anchor, Reason = account?.Reason ?? "",
            Baseline = baseline is null ? null : new { baseline.Date, baseline.Holdings }
        }, token);
    }

    internal async Task<Report> AnalyzeDaysAsync(bool us, Day[] days, DateOnly from, CancellationToken token)
    {
        var (index, usBenchmark, calendar) = await GetMarketAsync(us, token);
        var visible = days.Where(day => day.Date >= from).ToArray();
        var linked = visible.Where(day => day.Valuation is null)
            .Select(day => (Day: day, Index: Array.BinarySearch(calendar, day.Date)))
            .Where(row => row.Index >= 0 && row.Index + 1 < calendar.Length).ToArray();

        var histories = new ConcurrentDictionary<string, (string Market, Dictionary<DateOnly, decimal> Prices)>();
        var catalog = !us && linked.Length > 0
            ? await ReadAsync($"{Site}/data/asset-catalog.json", token) : default;
        var tickerMarkets = Items(catalog, "entries").Where(row => Text(row, "ticker") is not null)
            .GroupBy(row => Text(row, "ticker")!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => Text(group.First(), "market")?.ToUpperInvariant() ?? "");
        var symbols = linked.SelectMany(row => row.Day.Holdings).Select(row => row.Ticker).Distinct();
        await Parallel.ForEachAsync(symbols,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = token }, async (ticker, cancel) =>
            {
                var history = await ReadAsync($"{Site}/data/kline/{Uri.EscapeDataString(ticker)}.json", cancel);
                var market = us ? Text(history, "market")?.ToUpperInvariant() : tickerMarkets.GetValueOrDefault(ticker);
                if (market == "US" && us || !us && market is "TWSE" or "TPEX")
                    histories[ticker] = (market, ReadPrices(history));
            });

        var indices = new Dictionary<string, Dictionary<DateOnly, decimal>> { ["US"] = usBenchmark };
        if (!us)
        {
            var months = linked.SelectMany(row => new[] { row.Day.Date, calendar[row.Index + 1] })
                .Select(date => new DateOnly(date.Year, date.Month, 1)).Distinct().ToArray();
            foreach (var market in histories.Values.Select(row => row.Market).Distinct())
            {
                var combined = new Dictionary<DateOnly, decimal>();
                foreach (var month in months)
                    foreach (var (day, value) in await ReadBenchmarkAsync(market, month, token))
                        combined[day] = value;
                indices[market] = combined;
            }
        }

        var heat = new ConcurrentDictionary<DateOnly, decimal>();
        if (us)
        {
            await Parallel.ForEachAsync(visible.Where(day => day.Valuation is null && Array.BinarySearch(calendar, day.Date) >= 0),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (day, cancel) =>
                {
                    var overview = await ReadAsync($"{Site}/data/market-overview-us-{day.Date:yyyy-MM-dd}.json", cancel);
                    if (Date(Text(overview, "asOf")) == day.Date && Number(Property(overview, "heatScore")) is { } score)
                        heat[day.Date] = score;
                });
        }
        else
        {
            foreach (var row in Items(index, "marketHeatHistory"))
                if (Date(Text(row, "tradingDate")) is { } date && Number(Property(row, "score")) is { } score)
                    heat[date] = score;
        }

        return Analyze(days, from, day => Measure(day, calendar, (ticker, start, end) =>
        {
            if (!histories.TryGetValue(ticker, out var stock) || !indices.TryGetValue(stock.Market, out var benchmark)) return default;
            return (stock.Prices.GetValueOrDefault(start), stock.Prices.GetValueOrDefault(end),
                benchmark.GetValueOrDefault(start), benchmark.GetValueOrDefault(end));
        }, heat.TryGetValue(day.Date, out var score) ? score : null));
    }

    private async Task<(JsonElement Index, Dictionary<DateOnly, decimal> Benchmark, DateOnly[] Calendar)> GetMarketAsync(
        bool us, CancellationToken token)
    {
        var index = await ReadAsync(us ? $"{Site}/data/kline/%5EGSPC.json" : $"{Site}/manifest.json", token);
        var usBenchmark = us ? ReadPrices(index) : [];
        var calendar = (us ? usBenchmark.Keys.AsEnumerable()
            : Items(index, "dates").Select(value => Date(value.GetString())).OfType<DateOnly>())
            .Distinct().Order().ToArray();
        return (index, usBenchmark, calendar);
    }

    private static bool Supported(string? market) => market is "台股" or "美股";

    private static bool ValidBatch(Batch batch) => batch is not null && batch.Id != Guid.Empty
        && Supported(batch.Market) && batch.LegacyReason is null or { Length: <= 120 }
        && batch.Holdings is { Length: <= 1000 } && batch.Holdings.All(ValidHolding)
        && (batch.Legacy is null || batch.Legacy is { Length: <= 1000 }
            && batch.Legacy.All(day => day is not null && day.Reason is { Length: <= 120 }
                && day.Holdings is { Length: <= 1000 } && day.Holdings.All(ValidHolding)));

    private static bool ValidHolding(Holding row) => row is not null && row.Name is { Length: <= 200 }
        && row.Ticker is { Length: > 0 and <= 16 } && row.Ticker.Any(char.IsAsciiLetterOrDigit)
        && row.Ticker.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');

    internal static Day[] ExampleDays(bool us, DateOnly firstRecorded, DateOnly[] calendar, Guid accountId)
    {
        var stocks = us
            ? new Holding[] { new("AAPL", "Apple", 10), new("NVDA", "NVIDIA", 8), new("AMZN", "Amazon", 6),
                new("MSFT", "Microsoft", 5), new("GOOGL", "Alphabet", 7), new("META", "Meta", 4) }
            : [new("2330", "台積電", 1000), new("6488", "環球晶", 500), new("2454", "聯發科", 1000),
                new("2317", "鴻海", 2000), new("2308", "台達電", 600), new("0050", "元大台灣50", 1200)];
        var positions = stocks.Take(4).ToList();
        var phase = accountId.ToByteArray()[0] % stocks.Length;
        var result = new List<Day>(30);
        var start = firstRecorded.AddDays(-30);
        var session = 0;
        for (var date = start; date < firstRecorded; date = date.AddDays(1))
        {
            var canTrade = calendar.Length == 0 || date < calendar[0] || date > calendar[^1]
                ? date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
                : Array.BinarySearch(calendar, date) >= 0;
            if (canTrade)
            {
                session++;
                if ((session + phase) % 4 != 0)
                {
                    var vacant = stocks.Where(holding => positions.All(current => current.Ticker != holding.Ticker)).ToArray();
                    positions[(session + phase) % positions.Count] = vacant[(session + phase) % vacant.Length];
                }
                if (session % 2 == 0)
                {
                    var index = (session + 1) % positions.Count;
                    var holding = positions[index];
                    positions[index] = holding with { Quantity = holding.Quantity + (us ? 2 : 100) };
                }
            }
            result.Add(new(date, null, session < 11 ? "營收與價格型態" : "價格型態",
                [.. positions.OrderBy(holding => holding.Ticker, StringComparer.Ordinal)], Simulated: true));
        }
        return [.. result];
    }

    internal static bool DailyReadDue(Account account, DateTimeOffset now)
    {
        var local = LocalTime(now, account.Market);
        var day = DateOnly.FromDateTime(local.DateTime);
        var cutoff = local.Hour >= 23 ? 23 : 18;
        return local.Hour >= cutoff && !account.Days.Any(entry => entry.Date == day
            && entry.CapturedAt is { } at && LocalTime(at, account.Market).Hour >= cutoff);
    }

    public async Task RunDailyAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    var registered = (await journal.LoadAsync(token))
                        .Where(entry => DailyReadDue(entry.Value, now)).ToDictionary();
                    if (registered.Count == 0) continue;
                    var batch = await ReadOfficialHoldingsAsync(registered, token);
                    if (batch is not null) await journal.CaptureAsync(batch, now, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    // Avoid logging account data, connection URLs or keys.
                    Console.Error.WriteLine($"每日持倉讀取暫未完成（{error.GetType().Name}），下一輪會重試。");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<Batch[]?> ReadOfficialHoldingsAsync(Dictionary<Guid, Account> accounts, CancellationToken token)
    {
        var manifest = await ReadAsync($"{Site}/manifest.json", token);
        var settings = Property(manifest, "supabase");
        if (!Uri.TryCreate(Text(settings, "url"), UriKind.Absolute, out var host) || host.Scheme != Uri.UriSchemeHttps
            || !host.Host.EndsWith(".supabase.co", StringComparison.Ordinal) || !string.IsNullOrEmpty(host.UserInfo)
            || !host.IsDefaultPort || Text(settings, "anonKey") is not { Length: > 0 } key) return null;

        var ids = string.Join(",", accounts.Keys);
        var grouped = accounts.Keys.ToDictionary(id => id, _ => new List<Holding>());
        using (var check = new HttpRequestMessage(HttpMethod.Get,
            new Uri(host, $"/rest/v1/asset_accounts?select=id,market&id=in.({ids})")))
        {
            check.Headers.Add("apikey", key);
            using var response = await database.SendAsync(check, token);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var found = document.RootElement.EnumerateArray()
                .Where(row => Guid.TryParse(Text(row, "id"), out var id) && accounts.TryGetValue(id, out var account)
                    && Text(row, "market") == account.Market).Select(row => Guid.Parse(Text(row, "id")!)).ToHashSet();
            foreach (var id in accounts.Keys.Where(id => !found.Contains(id))) grouped.Remove(id);
            if (grouped.Count == 0) return [];
        }

        ids = string.Join(",", grouped.Keys);
        for (var offset = 0; ; offset += 1000)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(host, $"/rest/v1/asset_holdings?select=account_id,ticker,name,quantity,cost&account_id=in.({ids})&order=id.asc"));
            request.Headers.Add("apikey", key);
            request.Headers.TryAddWithoutValidation("Range", $"{offset}-{offset + 999}");
            using var response = await database.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var row in document.RootElement.EnumerateArray())
            {
                if (!Guid.TryParse(Text(row, "account_id"), out var id) || !grouped.TryGetValue(id, out var list)) return null;
                var ticker = Text(row, "ticker")?.Trim().ToUpperInvariant() ?? "";
                var position = new Holding(ticker, Text(row, "name") ?? ticker, Number(Property(row, "quantity")), Number(Property(row, "cost")));
                if (ValidHolding(position)) list.Add(position);
            }
            if (document.RootElement.GetArrayLength() < 1000) break;
        }
        return [.. grouped.Select(pair => new Batch(pair.Key, accounts[pair.Key].Market, [.. pair.Value]))];
    }

    private async Task<Dictionary<DateOnly, decimal>> ReadBenchmarkAsync(string market, DateOnly month,
        CancellationToken cancellation)
    {
        var twse = market == "TWSE";
        var url = twse
            ? $"https://www.twse.com.tw/rwd/zh/TAIEX/MFI94U?date={month:yyyyMMdd}&response=json"
            : $"https://www.tpex.org.tw/www/zh-tw/indexInfo/ROE?date={month:yyyy/MM/dd}&response=json";
        var root = await ReadAsync(url, cancellation);
        var table = twse ? root : Items(root, "tables").FirstOrDefault();
        var expectedColumn = twse ? 1 : 2;
        var columns = Items(table, "fields").ToArray();
        if (columns.Length <= expectedColumn
            || !(columns[expectedColumn].GetString()?.Contains("報酬指數", StringComparison.Ordinal) ?? false))
            return [];

        var result = new Dictionary<DateOnly, decimal>();
        foreach (var row in Items(table, "data"))
        {
            if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > expectedColumn
                && RocDate(row[0].GetString()) is { } day && day.Year == month.Year && day.Month == month.Month
                && Number(row[expectedColumn]) is > 0m and { } value)
                result[day] = value;
        }
        return result;
    }

    private async Task<JsonElement> ReadAsync(string url, CancellationToken cancellation)
    {
        if (cache.TryGetValue(url, out JsonElement cached)) return cached;
        try
        {
            using var response = await client.GetAsync(url, cancellation);
            if (!response.IsSuccessStatusCode) return default;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
            var element = document.RootElement.Clone();
            cache.Set(url, element, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
            return element;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return default;
        }
    }

    private static Dictionary<DateOnly, decimal> ReadPrices(JsonElement root)
    {
        var values = new Dictionary<DateOnly, decimal>();
        var fields = Items(root, "fields").Select(field => field.GetString()).ToList();
        var dateIndex = fields.IndexOf("date");
        var closeIndex = fields.IndexOf("close");
        if (dateIndex >= 0 && closeIndex >= 0)
        {
            foreach (var row in Items(root, "daily"))
                if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() > Math.Max(dateIndex, closeIndex)
                    && Date(row[dateIndex].GetString()) is { } date && Number(row[closeIndex]) is > 0m and { } close)
                    values[date] = close;
        }
        else
        {
            foreach (var row in Items(root, "bars"))
                if (Date(Text(row, "date")) is { } date && Number(Property(row, "close")) is > 0m and { } close)
                    values[date] = close;
        }
        return values;
    }

    private static JsonElement Property(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement row, string key) =>
        Property(row, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static IEnumerable<JsonElement> Items(JsonElement row, string key) =>
        Property(row, key) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];
    private static decimal? Number(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) => number,
        _ => null
    };
    private static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
    private static DateOnly? RocDate(string? value)
    {
        var digits = value?.Replace("/", "", StringComparison.Ordinal).Trim();
        return digits is { Length: 7 } && int.TryParse(digits[..3], out var year)
            ? Date($"{year + 1911:0000}-{digits[3..5]}-{digits[5..7]}") : null;
    }

    public void Dispose()
    {
        journal.Dispose();
        database.Dispose();
        cache.Dispose();
    }

    private sealed record Request(string Action, Guid AccountId, string? Market, int Range, bool Example,
        string? Reason, DateTimeOffset? At, Batch[]? Accounts, DateOnly? Through, DateOnly? Date, string? Note);
}
