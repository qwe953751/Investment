using Invest.Web.Domain.Indicators;

namespace Invest.Web.Features.TradingValueRanking.Services;

/// <summary>
/// 自訂頁「技術指標」篩選（筆記 #94）要用的數值：KD、MACD 與距離上次交叉幾根 K 棒。
///
/// 指標本身一律來自 <see cref="KLineTechnicalIndicatorCalculator"/>，這裡不重算公式，只補「交叉」——
/// 它要看前面每一根，前端只拿到一個日期的數字算不出來。K 線圖與篩選因此永遠是同一組數值。
/// </summary>
public static class TechnicalScreenCalculator
{
    /// <summary>與 K 線檔的數值同樣四捨五入到 4 位；交叉也用這個精度判斷，畫面上相等的兩條線不會被當成交叉。</summary>
    private const int Digits = 4;

    /// <summary>逐根輸出，順序與 <paramref name="indicators"/> 一一對應。</summary>
    public static IReadOnlyList<TechnicalScreenValue> Calculate(IReadOnlyList<KLineTechnicalIndicator> indicators)
    {
        var rounded = indicators.Select(item => new KLineTechnicalIndicator(
            Round(item.KdK), Round(item.KdD), Round(item.MacdDif), Round(item.MacdSignal), Round(item.MacdHistogram)))
            .ToArray();
        var kd = CrossAges(rounded.Select(item => item.KdK - item.KdD));
        var macd = CrossAges(rounded.Select(item => item.MacdHistogram));

        return [.. rounded.Select((item, index) => new TechnicalScreenValue(
            item.KdK, item.KdD, kd[index], item.MacdDif, item.MacdSignal, item.MacdHistogram, macd[index]))];
    }

    /// <summary>
    /// 最後一根已走完的週／月 K 在 <paramref name="periods"/> 的位置，沒有就是 -1。
    ///
    /// 與 K 線圖同一條規則（site.js 的 buildKLinePeriodBars）：最後一根日 K 所在的那一週／月一律當作還沒走完；
    /// 期間內缺開高低、畫不出 K 棒的週期也跳過。篩選與圖上看到的指標才會是同一根。
    /// </summary>
    public static int LastCompletedIndex(
        IReadOnlyList<PeriodKLinePoint> periods,
        DateOnly lastDailyBar,
        KLinePeriod period)
    {
        var currentStart = PeriodKLineCalculator.PeriodStart(lastDailyBar, period);

        return LastDrawableIndex(periods, point => point.LastTradingDate < currentStart);
    }

    /// <summary>
    /// 把手上最後一個週期也當作已走完。只給盤中換週／換月的第一天用：
    /// 那時最新收盤日屬於上一週／月，當天的 K 棒已經是新的一根。
    /// </summary>
    public static int LastIndexThrough(IReadOnlyList<PeriodKLinePoint> periods, DateOnly lastDailyBar)
        => LastDrawableIndex(periods, point => point.LastTradingDate <= lastDailyBar);

    private static int LastDrawableIndex(IReadOnlyList<PeriodKLinePoint> periods, Func<PeriodKLinePoint, bool> completed)
    {
        for (var index = periods.Count - 1; index >= 0; index--)
        {
            if (completed(periods[index]) && periods[index].HasBar)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// 每一根距離上次交叉幾根；0 是這一根才剛交叉。<paramref name="gaps"/> 是快線減慢線。
    ///
    /// 交叉＝正負號真的翻面：兩線相等（0）不算任何一邊，碰一下又回到原本那邊不是交叉。
    /// 遇到缺值就忘掉之前的方向——中間沒看到，不能說它交叉過。沒看過交叉時為 null。
    /// </summary>
    internal static IReadOnlyList<int?> CrossAges(IEnumerable<decimal?> gaps)
    {
        var result = new List<int?>();
        var side = 0;
        int? crossedAt = null;

        foreach (var gap in gaps)
        {
            if (gap is not { } value)
            {
                side = 0;
                crossedAt = null;
                result.Add(null);
                continue;
            }

            var current = Math.Sign(value);

            if (current == 0)
            {
                result.Add(null);
                continue;
            }

            if (side != 0 && current != side)
            {
                crossedAt = result.Count;
            }

            side = current;
            result.Add(crossedAt is { } at ? result.Count - at : null);
        }

        return result;
    }

    private static decimal? Round(decimal? value) => value is { } number ? Math.Round(number, Digits) : null;
}

/// <summary>一檔標的在某一根 K 棒的篩選數值。</summary>
public sealed record TechnicalScreenValue(
    decimal? KdK,
    decimal? KdD,
    int? KdCrossAge,
    decimal? MacdDif,
    decimal? MacdSignal,
    decimal? MacdHistogram,
    int? MacdCrossAge)
{
    public bool HasAny => KdK is not null || MacdDif is not null;
}
