namespace Invest.Web.Infrastructure.MarketData;

public sealed record RevenueFilingReport(DateOnly Since, DateOnly Through, int Queries, int Filings);

/// <summary>
/// 增量更新上市櫃月營收的官方申報日期。
///
/// 原本是匯出網站時才把約十個半月的歷史整段重查（約 90 次連線、17～38 分鐘），任何一次連線失敗就讓
/// 當天的收盤資料不發布。現在獨立成一步：每查完一週就存檔，平常只重查最近 <see cref="OverlapDays"/> 天，
/// 失敗時下一輪從斷點接著查，發布完全不受影響。
/// </summary>
public sealed class RevenueFilingCollector(MopsRevenueFilingClient client, RevenueFilingStore store)
{
    /// <summary>往回重查幾天：收盤流程 18:00 執行，當天晚上與假日才申報的公司靠這段重疊補齊。</summary>
    public const int OverlapDays = 7;

    /// <summary>沒有任何快取時從幾個月前開始。K 線標記需要約十個半月，留一點餘裕。</summary>
    public const int InitialMonths = 12;

    public async Task<RevenueFilingReport> CollectAsync(
        DateOnly today,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var existing = await store.LoadCoverageAsync(cancellationToken);
        var since = existing?.Since ?? new DateOnly(today.Year, today.Month, 1).AddMonths(-InitialMonths);
        var covered = new Dictionary<string, DateOnly>(existing?.CoveredThrough ?? new Dictionary<string, DateOnly>());
        var queries = 0;
        var filings = 0;

        foreach (var market in MopsRevenueFilingClient.Markets)
        {
            var start = covered.TryGetValue(market, out var last) ? last.AddDays(-OverlapDays) : since;
            start = start < since ? since : start;
            var first = start;
            var found = 0;

            for (; start <= today; start = start.AddDays(7))
            {
                var end = start.AddDays(6) < today ? start.AddDays(6) : today;
                var rows = await client.LoadMarketAsync(market, start, end, cancellationToken);
                covered[market] = covered.TryGetValue(market, out var previous) && previous > end ? previous : end;
                await store.SaveAsync(rows, new RevenueFilingCoverage(since, new Dictionary<string, DateOnly>(covered)),
                    cancellationToken);
                queries++;
                found += rows.Count;
                progress?.Report($"{(market == "sii" ? "上市" : "上櫃")} {start:yyyy-MM-dd}～{end:yyyy-MM-dd}：{rows.Count} 筆。");
            }

            filings += found;

            // 每個月都有上千家公司申報，整個月查無資料代表官方回應異常；退回原本的進度，不能當成查過。
            if (found == 0 && today.DayNumber - first.DayNumber >= 31)
            {
                if (last == default) covered.Remove(market); else covered[market] = last;
                await store.SaveAsync([], new RevenueFilingCoverage(since, covered), cancellationToken);
                throw new InvalidDataException($"MOPS F22 {market} 從 {first:yyyy-MM-dd} 起超過一個月都查無申報。");
            }
        }

        return new RevenueFilingReport(since, today, queries, filings);
    }
}
