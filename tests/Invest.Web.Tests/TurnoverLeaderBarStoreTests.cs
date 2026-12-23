using Invest.Web.Infrastructure.MarketData.Turnover;

namespace Invest.Web.Tests;

public sealed class TurnoverLeaderBarStoreTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"turnover-bars-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static TurnoverLeaderBar Bar(int day, decimal close, decimal volume = 1000m)
        => new(new DateOnly(2026, 12, day), close - 1m, close + 1m, close - 2m, close, volume);

    [Fact]
    public async Task 存檔後讀回來相同_內容沒變就不重寫()
    {
        var store = new TurnoverLeaderBarStore(directory);
        TurnoverLeaderBar[] bars = [Bar(21, 100m), new(new DateOnly(2026, 12, 22), null, 136.19999694824219m, 131m, 134.93m, 5m)];

        Assert.True(await store.SaveAsync("US", "BRK-B", bars));
        Assert.False(await store.SaveAsync("us", "BRK-B", bars));

        var loaded = await store.LoadAsync("us", "BRK-B");
        Assert.Equal(bars[0], loaded[0]);
        Assert.Equal(bars[1] with { High = 136.199997m }, loaded[1]);
        Assert.Equal(5, (await File.ReadAllLinesAsync(Path.Combine(directory, "us", "BRK-B.json"))).Length + 1);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("")]
    public async Task 代號不能跳出目錄(string symbol)
        => await Assert.ThrowsAsync<ArgumentException>(() => new TurnoverLeaderBarStore(directory).LoadAsync("us", symbol));

    [Fact]
    public void 合併時新資料覆蓋同一天_既有日期一天不少()
    {
        var merged = TurnoverLeaderBarStore.Merge([Bar(1, 90m), Bar(21, 100m), Bar(22, 101m)], [Bar(22, 101.1m), Bar(23, 102m)], complete: false);

        Assert.Equal([1, 21, 22, 23], merged!.Select(bar => bar.Date.Day));
        Assert.Equal(101.1m, merged![2].Close);
    }

    [Fact]
    public void 接不起來或收盤價對不上就要求重抓整段()
    {
        Assert.Null(TurnoverLeaderBarStore.Merge([Bar(1, 90m)], [Bar(22, 100m)], complete: false));
        Assert.Null(TurnoverLeaderBarStore.Merge([Bar(21, 100m)], [Bar(21, 50m)], complete: false));
        Assert.Null(TurnoverLeaderBarStore.Merge([], [Bar(21, 50m)], complete: false));
    }

    [Fact]
    public void 分割後重抓整段_更早的歷史按同一比例換算()
    {
        var merged = TurnoverLeaderBarStore.Merge([Bar(1, 90m), Bar(21, 100m)], [Bar(21, 50m, 2000m), Bar(22, 51m)], complete: true)!;

        Assert.Equal([45m, 50m, 51m], merged.Select(bar => bar.Close));
        Assert.Equal(2000m, merged[0].Volume);
    }

    [Fact]
    public void 整段也抓不到時保留既有資料()
        => Assert.Equal(90m, Assert.Single(TurnoverLeaderBarStore.Merge([Bar(1, 90m)], [], complete: true)!).Close);
}
