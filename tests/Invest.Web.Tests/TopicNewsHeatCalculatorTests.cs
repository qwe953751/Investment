using Invest.Web.Features.StockTopics.Models;
using Invest.Web.Features.StockTopics.Services;
using Invest.Web.Infrastructure.MarketData;

namespace Invest.Web.Tests;

public class TopicNewsHeatCalculatorTests
{
    private static readonly DateOnly[] Days = Enumerable.Range(4, 34).Select(day => new DateOnly(2026, 11, 1).AddDays(day))
        .Where(day => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(24).ToArray();

    private static readonly TopicMapping Mapping = new()
    {
        Version = 2, Label = "測試", Description = "",
        Topics =
        [
            new() { Id = "parent", Name = "母族群", Source = TopicSource.Tree, Depth = 0,
                DirectTickers = ["2330"], ChildIds = ["leaf"] },
            new() { Id = "leaf", Name = "子族群", Source = TopicSource.Tree, Depth = 1,
                DirectTickers = ["2330", "2303"] },
            new() { Id = "excluded", Name = "未納入市場", Source = TopicSource.Tree, Depth = 0, DirectTickers = ["9103"] }
        ]
    };

    private static MaterialEvent Event(string ticker, string subject, DateOnly day, int? hour)
        => new(ticker, day, hour.HasValue ? new TimeOnly(hour.Value, 0) : null, subject, null, null, null);

    private static TopicNewsHeatCalculator.Result? Score(params MaterialEvent[] events)
        => TopicNewsHeatCalculator.Calculate(
            [.. Enumerable.Range(Days[0].DayNumber, Days[^1].DayNumber - Days[0].DayNumber + 1)
                .Select(DateOnly.FromDayNumber).Select(day => Event("0000", "原始資料有這一天", day, 18)), .. events],
            Mapping, Days, new HashSet<string> { "2330", "2303" });

    [Fact]
    public void 公告不足與有效的零分有不同結果()
    {
        Assert.Null(TopicNewsHeatCalculator.Calculate([], Mapping, Days, new HashSet<string> { "2330" }));
        var result = Assert.IsType<TopicNewsHeatCalculator.Result>(Score());
        Assert.Equal(0m, result.Topics["leaf"].Score);
        Assert.Empty(result.Contributions);
        Assert.DoesNotContain("excluded", result.Topics.Keys);
    }

    [Fact]
    public void 休市缺日需要官方確認且公告歸入下個交易日()
    {
        var saturday = Days.First(day => day.DayOfWeek == DayOfWeek.Friday).AddDays(1);
        var stored = Enumerable.Range(Days[0].DayNumber, Days[^1].DayNumber - Days[0].DayNumber + 1)
            .Select(DateOnly.FromDayNumber).Where(day => day != saturday)
            .Select(day => Event("0000", "原始資料有這一天", day, 18)).ToArray();
        var missing = TopicNewsHeatCalculator.MissingAnnouncementDates(stored, Days);
        Assert.Equal(saturday, Assert.Single(missing));
        var eligible = new HashSet<string> { "2330", "2303" };
        Assert.Null(TopicNewsHeatCalculator.Calculate(stored, Mapping, Days, eligible));
        Assert.NotNull(TopicNewsHeatCalculator.Calculate(stored, Mapping, Days, eligible, new HashSet<DateOnly> { saturday }));

        var lastWeekend = Days[^3].AddDays(1);
        Assert.Equal(DayOfWeek.Saturday, lastWeekend.DayOfWeek);
        var result = Assert.IsType<TopicNewsHeatCalculator.Result>(Score(Event("2303", "公告營收", lastWeekend, 16)));
        Assert.Equal(Days[^2], result.Contributions["2303"].EffectiveDate);
        Assert.Equal(20m, result.Contributions["2303"].Points);
    }

    [Fact]
    public void 盤前截止衰減單家公司上限與母子去重()
    {
        var result = Assert.IsType<TopicNewsHeatCalculator.Result>(Score(
            Event("2330", "董事會通過財務報告", Days[^3], 16),
            Event("2330", "參加法人說明會", Days[^3], 17),
            Event("2330", "再次公布財務報告", Days[^1], 9),
            Event("2303", "公布財務報告", Days[^1], null)));
        Assert.Equal(49m, result.Topics["parent"].Score);
        Assert.Equal("2330", Assert.Single(result.Topics["parent"].Tickers));
        Assert.Equal(Days[^2], result.Contributions["2330"].EffectiveDate);
        Assert.Equal(20m, result.Contributions["2330"].Points);
        Assert.DoesNotContain("2303", result.Contributions.Keys);

        result = Assert.IsType<TopicNewsHeatCalculator.Result>(Score(
            Event("2330", "董事會通過財務報告", Days[^1], 8),
            Event("2303", "參加法人說明會", Days[^1], 8)));
        Assert.Equal(100m, result.Topics["parent"].Score);
        Assert.Equal(result.Topics["leaf"].Tickers.ToArray(), result.Topics["parent"].Tickers.ToArray());
    }

    [Fact]
    public void 同族群用過去二十日的同值中位秩()
    {
        var repeating = Days.Skip(1).SelectMany(day => new[]
        {
            Event("2330", "公布財務報告", day, 8), Event("2303", "受邀參加法人說明會", day, 8)
        }).ToArray();
        var result = Assert.IsType<TopicNewsHeatCalculator.Result>(Score(repeating));
        Assert.Equal(50m, result.Topics["leaf"].Score);
    }
}
