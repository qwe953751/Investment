using System.IO.Compression;
using System.Text.Json;
using Invest.Web.Domain.Indicators;
using Invest.Web.Domain.Stocks;
using Invest.Web.Features.TradingValueRanking.Models;
using Invest.Web.Features.TradingValueRanking.Services;
using Invest.Web.Infrastructure.StaticSite;

namespace Invest.Web.Tests;

/// <summary>自訂頁「技術指標」篩選（筆記 #94）：交叉判斷，以及每個可選交易日一份的匯出檔。</summary>
public sealed class TechnicalScreenExportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "invest-technical-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void 交叉距離_剛交叉是0_沒看過交叉是null()
    {
        Assert.Equal(
            [null, null, 0, 1, 0, 1],
            TechnicalScreenCalculator.CrossAges([-2m, -1m, 1m, 2m, -1m, -3m]));
    }

    [Fact]
    public void 碰到零又回到原本那邊不算交叉_從零另一邊出來才算()
    {
        Assert.Equal([null, null, null], TechnicalScreenCalculator.CrossAges([1m, 0m, 1m]));
        Assert.Equal([null, null, 0], TechnicalScreenCalculator.CrossAges([-1m, 0m, 1m]));
        Assert.Equal([null, null], TechnicalScreenCalculator.CrossAges([0m, 1m]));
    }

    [Fact]
    public void 中間缺值就忘掉先前方向_不猜有沒有交叉()
    {
        Assert.Equal([null, null, null, 0], TechnicalScreenCalculator.CrossAges([-1m, null, 1m, -1m]));
    }

    [Fact]
    public void 數值四捨五入到4位_兩線相等時不算交叉()
    {
        var values = TechnicalScreenCalculator.Calculate(
        [
            new KLineTechnicalIndicator(40m, 50m, -1m, -0.5m, -0.5m),
            new KLineTechnicalIndicator(50.00001m, 50m, 1m, 0.99999m, 0.00001m),
            new KLineTechnicalIndicator(50.12345m, 50m, 1m, 0.5m, 0.5m)
        ]);

        Assert.Null(values[1].KdCrossAge);
        Assert.Null(values[1].MacdCrossAge);
        Assert.Equal(0, values[2].KdCrossAge);
        Assert.Equal(0, values[2].MacdCrossAge);
        Assert.Equal(50.1234m, values[2].KdK);
    }

    [Fact]
    public async Task 每個可選交易日一份_數值與K線檔同一根K棒完全相同()
    {
        var (dates, trading) = SampleTrading();
        await ExportAsync(dates, trading);

        Assert.Equal(
            dates.Select(date => $"{date:yyyy-MM-dd}.json.gz"),
            Directory.GetFiles(Path.Combine(_directory, "technical")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        using var kline = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_directory, "kline", "2330.json")));
        var compared = 0;

        foreach (var date in dates)
        {
            using var document = await ReadAsync(date);
            var root = document.RootElement;

            foreach (var (section, rowsKey, fieldsKey, endKey, period) in new (string, string, string, string, KLinePeriod?)[]
            {
                ("day", "daily", "fields", "date", null),
                ("week", "weekly", "periodFields", "endDate", KLinePeriod.Week),
                ("month", "monthly", "periodFields", "endDate", KLinePeriod.Month)
            })
            {
                // 週／月 K：只能用這一天所在週期「以前」的最後一根，當期還沒走完。
                var cutoff = period is { } kind
                    ? PeriodKLineCalculator.PeriodStart(date, kind).AddDays(-1)
                    : date;
                var fields = Names(kline.RootElement.GetProperty(fieldsKey));
                var row = kline.RootElement.GetProperty(rowsKey).EnumerateArray()
                    .Last(item => DateOnly.Parse(item[Array.IndexOf(fields, endKey)].GetString()!) <= cutoff);
                var expected = Named(fields, row);
                var actual = Named(Names(root.GetProperty("fields")), root.GetProperty(section).GetProperty("2330"));

                foreach (var name in new[] { "kdK", "kdD", "macdDif", "macdSignal", "macdHistogram" })
                {
                    Assert.Equal(expected[name].GetRawText(), actual[name].GetRawText());
                    compared++;
                }
            }
        }

        Assert.Equal(dates.Length * 3 * 5, compared);
    }

    [Fact]
    public async Task 只收那一天有行情的標的_ETF不收()
    {
        var (dates, trading) = SampleTrading();
        var halted = dates[^1];
        await ExportAsync(dates, [.. trading.Where(row => row.Ticker != "1101" || row.TradingDate != halted)]);

        using var before = await ReadAsync(dates[^2]);
        using var last = await ReadAsync(halted);

        Assert.True(before.RootElement.GetProperty("day").TryGetProperty("1101", out _));

        foreach (var section in new[] { "day", "week", "month" })
        {
            Assert.True(last.RootElement.GetProperty(section).TryGetProperty("2330", out _));
            Assert.False(last.RootElement.GetProperty(section).TryGetProperty("1101", out _));
            Assert.False(last.RootElement.GetProperty(section).TryGetProperty("0050", out _));
        }
    }

    [Fact]
    public async Task 只有最新一天附上剛走完的週與月_給盤中換週換月的第一天用()
    {
        var (dates, trading) = SampleTrading();
        await ExportAsync(dates, trading);

        using var earlier = await ReadAsync(dates[0]);
        Assert.Empty(earlier.RootElement.GetProperty("closed").GetProperty("week").EnumerateObject());

        using var latest = await ReadAsync(dates[^1]);
        using var kline = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_directory, "kline", "2330.json")));
        var fields = Names(kline.RootElement.GetProperty("periodFields"));
        var weekly = kline.RootElement.GetProperty("weekly").EnumerateArray().ToArray();
        var closed = latest.RootElement.GetProperty("closed").GetProperty("week").GetProperty("2330");
        var week = latest.RootElement.GetProperty("week").GetProperty("2330");

        Assert.Equal(Named(fields, weekly[^1])["kdK"].GetRawText(), closed[0].GetRawText());
        Assert.Equal(Named(fields, weekly[^2])["kdK"].GetRawText(), week[0].GetRawText());
    }

    /// <summary>三年的平日行情；最後 5 個交易日可選，最後一天是週五。</summary>
    private static (DateOnly[] Dates, List<DailyStockTrading> Trading) SampleTrading()
    {
        var days = new List<DateOnly>();

        for (var day = new DateOnly(2024, 1, 1); day <= new DateOnly(2026, 12, 11); day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(day);
            }
        }

        var trading = new List<DailyStockTrading>();

        foreach (var (ticker, seed) in new[] { ("2330", 7), ("1101", 11), ("0050", 13) })
        {
            for (var index = 0; index < days.Count; index++)
            {
                var price = 100m + (index * seed) % 37 + index % 5;
                trading.Add(new DailyStockTrading
                {
                    TradingDate = days[index],
                    Ticker = ticker,
                    OpenPrice = price,
                    HighPrice = price + 3m,
                    LowPrice = price - 2m,
                    ClosePrice = price + 1m,
                    TradingValue = 1m,
                    TradingVolume = 100m
                });
            }
        }

        return ([.. days.TakeLast(5)], trading);
    }

    private async Task ExportAsync(DateOnly[] dates, IReadOnlyList<DailyStockTrading> trading)
    {
        var dataSet = new MarketDataSet
        {
            Stocks =
            [
                new Stock { Market = Market.Twse, Ticker = "2330", Name = "台積電" },
                new Stock { Market = Market.Twse, Ticker = "1101", Name = "台泥" },
                new Stock { Market = Market.Twse, Ticker = "0050", Name = "元大台灣50", Kind = StockKind.Etf }
            ],
            DailyTrading = trading,
            MarketIndices = [],
            PriceAdjustments = []
        };

        await StaticSiteExporter.WriteKLineExportsAsync(
            Path.Combine(_directory, "kline"), dataSet, dates, [], dates[^1], CancellationToken.None,
            technicalDirectory: Path.Combine(_directory, "technical"));
    }

    private async Task<JsonDocument> ReadAsync(DateOnly date)
    {
        await using var file = File.OpenRead(Path.Combine(_directory, "technical", $"{date:yyyy-MM-dd}.json.gz"));
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);

        return await JsonDocument.ParseAsync(gzip);
    }

    private static string[] Names(JsonElement array) => [.. array.EnumerateArray().Select(item => item.GetString()!)];

    private static Dictionary<string, JsonElement> Named(string[] fields, JsonElement row)
        => fields.Select((name, index) => (name, value: row[index])).ToDictionary(item => item.name, item => item.value);
}
