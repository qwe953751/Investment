using Invest.Web.Infrastructure.Assets;

namespace Invest.Web.Tests;

public sealed class StockReviewSessionTests
{
    private static readonly HashSet<DateOnly> Closed = [new DateOnly(2026, 12, 25)];

    // 時間都是台北時間。前五列是 2026-12 正式環境實際的擷取時刻，舊程式記成隔天。
    [Theory]
    [InlineData("2026-12-17T03:55", "台股", "2026-12-16", false)]
    [InlineData("2026-12-18T00:31", "台股", "2026-12-17", false)]
    [InlineData("2026-12-19T23:28", "台股", "2026-12-18", false)]
    [InlineData("2026-12-22T03:49", "台股", "2026-12-21", false)]
    [InlineData("2026-12-23T01:33", "台股", "2026-12-22", false)]
    [InlineData("2026-12-23T18:20", "台股", "2026-12-23", false)]
    [InlineData("2026-12-23T13:30", "台股", "2026-12-23", false)]
    [InlineData("2026-12-23T10:00", "台股", "2026-12-22", true)]
    [InlineData("2026-12-25T18:20", "台股", "2026-12-24", false)] // 休市日
    [InlineData("2026-12-28T08:00", "台股", "2026-12-24", false)] // 連假後開盤前
    [InlineData("2026-12-23T07:30", "美股", "2026-12-22", false)]
    [InlineData("2026-12-23T05:00", "美股", "2026-12-22", false)] // 剛好 16:00 ET
    [InlineData("2026-12-23T19:42", "美股", "2026-12-22", false)] // 美東開盤前
    [InlineData("2026-12-23T23:00", "美股", "2026-12-22", true)]
    [InlineData("2026-12-26T07:30", "美股", "2026-12-24", false)] // 12-25 美股休市
    public void 快照記到最近一個已收盤的交易日(string taipei, string market, string expected, bool late)
    {
        var instant = new DateTimeOffset(DateTime.Parse(taipei), TimeSpan.FromHours(8));

        Assert.Equal((DateOnly.Parse(expected), late), StockReviewSync.SessionFor(instant, market, Closed));
    }
}
