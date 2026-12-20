using System.Text.Json;

namespace Invest.Web.Infrastructure.MarketData;

/// <summary>
/// 已查完的申報日期範圍。<see cref="Since"/> 是歷史起點；<see cref="CoveredThrough"/> 是每個市場查到哪一天，
/// 中途失敗時下一輪從這裡接著查。
/// </summary>
public sealed record RevenueFilingCoverage(DateOnly Since, IReadOnlyDictionary<string, DateOnly> CoveredThrough)
{
    /// <summary>兩個市場都查過時，兩者都涵蓋到的最後一天；還有市場沒查過時為 null。</summary>
    public DateOnly? CompleteThrough => MopsRevenueFilingClient.Markets.All(CoveredThrough.ContainsKey)
        ? MopsRevenueFilingClient.Markets.Min(market => CoveredThrough[market])
        : null;
}

/// <summary>
/// 上市櫃月營收官方申報紀錄（MOPS F22）的 data branch 快取：<c>data/imports-revenue-filings/</c>。
///
/// <para>
/// 日期一律是官方的申報日（<see cref="MonthlyRevenueAnnouncement.AnnouncedOn"/>），不是抓到的日期。
/// 某天查詢失敗、隔天才補到，那一筆仍然記在官方公告的那一天。
/// </para>
///
/// <para>
/// 每個申報月份一個檔，只增不減；日後的更正也照原樣保留，由 <see cref="LoadFirstFilingsAsync"/> 取最早的一筆，
/// 所以更正不會蓋掉首次公告日。
/// </para>
/// </summary>
public sealed class RevenueFilingStore(string directory)
{
    private const string CoverageFile = "coverage.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public RevenueFilingStore(IHostEnvironment environment)
        : this(Path.GetFullPath(Path.Combine(environment.ContentRootPath, "../../data/imports-revenue-filings")))
    {
    }

    public string Directory => directory;

    public async Task<RevenueFilingCoverage?> LoadCoverageAsync(CancellationToken cancellationToken = default)
        => await ReadAsync<RevenueFilingCoverage>(Path.Combine(directory, CoverageFile), cancellationToken);

    /// <summary>先寫資料、再寫涵蓋範圍：中途被中止時最多重查一段，不會把沒存到的日期當成查過。</summary>
    public async Task SaveAsync(
        IReadOnlyCollection<MonthlyRevenueAnnouncement> filings,
        RevenueFilingCoverage coverage,
        CancellationToken cancellationToken = default)
    {
        System.IO.Directory.CreateDirectory(directory);

        foreach (var group in filings.GroupBy(item => new DateOnly(item.AnnouncedOn.Year, item.AnnouncedOn.Month, 1)))
        {
            var path = Path.Combine(directory, $"{group.Key:yyyy-MM}.json");
            var existing = await ReadAsync<MonthlyRevenueAnnouncement[]>(path, cancellationToken) ?? [];
            var merged = existing.Union(group).ToArray();

            if (merged.Length > existing.Length)
            {
                await WriteAsync(path, Sort(merged), cancellationToken);
            }
        }

        await WriteAsync(Path.Combine(directory, CoverageFile), coverage, cancellationToken);
    }

    /// <summary>每家公司每個營收月份最早的一筆官方申報。</summary>
    public async Task<IReadOnlyList<MonthlyRevenueAnnouncement>> LoadFirstFilingsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!System.IO.Directory.Exists(directory))
        {
            return [];
        }

        var all = new List<MonthlyRevenueAnnouncement>();

        foreach (var path in System.IO.Directory.EnumerateFiles(directory, "????-??.json").Order(StringComparer.Ordinal))
        {
            all.AddRange(await ReadAsync<MonthlyRevenueAnnouncement[]>(path, cancellationToken) ?? []);
        }

        return Sort(all.GroupBy(item => (item.Ticker, item.Month))
            .Select(group => group.OrderBy(item => item.AnnouncedOn)
                .ThenBy(item => item.AnnouncedTime ?? TimeOnly.MaxValue)
                .First()));
    }

    private static MonthlyRevenueAnnouncement[] Sort(IEnumerable<MonthlyRevenueAnnouncement> items) =>
    [
        .. items.OrderBy(item => item.AnnouncedOn)
            .ThenBy(item => item.Ticker, StringComparer.Ordinal)
            .ThenBy(item => item.Month)
            .ThenBy(item => item.AnnouncedTime ?? TimeOnly.MaxValue)
    ];

    // 檔案損毀時讓例外往外丟：寧可這一輪失敗並亮警報，也不要當成空檔重寫而弄丟歷史。
    private static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, cancellationToken)
            ?? throw new InvalidDataException($"營收申報快取 {Path.GetFileName(path)} 沒有內容。");
    }

    private static async Task WriteAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        await using (var stream = File.Create(temporary))
        {
            await JsonSerializer.SerializeAsync(stream, value, Json, cancellationToken);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
