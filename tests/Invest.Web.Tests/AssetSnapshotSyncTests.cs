using Invest.Web.Infrastructure.Assets;
using static Invest.Web.Features.Assets.Services.StockReviewCalculator;

namespace Invest.Web.Tests;

public sealed class AssetSnapshotSyncTests
{
    [Fact]
    public void 同日持股價格與匯率計算市值並使用留存現金()
    {
        Holding[] positions = [new("ABC", "", 2, 36), new("DEF", "", 3, 52)];
        Dictionary<string, decimal> closes = new() { ["ABC"] = 25.25m, ["DEF"] = 19.50m };

        var estimate = Assert.IsType<AssetSnapshotSync.Estimate>(AssetSnapshotSync.Calculate(positions, closes, 120, 32));
        Assert.Equal(3488m, estimate.MarketValue);
        Assert.Equal(2816m, estimate.Cost);
        Assert.Equal(672m, estimate.Unrealized);
        Assert.Equal(3608m, estimate.Total);
    }

    [Fact]
    public void 缺歷史股數或價格就保留原快照()
    {
        Dictionary<string, decimal> closes = new() { ["ABC"] = 25 };
        Assert.Null(AssetSnapshotSync.Calculate([new("ABC", "", null, 10)], closes, 20, 1));
        Assert.Null(AssetSnapshotSync.Calculate([new("DEF", "", 1, 10)], closes, 20, 1));
        Assert.Equal(20m, AssetSnapshotSync.Calculate([], null, 20, 1)?.Total);
    }

    [Theory]
    // 美股 12/31 的收盤在台北 1/1 05:00；收盤前不能算，收盤後才能算。
    [InlineData("美股", "2026-12-31", "2027-01-01T04:59:00+08:00", false)]
    [InlineData("美股", "2026-12-31", "2027-01-01T05:00:00+08:00", true)]
    // 夏令時間早一小時。
    [InlineData("美股", "2027-07-06", "2027-07-07T03:59:00+08:00", false)]
    [InlineData("美股", "2027-07-06", "2027-07-07T04:00:00+08:00", true)]
    [InlineData("台股", "2026-12-31", "2026-12-31T17:59:00+08:00", false)]
    [InlineData("台股", "2026-12-31", "2026-12-31T18:00:00+08:00", true)]
    public void 各市場收盤後才計算當天快照(string market, string day, string instant, bool due) =>
        Assert.Equal(due, AssetSnapshotSync.IsDue(market, DateOnly.Parse(day), DateTimeOffset.Parse(instant)));

    [Theory]
    [InlineData("2026-12-31", "2026-12-31")]
    [InlineData("2027-01-01", "2026-12-31")]
    [InlineData("2027-01-03", "2026-12-31")]
    [InlineData("2026-12-25", "2026-12-24")]
    [InlineData("2026-11-26", "2026-11-25")]
    public void 總覽在美股休市日沿用前一個美國交易日(string day, string session) =>
        Assert.Equal(DateOnly.Parse(session), AssetSnapshotSync.UsSessionFor(DateOnly.Parse(day)));

    [Fact]
    public void 美股快照改變時後面休市日的總覽一起重算但不超過今天()
    {
        DateOnly[] Days(string from, int count) => [.. Enumerable.Range(0, count).Select(DateOnly.Parse(from).AddDays)];

        Assert.Equal(Days("2026-12-24", 4), AssetSnapshotSync.OverviewDays(new(2026, 12, 24), true, new(2026, 12, 31)));
        Assert.Equal(Days("2026-12-31", 2), AssetSnapshotSync.OverviewDays(new(2026, 12, 31), true, new(2027, 1, 1)));
        Assert.Equal(Days("2026-12-24", 1), AssetSnapshotSync.OverviewDays(new(2026, 12, 24), false, new(2026, 12, 31)));
    }
}
