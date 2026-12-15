using Invest.Web.Features.Assets.Preview;
using static Invest.Web.Features.Assets.Services.StockReviewCalculator;
using static Invest.Web.Features.Assets.Preview.StockReviewJournal;

namespace Invest.Web.Tests;

public sealed class StockReviewCalculatorTests
{
    private static readonly DateOnly Friday = new(2026, 12, 11);
    private static readonly DateOnly Monday = new(2026, 12, 14);
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly[] Calendar = [Friday, Monday, Tuesday];
    private static readonly Holding Tsmc = new("2330", "台積電", 1000);
    private static readonly Holding Gwc = new("6488", "環球晶", 100);

    [Fact]
    public void TreatsEachStockEquallyAndUsesTheNextExchangeSession()
    {
        var outcome = Measure(Positions(Friday, Tsmc, Gwc), Calendar, (ticker, _, _) =>
            ticker == "2330" ? (100m, 110m, 100m, 102m) : (200m, 204m, 100m, 104m), 7m);

        Assert.Equal("complete", outcome.Status);
        Assert.Equal(Monday, outcome.NextDate);
        Assert.Equal(6m, outcome.Basket);
        Assert.Equal(3m, outcome.Benchmark);
        Assert.Equal(3m, outcome.Excess);
    }

    [Fact]
    public void ReportsObservedAddsRemovesAndShareChangesUsingPreviousSavedDay()
    {
        var data = new[] { Positions(Friday, Tsmc, Gwc), Positions(Monday, Tsmc with { Quantity = 2100 }, new Holding("2317", "鴻海", 20)),
            Positions(Tuesday, Tsmc with { Quantity = 2100 }) };
        var report = Analyze(data, Monday, day => Measure(day, Calendar, (_, _, _) => (100, 103, 100, 102), null));

        Assert.Equal(2, report.Summary.Days);
        Assert.Equal(2, report.Summary.ChangedDays);
        Assert.Equal(1, report.Summary.Added);
        Assert.Equal(2, report.Summary.Removed);
        Assert.Equal(1, report.Summary.Adjusted);
        Assert.Equal(1, report.Summary.PricedDays);
        Assert.Equal(1m, report.Summary.AverageExcess);
        Assert.Equal("pending", report.Days[0].Outcome.Status);
        Assert.Equal(Friday, report.Days[1].PreviousDate);
        Assert.Equal(new[] { "2317" }, report.Days[1].Added);
        Assert.Equal(new[] { "6488" }, report.Days[1].Removed);
    }

    [Fact]
    public void PartialOrMissingMarketDataDoesNotEnterPortfolioAverage()
    {
        var data = new[] { Positions(Friday, Tsmc, Gwc), Positions(Friday.AddDays(1), Gwc), Positions(Monday) };
        var report = Analyze(data, Friday, day => Measure(day, Calendar, (ticker, _, _) =>
            ticker == "2330" ? (100, 105, 100, 102) : default, null));

        Assert.Equal(0, report.Summary.PricedDays);
        Assert.Null(report.Summary.AverageExcess);
        Assert.Equal(1, report.Days[2].Outcome.Covered);
        Assert.Equal("missing", report.Days[2].Outcome.Status);
        Assert.Equal("unavailable", report.Days[1].Outcome.Status);
        Assert.Equal("empty", report.Days[0].Outcome.Status);
        Assert.Empty(report.Days[2].Added);
    }

