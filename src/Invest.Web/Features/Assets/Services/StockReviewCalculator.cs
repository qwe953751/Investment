namespace Invest.Web.Features.Assets.Services;

internal static class StockReviewCalculator
{
    internal sealed record Holding(string Ticker, string Name, decimal? Quantity, decimal? Cost = null);
    internal sealed record Day(DateOnly Date, DateTimeOffset? CapturedAt, string Reason, Holding[] Holdings, Outcome? Valuation = null, bool Simulated = false, string? Note = null);
    internal sealed record Outcome(DateOnly? NextDate, string Status, int Covered, decimal? Basket,
        decimal? Benchmark, decimal? Excess, decimal? Heat);
    internal sealed record Comparison(Day Day, DateOnly? PreviousDate, string[] Added, string[] Removed,
        string[] Adjusted, Outcome Outcome);
    internal sealed record Summary(int Days, int ComparedDays, int ChangedDays, int Added, int Removed,
        int Adjusted, int PricedDays, decimal? AverageExcess, decimal? BeatRate);
    internal sealed record Strategy(string Reason, Summary Summary);
    internal sealed record Report(Comparison[] Days, Summary Summary, Strategy[] Strategies);

    internal static Report Analyze(IEnumerable<Day> source, DateOnly start, Func<Day, Outcome> measure)
    {
        Day? previous = null;
        var result = new List<Comparison>();
        foreach (var day in source.OrderBy(row => row.Date))
        {
            if (previous?.Simulated != day.Simulated) previous = null;
            if (day.Date >= start)
            {
                var before = previous?.Holdings.ToDictionary(row => row.Ticker) ?? [];
                var after = day.Holdings.ToDictionary(row => row.Ticker);
                result.Add(new(day, previous?.Date,
                    previous is null ? [] : after.Keys.Except(before.Keys).ToArray(),
                    previous is null ? [] : before.Keys.Except(after.Keys).ToArray(),
                    after.Keys.Intersect(before.Keys)
                        .Where(ticker => after[ticker].Quantity is { } current
                            && before[ticker].Quantity is { } prior && current != prior).ToArray(), measure(day)));
            }
            previous = day;
        }
        return ReportFor([.. result.AsEnumerable().Reverse()]);
    }

    internal static Report ReportFor(Comparison[] result) =>
        new(result, Summarize(result),
            result.GroupBy(row => row.Day.Reason)
                .Select(group => new Strategy(group.Key, Summarize(group))).ToArray());

    internal static Outcome Measure(Day day, DateOnly[] calendar, Func<string, DateOnly, DateOnly,
        (decimal Start, decimal End, decimal IndexStart, decimal IndexEnd)> quotes, decimal? heat)
    {
        if (day.Valuation is { Status: "complete" } saved) return saved;
        if (day.Holdings.Length == 0) return new(null, "empty", 0, null, null, null, heat);
        if (calendar.Length == 0 || day.Date < calendar[0]) return new(null, "missing", 0, null, null, null, heat);
        if (day.Date >= calendar[^1]) return new(null, "pending", 0, null, null, null, heat);
        var index = Array.BinarySearch(calendar, day.Date);
        if (index < 0) return new(null, "unavailable", 0, null, null, null, heat);

        var next = calendar[index + 1];
        var deltas = day.Holdings.Select(row => quotes(row.Ticker, day.Date, next))
            .Where(row => row.Start > 0m && row.End > 0m && row.IndexStart > 0m && row.IndexEnd > 0m)
            .Select(row => (Basket: (row.End / row.Start - 1m) * 100m,
                Benchmark: (row.IndexEnd / row.IndexStart - 1m) * 100m)).ToArray();
        if (deltas.Length != day.Holdings.Length)
            return new(next, "missing", deltas.Length, null, null, null, heat);

        var basket = deltas.Average(row => row.Basket);
        var benchmark = deltas.Average(row => row.Benchmark);
        return new(next, "complete", deltas.Length, basket, benchmark, basket - benchmark, heat);
    }

    private static Summary Summarize(IEnumerable<Comparison> source)
    {
        var days = source.ToArray();
        var returns = days.Select(row => row.Outcome.Excess).OfType<decimal>().ToArray();
        return new(days.Length, days.Count(row => row.PreviousDate is not null),
            days.Count(row => row.Added.Length + row.Removed.Length > 0),
            days.Sum(row => row.Added.Length), days.Sum(row => row.Removed.Length),
            days.Sum(row => row.Adjusted.Length), returns.Length, returns.Length == 0 ? null : returns.Average(),
            returns.Length == 0 ? null : returns.Count(value => value > 0) * 100m / returns.Length);
    }
}
