using Invest.Web.Infrastructure.MarketData.Overview;

namespace Invest.Web.Tests;

public sealed class MarketOverviewCalculatorTests
{
    [Fact]
    public void 計算指數的日漲跌幅()
    {
        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 4), ("^GSPC", 100m, 0m)),
            Snapshot(new DateOnly(2026, 9, 5), ("^GSPC", 105m, 0m))
        };

        var result = MarketOverviewCalculator.CalculateIndex(history, "^GSPC", "S&P 500");

        Assert.NotNull(result);
        Assert.Equal(105m, result!.Value);
        Assert.Equal(5m, result.DailyChangePercent);
    }

    [Fact]
    public void 只有一天資料時漲跌幅是空值而不是假造出來的零()
    {
        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 5), ("^GSPC", 105m, 0m))
        };

        var result = MarketOverviewCalculator.CalculateIndex(history, "^GSPC", "S&P 500");

        Assert.NotNull(result);
        Assert.Null(result!.DailyChangePercent);
    }

    [Fact]
    public void 完全沒有該symbol的資料時回傳空值()
    {
        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 5), ("^GSPC", 105m, 0m))
        };

        Assert.Null(MarketOverviewCalculator.CalculateIndex(history, "^VIX", "VIX 恐慌指數"));
    }

    [Fact]
    public void 去年十二月有基準價時今年漲跌幅用該基準價計算()
    {
        var history = new[]
        {
            Snapshot(new DateOnly(2025, 12, 31), ("^GSPC", 100m, 0m)),
            Snapshot(new DateOnly(2026, 9, 5), ("^GSPC", 120m, 0m))
        };

        var result = MarketOverviewCalculator.CalculateIndex(history, "^GSPC", "S&P 500");

        Assert.Equal(20m, result!.YearToDateChangePercent);
    }

    [Fact]
    public void 去年十二月沒有任何資料時今年漲跌幅是空值而不是往更早的年份找()
    {
        var history = new[]
        {
            Snapshot(new DateOnly(2024, 12, 31), ("^GSPC", 90m, 0m)),
            Snapshot(new DateOnly(2026, 9, 5), ("^GSPC", 120m, 0m))
        };

        var result = MarketOverviewCalculator.CalculateIndex(history, "^GSPC", "S&P 500");

        Assert.Null(result!.YearToDateChangePercent);
    }

    [Fact]
    public void 類股權重是成交值占合計的比例且加總為百分之百()
    {
        var symbols = new[]
        {
            new MarketOverviewSymbol("XLK", "資訊科技"),
            new MarketOverviewSymbol("XLF", "金融")
        };

        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 4), ("XLK", 100m, 300m), ("XLF", 50m, 100m)),
            Snapshot(new DateOnly(2026, 9, 5), ("XLK", 110m, 300m), ("XLF", 51m, 100m))
        };

        var result = MarketOverviewCalculator.CalculateSectors(history, symbols);

        Assert.Equal(2, result.Count);
        var xlk = result.Single(r => r.Name == "資訊科技");
        var xlf = result.Single(r => r.Name == "金融");
        Assert.Equal(75m, xlk.Weight);
        Assert.Equal(25m, xlf.Weight);
        Assert.Equal(10m, xlk.ChangePercent);
    }

    [Fact]
    public void 成交值合計為零時權重是零而不是拋出除以零的例外()
    {
        var symbols = new[] { new MarketOverviewSymbol("XLK", "資訊科技") };
        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 4), ("XLK", 100m, 0m)),
            Snapshot(new DateOnly(2026, 9, 5), ("XLK", 110m, 0m))
        };

        var result = MarketOverviewCalculator.CalculateSectors(history, symbols);

        Assert.Equal(0m, result.Single().Weight);
    }

    [Fact]
    public void 成交排行只採用資料源標記的前二十並由CSharp計算日年漲跌()
    {
        var previousYear = new DateOnly(2025, 12, 31);
        var previousDay = new DateOnly(2026, 9, 13);
        var date = new DateOnly(2026, 9, 14);
        var history = new[]
        {
            SnapshotWithTurnoverLeaders(previousYear,
                ("LEADER", 100m, 100m, false),
                ("UNMARKED", 1_000m, 9_999m, false)),
            SnapshotWithTurnoverLeaders(previousDay,
                ("LEADER", 110m, 100m, false)),
            SnapshotWithTurnoverLeaders(date,
                ("LEADER", 120m, 2_000m, true),
                ("UNMARKED", 9_999m, 99_999m, false))
        };

        var result = MarketOverviewCalculator.CalculateTurnoverLeaders(history, date);

        var leader = Assert.Single(result);
        Assert.Equal(1, leader.Rank);
        Assert.Equal("LEADER", leader.Symbol);
        Assert.Equal(2_000m, leader.TradingValue);
        Assert.Equal(9.09m, leader.DailyChangePercent);
        Assert.Equal(20m, leader.YearToDateChangePercent);
    }

    [Fact]
    public void 成交排行最多輸出二十列並依成交金額排序()
    {
        var date = new DateOnly(2026, 9, 14);
        var quotes = Enumerable.Range(1, 21)
            .Select(index => ($"LEADER{index:00}", 100m, index * 100m, true))
            .ToArray();

        var result = MarketOverviewCalculator.CalculateTurnoverLeaders(
            [SnapshotWithTurnoverLeaders(date, quotes)],
            date);

        Assert.Equal(20, result.Count);
        Assert.Equal("LEADER21", result[0].Symbol);
        Assert.Equal(1, result[0].Rank);
        Assert.DoesNotContain(result, leader => leader.Symbol == "LEADER01");
        Assert.Equal(20, result[^1].Rank);
    }

    [Fact]
    public void 美股個別指數熱絡分數同時納入技術與VIX風險且輸出0到10()
    {
        var history = BuildHistory(
            ("^GSPC", 100m, 1_000m),
            ("^VIX", 18m, 1_000m),
            ("XLK", 100m, 1_000m));

        var result = MarketOverviewCalculator.CalculateHeatAt(history, MarketOverviewCatalog.Us, new DateOnly(2026, 9, 5));

        Assert.NotNull(result.IndexHeatScores["^GSPC"]);
        Assert.InRange(result.IndexHeatScores["^GSPC"]!.Value, 0m, 10m);
    }

    [Fact]
    public void 美股綜合熱絡需要四大指數與足夠類股確認資料()
    {
        var history = BuildHistory(
            ("^DJI", 100m, 1_000m), ("^GSPC", 100m, 1_000m),
            ("^IXIC", 100m, 1_000m), ("^SOX", 100m, 1_000m),
            ("^VIX", 18m, 1_000m));
        foreach (var sector in MarketOverviewCatalog.UsSectors)
        {
            history = history
                .Select(snapshot => snapshot)
                .Concat(BuildHistory((sector.Symbol, 100m, 1_000m)))
                .GroupBy(snapshot => snapshot.TradingDate)
                .Select(group => Merge(group))
                .ToArray();
        }

        var result = MarketOverviewCalculator.CalculateHeatAt(history, MarketOverviewCatalog.Us, new DateOnly(2026, 9, 5));

        Assert.NotNull(result.CompositeHeatScore);
        Assert.NotNull(result.SectorHeatScore);
        Assert.Equal(11, result.SectorValidCount);
        Assert.Equal(4, result.IndexHeatScores.Count);
    }

    [Fact]
    public void 加密貨幣綜合熱絡包含DOGE且不需要VIX或類股熱力圖()
    {
        var history = BuildHistory(
            ("BTC-USD", 100m, 1_000m), ("ETH-USD", 100m, 1_000m),
            ("SOL-USD", 100m, 1_000m), ("DOGE-USD", 100m, 1_000m));

        var result = MarketOverviewCalculator.CalculateHeatAt(history, MarketOverviewCatalog.Crypto, new DateOnly(2026, 9, 5));

        Assert.NotNull(result.CompositeHeatScore);
        Assert.Null(result.SectorHeatScore);
        Assert.Null(result.SectorValidCount);
        Assert.Equal(3, result.IndexHeatScores.Count);
        Assert.InRange(result.CompositeHeatScore!.Value, 0m, 10m);
    }

    [Fact]
    public void 缺少VIX時美股指數熱絡分數不以假資料補值()
    {
        var history = BuildHistory(("^GSPC", 100m, 1_000m));

        var result = MarketOverviewCalculator.CalculateHeatAt(history, MarketOverviewCatalog.Us, new DateOnly(2026, 9, 5));

        Assert.Null(result.IndexHeatScores["^GSPC"]);
    }

    [Fact]
    public void 四市場名冊包含日韓與DOGE()
    {
        var symbols = MarketOverviewCatalog.All().Select(symbol => symbol.Symbol).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("^N225", symbols);
        Assert.Contains("^KS11", symbols);
        Assert.Contains("DOGE-USD", symbols);
        Assert.Equal(4, MarketOverviewCatalog.Definitions.Count);
    }

    [Fact]
    public void 日本TOPIX17代理代碼與顯示產業正確對應()
    {
        // 不能只看 ETF 代碼「長得很像」：1629 是商業／批發、1628 是運輸物流、
        // 1632 是銀行以外金融。這三個錯一個，畫面與產業確認分數都會被錯誤標示。
        Assert.Equal("1631.T", MarketOverviewCatalog.JapanSectors.Single(symbol => symbol.DisplayName == "銀行").Symbol);
        Assert.Equal("1630.T", MarketOverviewCatalog.JapanSectors.Single(symbol => symbol.DisplayName == "零售").Symbol);
        Assert.Equal("1628.T", MarketOverviewCatalog.JapanSectors.Single(symbol => symbol.DisplayName == "運輸與物流").Symbol);
    }

    [Fact]
    public void 限縮日韓市場時不會偷偷帶入美股與加密貨幣名冊()
    {
        var definitions = MarketOverviewCatalog.DefinitionsFor(["jp", "kr"]);
        var symbols = MarketOverviewCatalog.All(["jp", "kr"]);

        Assert.Equal(["jp", "kr"], definitions.Select(definition => definition.Key));
        Assert.DoesNotContain(symbols, symbol => symbol.Symbol == "^GSPC" || symbol.Symbol == "BTC-USD");
        Assert.Contains(symbols, symbol => symbol.Symbol == "^N225");
        Assert.Contains(symbols, symbol => symbol.Symbol == "^KS11");
    }

    [Fact]
    public void 盤中投影不會把昨天未更新的產業混入今天()
    {
        var date = new DateOnly(2026, 9, 14);
        var previous = date.AddDays(-1);
        var history = BuildHistoryForDefinition(MarketOverviewCatalog.Japan, previous)
            .Append(Snapshot(date,
                ("^N225", 101m, 0m),
                ("^TOPX", 102m, 0m),
                ("^JPXNK400", 103m, 0m),
                ("1622.T", 104m, 1_000m)))
            .ToArray();

        var group = MarketOverviewProjection.ToIntradayGroup(history, MarketOverviewCatalog.Japan, date);

        Assert.Equal(date.ToString("yyyy-MM-dd"), group.AsOf);
        Assert.Equal(3, group.Indices.Count);
        Assert.Single(group.Sectors);
        Assert.Equal("1622.T", group.Sectors.Single().Symbol);
        Assert.Null(group.HeatScore);
    }

    [Fact]
    public void 全部symbol日期一致時整批日期就是那一天()
    {
        var symbols = new[]
        {
            new MarketOverviewSymbol("^DJI", "道瓊工業指數"),
            new MarketOverviewSymbol("XLK", "資訊科技")
        };
        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 9), ("^DJI", 100m, 0m), ("XLK", 50m, 100m))
        };

        var result = MarketOverviewCalculator.DetermineAsOfDate(history, symbols);

        Assert.Equal(new DateOnly(2026, 9, 9), result.AsOfDate);
        Assert.Empty(result.AheadSymbols);
    }

    [Fact]
    public void 指數已經有隔天資料但類股還沒到時整批日期停在類股那一天且指數列在超前名單()
    {
        // 2026-09-11 實際發生的情境：^DJI 已經拿到 09-10，XLK 還停在 09-09。
        var symbols = new[]
        {
            new MarketOverviewSymbol("^DJI", "道瓊工業指數"),
            new MarketOverviewSymbol("XLK", "資訊科技")
        };
        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 9), ("^DJI", 100m, 0m), ("XLK", 50m, 100m)),
            Snapshot(new DateOnly(2026, 9, 10), ("^DJI", 101m, 0m))
        };

        var result = MarketOverviewCalculator.DetermineAsOfDate(history, symbols);

        Assert.Equal(new DateOnly(2026, 9, 9), result.AsOfDate);
        Assert.Equal(["^DJI"], result.AheadSymbols);
    }

    [Fact]
    public void 完全沒有任何symbol有資料時日期是空值而不是今天()
    {
        var symbols = new[] { new MarketOverviewSymbol("^DJI", "道瓊工業指數") };

        var result = MarketOverviewCalculator.DetermineAsOfDate([], symbols);

        Assert.Null(result.AsOfDate);
        Assert.Empty(result.AheadSymbols);
    }

    [Fact]
    public void 有symbol完全沒被抓到時不會拖累其他symbol的日期()
    {
        // 名冊裡有一檔從沒抓到過資料（例如新上市或格式異常），不該讓整批永遠卡住。
        var symbols = new[]
        {
            new MarketOverviewSymbol("^DJI", "道瓊工業指數"),
            new MarketOverviewSymbol("NEWX", "從沒抓到的symbol")
        };
        var history = new[]
        {
            Snapshot(new DateOnly(2026, 9, 9), ("^DJI", 100m, 0m))
        };

        var result = MarketOverviewCalculator.DetermineAsOfDate(history, symbols);

        Assert.Equal(new DateOnly(2026, 9, 9), result.AsOfDate);
        Assert.Empty(result.AheadSymbols);
    }

    [Fact]
    public void 共用原始分數快取時每個截止日的結果與逐日重算相同()
    {
        foreach (var definition in MarketOverviewCatalog.Definitions)
        {
            // 走勢要有起伏，分數才會每天不同；一路上漲的資料分不出快取拿錯天。
            var symbols = MarketOverviewCatalog.SymbolsFor(definition);
            var history = Enumerable.Range(0, 300)
                .Select(day => Snapshot(
                    new DateOnly(2026, 1, 1).AddDays(day),
                    symbols.Select((symbol, index) => (
                        symbol.Symbol,
                        Close: 100m + index + ((day * 7 + index * 13) % 23) - ((day / 9 + index) % 5) * 4m,
                        TradingValue: 1_000m + (day * 31 + index * 17) % 400)).ToArray()))
                .ToArray();
            var cache = new MarketOverviewRawScoreCache();

            var scores = new[] { 298, 299, 300 }.Select(count =>
            {
                var slice = history[..count];
                var expected = MarketOverviewProjection.ToLatestGroup(slice, definition).Group;
                var actual = MarketOverviewProjection.ToLatestGroup(slice, definition, cache).Group;
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(actual));
                return actual.HeatScore;
            }).ToArray();

            Assert.All(scores, score => Assert.NotNull(score));
            Assert.True(scores.Distinct().Count() > 1);
        }
    }

    private static MarketOverviewSnapshot[] BuildHistory(params (string Symbol, decimal Base, decimal Volume)[] symbols)
    {
        return Enumerable.Range(0, 260)
            .Select(index => Snapshot(
                new DateOnly(2025, 12, 20).AddDays(index),
                symbols.Select(symbol => (
                    symbol.Symbol,
                    Close: symbol.Base + index * 0.1m,
                    TradingValue: symbol.Volume)).ToArray()))
            .ToArray();
    }

    private static MarketOverviewSnapshot[] BuildHistoryForDefinition(
        MarketOverviewDefinition definition,
        DateOnly lastDate)
    {
        var symbols = MarketOverviewCatalog.SymbolsFor(definition)
            .Select(symbol => (symbol.Symbol, Base: 100m, Volume: 1_000m))
            .ToArray();
        return Enumerable.Range(0, 260)
            .Select(index => Snapshot(
                lastDate.AddDays(index - 259),
                symbols.Select(symbol => (
                    symbol.Symbol,
                    Close: symbol.Base + index * 0.1m,
                    TradingValue: symbol.Volume)).ToArray()))
            .ToArray();
    }

    private static MarketOverviewSnapshot Merge(IGrouping<DateOnly, MarketOverviewSnapshot> group)
    {
        var first = group.First();
        return new MarketOverviewSnapshot
        {
            TradingDate = group.Key,
            DownloadedAt = first.DownloadedAt,
            Quotes = [.. group.SelectMany(snapshot => snapshot.Quotes)]
        };
    }

    private static MarketOverviewSnapshot Snapshot(DateOnly date, params (string Symbol, decimal Close, decimal TradingValue)[] quotes)
        => new()
        {
            TradingDate = date,
            DownloadedAt = DateTimeOffset.Now,
            Quotes = [.. quotes.Select(q => new MarketOverviewQuote
            {
                Symbol = q.Symbol,
                Name = q.Symbol,
                ClosePrice = q.Close,
                TradingValue = q.TradingValue,
                TradingVolume = q.TradingValue
            })]
        };

    private static MarketOverviewSnapshot SnapshotWithTurnoverLeaders(
        DateOnly date,
        params (string Symbol, decimal Close, decimal TradingValue, bool IsTurnoverLeader)[] quotes)
        => new()
        {
            TradingDate = date,
            DownloadedAt = DateTimeOffset.Now,
            Quotes = [.. quotes.Select(q => new MarketOverviewQuote
            {
                Symbol = q.Symbol,
                Name = q.Symbol,
                ClosePrice = q.Close,
                TradingValue = q.TradingValue,
                TradingVolume = q.TradingValue,
                IsTurnoverLeader = q.IsTurnoverLeader
            })]
        };
}