    [Fact]
    public async Task JournalStaysIsolatedAndPersistsTheLastFullSnapshotForEachAccountDay()
    {
        var directory = Directory.CreateTempSubdirectory("invest-stock-review-");
        try
        {
            var path = Path.Combine(directory.FullName, "holdings.json");
            var operation = Guid.NewGuid();
            var savings = Guid.NewGuid();
            var first = DateTimeOffset.Parse("2026-12-11T09:05:00Z");
            var last = first.AddHours(2);
            using (var journal = new StockReviewJournal(path))
            {
                await journal.CaptureAsync([new(operation, "台股", [Tsmc, Gwc]), new(savings, "台股", [Gwc])], first, default);
                Assert.True(await journal.SetNoteAsync(operation, "台股", Friday, "  換股觀察\n\n  第二行  \n", default));
                Assert.False(await journal.SetNoteAsync(operation, "台股", Monday, "沒有快照", default));
                await journal.CaptureAsync([new(operation, "台股", [Tsmc with { Quantity = 2000 }])], last, default);
                await journal.CaptureAsync([new(operation, "台股", [Gwc])], first, default);
                await journal.SetReasonAsync(operation, "台股", "技術", last, default);
                await journal.CaptureAsync([new(operation, "台股", [Gwc])], last.AddDays(3), default);
            }

            using var reloaded = new StockReviewJournal(path);
            var accounts = await reloaded.LoadAsync(default);
            Assert.Equal(2, accounts[operation].Days.Length);
            Assert.Single(accounts[savings].Days);
            Assert.Equal("技術", accounts[operation].Days[0].Reason);
            Assert.Null(accounts[operation].Days[0].Note);
            Assert.Null(accounts[savings].Days[0].Note);
            Assert.Equal("  換股觀察\n\n  第二行  \n", accounts[operation].Days[1].Note);
            Assert.True(await reloaded.SetNoteAsync(operation, "台股", Friday, null, default));
            Assert.Null((await reloaded.LoadAsync(default))[operation].Days[1].Note);
            Assert.Equal(2000m, Assert.Single(accounts[operation].Days[1].Holdings).Quantity);
            Assert.Equal("6488", Assert.Single(accounts[savings].Days[0].Holdings).Ticker);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void PreviouslyEvaluatedSnapshotRetainsItsResultWhenPricesExpire()
    {
        var day = Positions(Friday, Tsmc);
        var complete = Measure(day, Calendar, (_, _, _) => (100, 105, 100, 102), 6m);
        var saved = Measure(day with { Valuation = complete }, [], (_, _, _) => default, null);

        Assert.Equal(complete, saved);
    }

    [Fact]
    public void SchedulerUsesTheAccountLocalDateAndTwoDailyCheckpoints()
    {
        var taipei = DateTimeOffset.Parse("2026-12-14T10:00:00Z");
        var account = new Account("台股", "", []);
        Assert.True(StockReviewPreview.DailyReadDue(account, taipei));
        Assert.False(StockReviewPreview.DailyReadDue(account, taipei.AddMinutes(-1)));

        account = account with { Days = [new(Monday, taipei, "", [Tsmc])] };
        Assert.False(StockReviewPreview.DailyReadDue(account, taipei.AddHours(1)));
        Assert.True(StockReviewPreview.DailyReadDue(account, taipei.AddHours(5)));
        var newYork = DateTimeOffset.Parse("2026-12-14T23:00:00Z");
        Assert.Equal(Monday, DayOf(newYork, "美股"));
        Assert.True(StockReviewPreview.DailyReadDue(new Account("美股", "", []), newYork));
    }

    [Fact]
    public void PreviewSeedsExactlyThirtyDaysBeforeRealHistoryAndDoesNotCompareAcrossTheBoundary()
    {
        var generated = StockReviewPreview.ExampleDays(false, Monday, [], Guid.Empty);
        Assert.Equal(30, generated.Length);
        Assert.Equal(Monday.AddDays(-30), generated[0].Date);
        Assert.Equal(Monday.AddDays(-1), generated[^1].Date);
        Assert.All(generated, day =>
        {
            Assert.True(day.Simulated);
            Assert.Equal(4, day.Holdings.Select(row => row.Ticker).Distinct().Count());
        });
        var report = Analyze(generated.Append(Positions(Monday, Tsmc)), generated[0].Date,
            _ => new(null, "pending", 0, null, null, null, null));
        Assert.Equal(31, report.Summary.Days);
        Assert.Null(report.Days[0].PreviousDate);
        Assert.False(report.Days[0].Day.Simulated);
        Assert.Equal(29, report.Summary.ComparedDays);
        Assert.InRange(report.Summary.ChangedDays, 12, 20);
        Assert.True(report.Summary.Adjusted > 0);
    }

    private static Day Positions(DateOnly date, params Holding[] positions) => new(date, null, "營收", positions);
}
