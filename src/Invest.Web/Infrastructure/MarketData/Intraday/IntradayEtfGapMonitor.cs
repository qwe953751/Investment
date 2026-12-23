namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// ETF 盤中缺漏要不要通知。偶爾一輪缺漏不算故障；超過兩成的輪次缺漏，
/// 代表 ETF 頁的盤中資料整體不可信——2026-09-15 起 ETF 只收到 58/355 檔卻沒人發現，
/// 就是因為這種半殘狀態畫面照樣顯示得出來。
///
/// 2026-12-23 起改成獨立的黃色警報，不再讓整場收集紅燈（使用者定案）：當天個股與收盤價都完整，
/// 卻因為 7/30 輪缺 ETF 顯示成「盤中報價收集未正常完成」。
/// </summary>
internal sealed class IntradayEtfGapMonitor
{
    public int WrittenRounds { get; private set; }

    public int DegradedRounds { get; private set; }

    /// <summary>
    /// 記下已寫入的一輪。回傳 Update = true 時才更新警報：Warning 有內容就發出，null 代表已恢復、把警報消掉。
    /// </summary>
    /// <param name="gap">這一輪 ETF 缺漏的原因；null 代表這一輪完整。</param>
    public (bool Update, string? Warning) Record(string? gap, DateTimeOffset localTime)
    {
        WrittenRounds++;

        if (gap is null)
        {
            return (true, null);
        }

        DegradedRounds++;

        return DegradedRounds * 5 > WrittenRounds
            ? (true, $"{localTime:MM/dd HH:mm} ETF 盤中報價在 {DegradedRounds}/{WrittenRounds} 輪缺漏：{gap}。"
                + "ETF 頁的盤中資料不完整，個股不受影響。")
            : (false, null);
    }
}
