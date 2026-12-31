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
}
