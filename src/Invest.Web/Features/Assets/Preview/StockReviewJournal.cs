using System.Text.Json;
using static Invest.Web.Features.Assets.Services.StockReviewCalculator;

namespace Invest.Web.Features.Assets.Preview;

internal sealed class StockReviewJournal(string path) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Dictionary<Guid, Account>? saved;

    internal sealed record Account(string Market, string Reason, Day[] Days);
    internal sealed record Batch(Guid Id, string Market, Holding[] Holdings, Day[]? Legacy = null, string? LegacyReason = null);

    internal static DateTimeOffset LocalTime(DateTimeOffset instant, string market) =>
        TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(
            market == "美股" ? "America/New_York" : "Asia/Taipei"));

    internal static DateOnly DayOf(DateTimeOffset instant, string market) => DateOnly.FromDateTime(LocalTime(instant, market).DateTime);

    internal Task<Dictionary<Guid, Account>> LoadAsync(CancellationToken token) =>
        UseAsync(state => new(state), token, persist: false);

    internal Task CaptureAsync(IEnumerable<Batch> batches, DateTimeOffset at, CancellationToken token) =>
        UseAsync(state =>
        {
            foreach (var batch in batches)
            {
                var account = state.GetValueOrDefault(batch.Id) ?? new(batch.Market, batch.LegacyReason ?? "", []);
                if (account.Market != batch.Market) continue;

                var days = account.Days.ToDictionary(day => day.Date);
                var date = DayOf(at, batch.Market);
                foreach (var legacy in batch.Legacy ?? [])
                {
                    if (!legacy.Simulated && legacy.Date <= date)
                        days.TryAdd(legacy.Date, legacy with { CapturedAt = null, Holdings = Normalize(legacy.Holdings) });
                }

                if (!days.TryGetValue(date, out var before) || before.CapturedAt is null || before.CapturedAt <= at)
                {
                    var holdings = Normalize(batch.Holdings);
                    days[date] = new(date, at, account.Reason, holdings,
                        before is not null && before.Holdings.SequenceEqual(holdings) ? before.Valuation : null, Note: before?.Note);
                }
                state[batch.Id] = account with { Days = [.. days.Values.OrderByDescending(day => day.Date)] };
            }
            return state;
        }, token);

    internal Task SetReasonAsync(Guid id, string market, string reason, DateTimeOffset at, CancellationToken token) =>
        UseAsync(state =>
        {
            var account = state.GetValueOrDefault(id) ?? new(market, "", []);
            if (account.Market != market) return state;
            var today = DayOf(at, market);
            state[id] = account with { Reason = reason,
                Days = [.. account.Days.Select(day => day.Date == today ? day with { Reason = reason } : day)] };
            return state;
        }, token);

    internal async Task<bool> SetNoteAsync(Guid id, string market, DateOnly date, string? note, CancellationToken token)
    {
        var found = false;
        await UseAsync(state =>
        {
            if (!state.TryGetValue(id, out var account) || account.Market != market
                || !account.Days.Any(day => day.Date == date && !day.Simulated)) return state;

            found = true;
            state[id] = account with
            {
                Days = [.. account.Days.Select(day => day.Date == date ? day with { Note = note } : day)]
            };
            return state;
        }, token);
        return found;
    }

    internal Task KeepValuationsAsync(Guid id, Comparison[] compared, CancellationToken token) =>
        UseAsync(state =>
        {
            if (!state.TryGetValue(id, out var account)) return state;
            var valuations = compared.Where(row => row.Day.Valuation is null && row.Outcome.Status == "complete")
                .ToDictionary(row => row.Day.Date);
            state[id] = account with
            {
                Days = [.. account.Days.Select(day => day.Valuation is null
                    && valuations.TryGetValue(day.Date, out var row) && day.Holdings.SequenceEqual(row.Day.Holdings)
                    ? day with { Valuation = row.Outcome } : day)]
            };
            return state;
        }, token);

    private async Task<Dictionary<Guid, Account>> UseAsync(Func<Dictionary<Guid, Account>, Dictionary<Guid, Account>> update,
        CancellationToken token, bool persist = true)
    {
        await gate.WaitAsync(token);
        try
        {
            if (saved is null)
            {
                if (File.Exists(path))
                {
                    await using var stream = File.OpenRead(path);
                    saved = await JsonSerializer.DeserializeAsync<Dictionary<Guid, Account>>(stream, Json, token)
                        ?? throw new InvalidDataException("Invalid stock review journal.");
                }
                else saved = [];
            }
            var next = update(new(saved));
            if (!persist || (next.Count == saved.Count && next.All(pair =>
                ReferenceEquals(pair.Value, saved.GetValueOrDefault(pair.Key))))) return next;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, next, Json, token);
            File.Move(temporary, path, overwrite: true);
            saved = next;
            return next;
        }
        finally { gate.Release(); }
    }

    internal static Holding[] Normalize(IEnumerable<Holding> holdings) => holdings
        .Where(row => row.Quantity is null or > 0m)
        .GroupBy(row => row.Ticker, StringComparer.Ordinal)
        .Select(group =>
        {
            var row = group.First();
            return row with
            {
                Quantity = group.All(item => item.Quantity.HasValue) ? group.Sum(item => item.Quantity) : null,
                Cost = group.All(item => item.Cost.HasValue) ? group.Sum(item => item.Cost) : null
            };
        })
        .OrderBy(row => row.Ticker, StringComparer.Ordinal)
        .ToArray();

    public void Dispose() => gate.Dispose();
}
