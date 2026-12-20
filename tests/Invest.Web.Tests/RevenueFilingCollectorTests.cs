using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.StaticSite;

namespace Invest.Web.Tests;

public sealed class RevenueFilingCollectorTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "revenue-filings-" + Guid.NewGuid().ToString("N"));
    private RevenueFilingStore Store => new(directory);

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task 隔天才抓到時仍記在官方公告日而不是抓到的日期()
    {
        var available = false;
        var collector = Create(q => available ? Filings(q, ("6213", "2026-12-10")) : throw new HttpRequestException("拒絕連線"));
        await Seed(new(2026, 12, 9));

        await Assert.ThrowsAsync<HttpRequestException>(() => collector.CollectAsync(new(2026, 12, 10)));
        Assert.Empty(await Store.LoadFirstFilingsAsync());

        available = true;
        await collector.CollectAsync(new(2026, 12, 11));

        var filing = Assert.Single(await Store.LoadFirstFilingsAsync());
        Assert.Equal(new DateOnly(2026, 12, 10), filing.AnnouncedOn);
        Assert.Equal(new DateOnly(2026, 11, 1), filing.Month);
    }

    [Fact]
    public async Task 連續多天失敗後一次補齊中間每一天()
    {
        await Seed(new(2026, 12, 1));
        var asked = new List<(string Market, string Since, string Through)>();
        var collector = Create(q =>
        {
            asked.Add((q["TYPEK"]!, q["SDATE"]!, q["EDATE"]!));
            return Filings(q, ("6213", "2026-12-04"), ("2330", "2026-12-18"));
        });

        await collector.CollectAsync(new(2026, 12, 20));

        Assert.Equal([new DateOnly(2026, 12, 4), new DateOnly(2026, 12, 18)],
            (await Store.LoadFirstFilingsAsync()).Select(item => item.AnnouncedOn));
        // 從上次查到的前 7 天開始，一路接到今天，沒有缺口。
        Assert.Equal([("2026/11/24", "2026/11/30"), ("2026/12/01", "2026/12/07"), ("2026/12/08", "2026/12/14"), ("2026/12/15", "2026/12/20")],
            asked.Where(item => item.Market == "sii").Select(item => (item.Since, item.Through)));
    }

    [Fact]
    public async Task 更正公告不會蓋掉首次公告日()
    {
        await Seed(new(2026, 12, 9));
        await Create(q => Filings(q, ("6213", "2026-12-10"))).CollectAsync(new(2026, 12, 10));
        await Create(q => Filings(q, ("6213", "2026-12-10"), ("6213", "2026-12-16"))).CollectAsync(new(2026, 12, 16));

        Assert.Equal(new DateOnly(2026, 12, 10), Assert.Single(await Store.LoadFirstFilingsAsync()).AnnouncedOn);
    }

    [Fact]
    public async Task 第一次從一年前開始且中斷後從斷點接續()
    {
        var calls = 0;
        var failing = Create(_ => ++calls > 10 ? throw new HttpRequestException("中斷") : NoData);
        await Assert.ThrowsAsync<HttpRequestException>(() => failing.CollectAsync(new(2026, 12, 20)));

        var coverage = await Store.LoadCoverageAsync();
        Assert.Equal(new DateOnly(2025, 12, 1), coverage!.Since);
        Assert.Equal(new DateOnly(2025, 12, 1).AddDays(69), coverage.CoveredThrough["sii"]);
        Assert.Null(coverage.CompleteThrough);

        var first = "";
        await Create(q => { if (first == "") first = q["SDATE"]!; return OneEach(q); }).CollectAsync(new(2026, 12, 20));
        Assert.Equal(new DateOnly(2025, 12, 1).AddDays(62).ToString("yyyy/MM/dd"), first);
        Assert.Equal(new DateOnly(2026, 12, 20), (await Store.LoadCoverageAsync())!.CompleteThrough);
    }

    [Fact]
    public async Task 整個月都查無申報時視為官方異常並退回原進度()
    {
        await Seed(new(2026, 11, 10));
        await Assert.ThrowsAsync<InvalidDataException>(() => Create(_ => NoData).CollectAsync(new(2026, 12, 20)));
        Assert.Equal(new DateOnly(2026, 11, 10), (await Store.LoadCoverageAsync())!.CompleteThrough);
    }

    [Fact]
    public void 匯出保留官方公告日且更正不取代首次申報()
    {
        var coverage = new RevenueFilingCoverage(new(2025, 12, 1), new Dictionary<string, DateOnly>
            { ["sii"] = new(2026, 12, 11), ["otc"] = new(2026, 12, 11) });
        var export = StaticSiteExporter.BuildRevenueAnnouncements(new(2026, 2, 15), coverage,
            [
                new("6213", new(2026, 11, 1), new(2026, 12, 10), new(17, 25, 28)),
                // 首次申報在起點之前：不顯示，而且重大訊息也不能把它補成較晚的日期。
                new("5483", new(2026, 1, 1), new(2026, 2, 10), null)
            ],
            [
                new("5483", new(2026, 1, 1), new(2026, 2, 20), null),
                new("6213", new(2026, 11, 1), new(2026, 12, 11), null),
                new("7777", new(2026, 11, 1), new(2026, 12, 9), null)
            ]);

        Assert.True(export.Available);
        Assert.Equal([("7777", "2026-12-09"), ("6213", "2026-12-10")], export.Events.Select(item => (item.Ticker, item.AnnouncedOn)));
        Assert.Contains("已查到 2026-12-11", export.Warning);
    }

    [Theory]
    [InlineData(null, true)]         // 還沒有任何快取
    [InlineData("2026-03-01", true)]  // 起點太晚
    [InlineData("2025-12-01", false)] // 上櫃還沒查完
    public void 歷史不完整時輸出不可用而不是拿部分資料充數(string? since, bool bothMarkets)
    {
        var through = new Dictionary<string, DateOnly> { ["sii"] = new(2026, 12, 11) };
        if (bothMarkets) through["otc"] = new(2026, 12, 11);
        var coverage = since is null ? null : new RevenueFilingCoverage(DateOnly.Parse(since, System.Globalization.CultureInfo.InvariantCulture), through);
        var export = StaticSiteExporter.BuildRevenueAnnouncements(new(2026, 2, 15), coverage,
            [new("6213", new(2026, 11, 1), new(2026, 12, 10), null)], []);
        Assert.False(export.Available);
        Assert.Empty(export.Events);
    }

    [Fact]
    public async Task 平常每天只查幾次()
    {
        await Seed(new(2026, 12, 18));
        var report = await Create(_ => NoData).CollectAsync(new(2026, 12, 21));
        Assert.InRange(report.Queries, 2, 4);
    }

    [Fact]
    public async Task 內容沒變就不改檔案()
    {
        await Seed(new(2026, 12, 9));
        await Create(q => Filings(q, ("6213", "2026-12-10"))).CollectAsync(new(2026, 12, 10));
        var path = Path.Combine(directory, "2026-12.json");
        var before = await File.ReadAllTextAsync(path);
        await Create(q => Filings(q, ("6213", "2026-12-10"))).CollectAsync(new(2026, 12, 10));
        Assert.Equal(before, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task 快取損毀時失敗而不是當成空檔重寫()
    {
        await Seed(new(2026, 12, 9));
        var path = Path.Combine(directory, "2026-12.json");
        await File.WriteAllTextAsync(path, "{壞掉");
        await Assert.ThrowsAsync<JsonException>(() =>
            Create(q => Filings(q, ("6213", "2026-12-10"))).CollectAsync(new(2026, 12, 10)));
        Assert.Equal("{壞掉", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task 暫時的連線錯誤會重試到成功(HttpStatusCode status)
    {
        var calls = 0;
        var client = Client((_, _) => ++calls < 4 ? new HttpResponseMessage(status) : Ok(NoData));
        Assert.Empty(await client.LoadMarketAsync("sii", new(2026, 12, 1), new(2026, 12, 7)));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task 回應不是資料而是錯誤網頁也會重試但次數有上限()
    {
        var calls = 0;
        var client = Client((_, _) => { calls++; return Ok("<html>系統忙碌</html>"); });
        await Assert.ThrowsAnyAsync<JsonException>(() => client.LoadMarketAsync("sii", new(2026, 12, 1), new(2026, 12, 7)));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task 資料內容不符不重試()
    {
        var calls = 0;
        var client = Client((_, _) => { calls++; return Ok(Raw(Row("6213", "上市", "2026-10-05"))); });
        await Assert.ThrowsAsync<InvalidDataException>(() => client.LoadMarketAsync("sii", new(2026, 12, 1), new(2026, 12, 7)));
        Assert.Equal(1, calls);
    }

    private Task Seed(DateOnly through) => Store.SaveAsync([], new RevenueFilingCoverage(new(2025, 12, 1),
        new Dictionary<string, DateOnly> { ["sii"] = through, ["otc"] = through }));

    private RevenueFilingCollector Create(Func<System.Collections.Specialized.NameValueCollection, string> respond)
        => new(Client((request, _) => Ok(respond(HttpUtility.ParseQueryString(request.RequestUri!.Query)))), Store);

    private static MopsRevenueFilingClient Client(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
        => new(new HttpClient(new Handler(respond)))
        {
            RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
            RequestDelay = TimeSpan.Zero
        };

    /// <summary>像官方一樣只回傳查詢日期範圍內、而且是上市的申報。</summary>
    private static string Filings(System.Collections.Specialized.NameValueCollection q, params (string Ticker, string Date)[] all)
    {
        if (q["TYPEK"] != "sii") return NoData;
        var rows = all.Where(item => string.CompareOrdinal(item.Date.Replace('-', '/'), q["SDATE"]) >= 0
            && string.CompareOrdinal(item.Date.Replace('-', '/'), q["EDATE"]) <= 0).ToArray();
        return rows.Length == 0 ? NoData : Raw([.. rows.Select(item => Row(item.Ticker, "上市", item.Date))]);
    }

    private static string OneEach(System.Collections.Specialized.NameValueCollection q)
    {
        var date = q["SDATE"]!;
        var market = q["TYPEK"] == "sii" ? "上市" : "上櫃";
        return Raw(new
        {
            COMPANY_ID = "6213", TYPEK = market, AN_CODE = "F22", SUBJECT = "115年11月營業收入",
            CDATE = $"{int.Parse(date[..4], System.Globalization.CultureInfo.InvariantCulture) - 1911}{date[4..]}", CTIME = "17:25:28"
        });
    }

    private static object Row(string ticker, string market, string date) => new
    {
        COMPANY_ID = ticker, TYPEK = market, AN_CODE = "F22", SUBJECT = "115年11月營業收入",
        CDATE = $"115/{date[5..7]}/{date[8..10]}", CTIME = "17:25:28"
    };

    private static string Raw(params object[] rows) => "\uFEFF\r\n" + JsonSerializer.Serialize(new { status = "success", data = rows });
    // 官方實際回應（2026-12-20 取得），中文未跳脫。
    private const string NoData = """{"data":[],"message":["查無公告資料"],"status":"fail"}""";
    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request, 0));
    }
}
