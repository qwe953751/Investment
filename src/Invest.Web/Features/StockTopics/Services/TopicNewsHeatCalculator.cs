using Invest.Web.Features.StockTopics.Models;
using Invest.Web.Infrastructure.MarketData;

namespace Invest.Web.Features.StockTopics.Services;

/// <summary>用盤前已知的公司公告，計算相對於族群自身前 20 個交易日的公告熱度。</summary>
public static class TopicNewsHeatCalculator
{
    public const int BaselineDays = 20;
    private static readonly decimal[] Decay = [1m, 0.5m, 0.25m];
    private static readonly TimeOnly MarketOpen = new(9, 0);

    public static int RequiredTradingDays => BaselineDays + Decay.Length + 1;

    public sealed record Contribution(MaterialEvent Event, DateOnly EffectiveDate, decimal Points);
    public sealed record TopicNews(decimal Score, IReadOnlyList<string> Tickers);
    public sealed record Result(
        IReadOnlyDictionary<string, TopicNews> Topics,
        IReadOnlyDictionary<string, Contribution> Contributions);

    public static decimal EventPoints(string type) => type switch
    {
        "財報" => 40m,
        "法說會" or "澄清" => 30m,
        _ => 0m
    };

    public static IReadOnlyList<DateOnly> MissingAnnouncementDates(
        IReadOnlyList<MaterialEvent> events,
        IReadOnlyList<DateOnly> tradingDates,
        IReadOnlySet<DateOnly>? confirmedEmptyDates = null)
    {
        if (tradingDates.Count < RequiredTradingDays)
        {
            return [];
        }

        var covered = events.Select(item => item.AnnouncedOn).ToHashSet();
        if (confirmedEmptyDates is not null)
        {
            covered.UnionWith(confirmedEmptyDates);
        }
        var first = tradingDates[^RequiredTradingDays];
        return Enumerable.Range(first.DayNumber, tradingDates[^1].DayNumber - first.DayNumber + 1)
            .Select(DateOnly.FromDayNumber).Where(day => !covered.Contains(day)).ToArray();
    }

    public static Result? Calculate(
        IReadOnlyList<MaterialEvent> events,
        TopicMapping mapping,
        IReadOnlyList<DateOnly> tradingDates,
        IReadOnlySet<string> eligibleTickers,
        IReadOnlySet<DateOnly>? confirmedEmptyDates = null)
    {
        // First day supplies the after-open announcements feeding the first decay window.
        if (tradingDates.Count < RequiredTradingDays
            || MissingAnnouncementDates(events, tradingDates, confirmedEmptyDates).Count > 0)
        {
            return null;
        }
        var days = tradingDates.TakeLast(RequiredTradingDays).ToArray();

        var byDay = days.Select(_ => new Dictionary<string, Contribution>(StringComparer.Ordinal)).ToArray();
        foreach (var item in events
            .Where(item => item.AnnouncedOn >= days[0] && item.AnnouncedOn <= days[^1]
                && eligibleTickers.Contains(item.Ticker))
            .OrderByDescending(item => item.AnnouncedOn)
            .ThenByDescending(item => item.AnnouncedTime)
            .ThenBy(item => item.Subject, StringComparer.Ordinal))
        {
            var points = EventPoints(CatalystClassifier.Classify(item.Subject).Type);
            if (points <= 0m)
            {
                continue;
            }

            var index = Array.BinarySearch(days, item.AnnouncedOn);
            // Unknown publication times conservatively enter at the following open.
            index = index < 0 ? ~index : index + (item.AnnouncedTime is { } time && time < MarketOpen ? 0 : 1);
            if (index >= days.Length)
            {
                continue;
            }

            var daily = byDay[index];
            if (!daily.TryGetValue(item.Ticker, out var existing) || points > existing.Points)
            {
                daily[item.Ticker] = new Contribution(item, days[index], points);
            }
        }

        var windows = new List<Dictionary<string, Contribution>>();
        for (var i = Decay.Length; i < days.Length; i++)
        {
            var window = new Dictionary<string, Contribution>(StringComparer.Ordinal);
            for (var age = 0; age < Decay.Length; age++)
            {
                foreach (var (ticker, contribution) in byDay[i - age])
                {
                    var points = contribution.Points * Decay[age];
                    if (!window.TryGetValue(ticker, out var existing) || points > existing.Points)
                    {
                        window[ticker] = contribution with { Points = points };
                    }
                }
            }
            windows.Add(window);
        }

        var current = windows[^1];
        var topics = new Dictionary<string, TopicNews>(StringComparer.Ordinal);
        var contributions = new Dictionary<string, Contribution>(StringComparer.Ordinal);
        foreach (var (id, members) in TopicMembership.Resolve(mapping))
        {
            if (!members.Overlaps(eligibleTickers))
            {
                continue;
            }

            var contributors = members.Where(current.ContainsKey)
                .OrderByDescending(ticker => current[ticker].Points)
                .ThenBy(ticker => ticker, StringComparer.Ordinal).ToArray();
            var raw = contributors.Sum(ticker => current[ticker].Points);
            var score = 0m;
            if (raw > 0m)
            {
                var baseline = windows.Take(BaselineDays)
                    .Select(window => members.Sum(ticker => window.GetValueOrDefault(ticker)?.Points ?? 0m));
                var midpoint = baseline.Sum(value => value < raw ? 1m : value == raw ? 0.5m : 0m);
                score = Math.Clamp(100m * midpoint / BaselineDays, 1m, contributors.Length == 1 ? 49m : 100m);
            }

            topics[id] = new TopicNews(score, contributors);
            foreach (var ticker in contributors)
            {
                contributions.TryAdd(ticker, current[ticker]);
            }
        }

        return new Result(topics, contributions);
    }
}
