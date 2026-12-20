using Invest.Web.Infrastructure.MarketData.Overview;

namespace Invest.Web.Infrastructure.MarketData.Turnover;

/// <summary>盤後成交排行應該屬於哪一個交易日。</summary>
public static class MarketTurnoverTradingDates
{
    /// <summary>收盤後再等一下才算完成，避免把最後一盤還在更新的數字當成收盤。</summary>
    private static readonly TimeSpan SettlementDelay = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 最近一個已收盤的交易日（交易所當地時間）。
    ///
    /// 原本直接用「啟動當下的當地日期」。GitHub 排程常晚 3～23 小時，美股流程晚到跨過紐約午夜後，
    /// 會拿還沒開盤的今天去核對昨天的資料，整批被判定過期而不保存（2026-12 的 14 個交易日漏了 10 天）。
    /// </summary>
    public static DateOnly LatestCompleted(string market, DateTimeOffset now)
    {
        var (timeZoneId, close) = market switch
        {
            "us" => ("America/New_York", new TimeOnly(16, 0)),
            _ => (MarketOverviewTradingSessions.GetRequired(market).TimeZoneId,
                MarketOverviewTradingSessions.GetRequired(market).Segments[^1].End)
        };
        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId));
        var date = DateOnly.FromDateTime(local.DateTime);

        if (local.TimeOfDay < close.ToTimeSpan() + SettlementDelay)
        {
            date = date.AddDays(-1);
        }

        while (!MarketHolidayCalendar.IsTradingDay(market, date))
        {
            date = date.AddDays(-1);
        }

        return date;
    }
}
