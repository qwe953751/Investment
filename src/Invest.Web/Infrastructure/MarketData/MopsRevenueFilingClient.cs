using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Invest.Web.Infrastructure.MarketData;

/// <summary>官方公告快易查 F22：以申報時間回補上市櫃月營收，不能使用 OpenAPI 整批出表日。</summary>
public sealed partial class MopsRevenueFilingClient(HttpClient httpClient)
{
    private const string Endpoint = "https://mopsov.twse.com.tw/mops/web/ezsearch_query";
    private const int ResultLimit = 1000;

    /// <summary>上市（sii）與上櫃（otc）。F22 一次只能查一個市場。</summary>
    public static readonly IReadOnlyList<string> Markets = ["sii", "otc"];

    /// <summary>
    /// 連線類錯誤（拒絕連線、DNS、SSL、5xx、回錯誤網頁）每次重試前等多久。
    /// 2026-12 的 21 次完整流程有 10 次只因其中一次連線失敗就整個中止。
    /// </summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45)];

    /// <summary>每次查詢之間的禮貌性間隔。</summary>
    internal TimeSpan RequestDelay { get; init; } = TimeSpan.FromMilliseconds(600);

    [GeneratedRegex(@"^(?<year>\d{3,4})年(?<month>\d{1,2})月營業收入$")]
    private static partial Regex PeriodPattern { get; }

    /// <summary>查一個市場的一段日期，回傳官方列出的每一筆申報（含日後更正；由讀取端取最早一筆）。</summary>
    public async Task<IReadOnlyList<MonthlyRevenueAnnouncement>> LoadMarketAsync(
        string market, DateOnly since, DateOnly through, CancellationToken cancellationToken = default)
    {
        if (through < since) throw new ArgumentOutOfRangeException(nameof(through));
        if (!Markets.Contains(market)) throw new ArgumentException($"不支援的申報市場 {market}。", nameof(market));
        var result = new List<MonthlyRevenueAnnouncement>();
        await LoadRangeAsync(market, since, through, result, cancellationToken);
        return result;
    }

    private async Task LoadRangeAsync(string market, DateOnly since, DateOnly through,
        List<MonthlyRevenueAnnouncement> result, CancellationToken cancellationToken)
    {
        // AN=2 是首頁「最新營收」捷徑，會忽略日期條件；歷史查詢必須留空。
        var query = new Dictionary<string, string>
        {
            ["step"] = "00", ["RADIO_CM"] = "1", ["TYPEK"] = market,
            ["CO_MARKET"] = "", ["CO_ID"] = "", ["PRO_ITEM"] = "F22",
            ["SUBJECT"] = "", ["SDATE"] = since.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture),
            ["EDATE"] = through.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture), ["lang"] = "TW", ["AN"] = ""
        };
        using var content = new FormUrlEncodedContent(query);
        // 官方端點支援 GET，日期與市場條件完整保留在請求 URL。
        var url = Endpoint + "?" + await content.ReadAsStringAsync(cancellationToken);
        JsonDocument document;
        try
        {
            document = await GetDocumentAsync(url, retryTimeout: since == through, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && since < through)
        {
            // CI 至台灣官方站的大回應可能逾時；縮小日期範圍，不能跳過這一批。
            var middle = since.AddDays((through.DayNumber - since.DayNumber) / 2);
            await LoadRangeAsync(market, since, middle, result, cancellationToken);
            await LoadRangeAsync(market, middle.AddDays(1), through, result, cancellationToken);
            return;
        }
        using var response = document;
        var root = response.RootElement;
        if (root.GetProperty("status").GetString() != "success")
        {
            if (root.TryGetProperty("message", out var message)
                && message.ToString().Contains("查無公告資料", StringComparison.Ordinal)) return;
            throw new InvalidDataException("MOPS F22 query did not succeed.");
        }
        var rows = root.GetProperty("data");
        if (rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid MOPS F22 data.");
        // 官方只回最多 1000 筆。等於上限也視為可能截斷，必須拆成互斥日期重抓。
        if (rows.GetArrayLength() >= ResultLimit)
        {
            if (since == through) throw new InvalidDataException("MOPS F22 single-day response reached the result limit.");
            var middle = since.AddDays((through.DayNumber - since.DayNumber) / 2);
            await LoadRangeAsync(market, since, middle, result, cancellationToken);
            await LoadRangeAsync(market, middle.AddDays(1), through, result, cancellationToken);
            return;
        }
        foreach (var row in rows.EnumerateArray())
        {
            var ticker = row.GetProperty("COMPANY_ID").GetString() ?? "";
            var period = PeriodPattern.Match(row.GetProperty("SUBJECT").GetString() ?? "");
            var date = row.GetProperty("CDATE").GetString()?.Split('/');
            if (row.GetProperty("AN_CODE").GetString() != "F22"
                || row.GetProperty("TYPEK").GetString() != (market == "sii" ? "上市" : "上櫃")
                || !Regex.IsMatch(ticker, @"^\d{4,6}$") || !period.Success || date?.Length != 3)
                throw new InvalidDataException("Unexpected MOPS F22 row or market.");
            var year = int.Parse(period.Groups["year"].Value, CultureInfo.InvariantCulture);
            var month = new DateOnly(year < 1911 ? year + 1911 : year,
                int.Parse(period.Groups["month"].Value, CultureInfo.InvariantCulture), 1);
            var announced = new DateOnly(int.Parse(date[0], CultureInfo.InvariantCulture) + 1911,
                int.Parse(date[1], CultureInfo.InvariantCulture), int.Parse(date[2], CultureInfo.InvariantCulture));
            if (announced < since || announced > through) throw new InvalidDataException("MOPS F22 ignored the requested date range.");
            var timeText = row.GetProperty("CTIME").GetString();
            TimeOnly? time = string.IsNullOrWhiteSpace(timeText) ? null
                : TimeOnly.ParseExact(timeText, "HH:mm:ss", CultureInfo.InvariantCulture);
            result.Add(new MonthlyRevenueAnnouncement(ticker, month, announced, time));
        }
    }

    /// <summary>
    /// 取回一次查詢；只重試連線類錯誤。多天的逾時交給呼叫端縮小範圍，單日逾時已經不能再縮小，
    /// 所以在這裡重試。資料內容不對（日期、市場、筆數）一律不重試，直接讓呼叫端失敗。
    /// </summary>
    private async Task<JsonDocument> GetDocumentAsync(string url, bool retryTimeout, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await Task.Delay(RequestDelay, cancellationToken);
            try
            {
                using var response = await httpClient.GetAsync(url, cancellationToken);
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                return JsonDocument.Parse(json.TrimStart('\uFEFF', '\r', '\n', '\t', ' '));
            }
            catch (Exception exception) when (
                attempt < RetryDelays.Count
                && !cancellationToken.IsCancellationRequested
                && (exception is HttpRequestException or JsonException
                    || (retryTimeout && exception is OperationCanceledException)))
            {
                Console.WriteLine(
                    $"MOPS F22 第 {attempt + 1} 次查詢失敗（{exception.GetType().Name}），"
                    + $"{RetryDelays[attempt].TotalSeconds:0} 秒後重試。");
                await Task.Delay(RetryDelays[attempt], cancellationToken);
            }
        }
    }
}
