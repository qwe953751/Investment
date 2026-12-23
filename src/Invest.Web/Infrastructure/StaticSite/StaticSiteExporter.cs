using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Invest.Web.Domain.Stocks;
using Invest.Web.Domain.Indicators;
using Invest.Web.Features.Etfs.Dividends.Models;
using Invest.Web.Features.Etfs.Dividends.Services;
using Invest.Web.Features.StockTopics.Models;
using Invest.Web.Features.StockTopics.Services;
using Invest.Web.Features.MarketStructure.Models;
using Invest.Web.Features.MarketStructure.Services;
using Invest.Web.Features.TradingValueRanking.Models;
using Invest.Web.Features.TradingValueRanking.Services;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.MarketData.PeriodHistory;
using Invest.Web.Infrastructure.MarketData.EtfDividends;
using Invest.Web.Infrastructure.MarketData.Intraday;
using Invest.Web.Infrastructure.MarketData.Overview;
using Invest.Web.Infrastructure.MarketData.Turnover;
using Invest.Web.Infrastructure.MarketData.UsStocks;
using Invest.Web.Infrastructure.StockTopics;

namespace Invest.Web.Infrastructure.StaticSite;

/// <summary>
/// 把排行榜輸出成一份純靜態網站。
///
/// 網站要在「本機電腦關機時也看得到」，但排行頁是 Blazor Interactive Server，
/// 每次互動都得回伺服器算，本機不開就沒得看。與其為了這件事把整個專案改成
/// WebAssembly（行情要整包塞進瀏覽器），不如在本機把所有篩選組合先算好，
/// 輸出成靜態 JSON 丟到免費的靜態空間。
///
/// 每個「交易日 × 期間」輸出一份完整名單：不篩市場、不設門檻、不截斷筆數，
/// 每一列同時帶著兩種排行模式的排序數字。市場、門檻與模式由前端就地篩選與排序，
/// 所以門檻可以是使用者自己輸入的任意金額，不必事先為每個金額各存一份檔案。
///
/// 排行的計算仍然只有這一份 C#；前端只做「篩選、排序、編號、套顯示格式」這幾件事。
/// 這幾件事的結果都可以拿舊版由 C# 事先算好的檔案逐格比對驗證。
/// </summary>
public sealed class StaticSiteExporter(
    TradingValueRankingQueryService ranking,
    MarketStructureQueryService marketStructure,
    MarketFlagClient marketFlags,
    ListedCompanyClient listedCompanies,
    GoogleSheetTopicClient topics,
    MaterialEventStore materialEvents,
    MaterialEventClient materialEventClient,
    IntradaySnapshotPublisher snapshotPublisher,
    MarketOverviewIntradaySnapshotPublisher marketOverviewIntradayPublisher,
    MarketTurnoverSnapshotPublisher marketTurnoverPublisher,
    UsDailyQuoteStore usDailyQuotes,
    MarketOverviewStore marketOverview,
    MarketTurnoverStore marketTurnover,
    IntradayCurveStore curveStore,
    TurnoverLeaderBarStore turnoverBars,
    YahooFinanceDailyQuoteClient turnoverKLineClient,
    ILogger<StaticSiteExporter> logger,
    IConfiguration configuration,
    EtfDividendProjectionService etfDividendProjection,
    CryptoOverviewPublisher? cryptoOverviewPublisher = null,
    PeriodHistoryStore? periodHistoryStore = null,
    RevenueFilingStore? revenueFilings = null)
{
    /// <summary>
    /// 催化事件頁最多列幾則。六十天的重大訊息篩掉例行公告之後還有一千多則，
    /// 全部寫進 topics.json 會讓每一個開族群頁的人多下載幾百 KB，
    /// 而那一頁本來就是由新到舊看，翻到第四百則的人不存在。
    /// </summary>
    private const int MaxCatalystEvents = 400;

    /// <summary>
    /// 與排行頁上的按鈕一致。
    /// </summary>
    private static readonly int[] PeriodDayOptions = [1, 5, 10, 20, 60];

    /// <summary>
    /// 門檻按鈕的金額，單位為萬元（平均每日）。使用者也可以直接輸入任意金額。
    /// </summary>
    private static readonly int[] ThresholdOptionsInTenThousand = [0, 10_000, 100_000, 1_000_000];

    /// <summary>跟回補指令同一個節流間隔，避免被 Yahoo 判定成異常流量。</summary>
    private const int TurnoverLeaderKLineRequestDelayMilliseconds = 250;

    /// <summary>data 分支還沒有日 K 的上榜股（每日流程還沒跑到的新面孔），發布時最多現場補幾檔。</summary>
    private const int TurnoverLeaderKLineFetchLimit = 40;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,

        // 不轉義中文。轉義後檔案會膨脹三倍，而且用編輯器打開完全看不懂。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions EtfDividendJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task<StaticSiteExportReport> ExportAsync(
        string outputDirectory,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var dataDirectory = Path.Combine(outputDirectory, "data");
        Directory.CreateDirectory(dataDirectory);

        var dataSet = await ranking.GetDataSetAsync(cancellationToken);
        var tradingDates = dataSet.DailyTrading
            .Select(trading => trading.TradingDate)
            .Distinct()
            .Order()
            .ToArray();

        var selectableDates = RankingDates.Selectable(tradingDates);
        var structureByDate = await marketStructure.CalculateAllCloseAsync(cancellationToken);
        var fileCount = 0;
        var marketHeatHistory = new List<MarketHeatChartExport>();
        var marketTradingTurnovers = ToMarketTradingTurnovers(dataSet);

        // 族群熱度只做最新一個基準日。這一版的族群分類是「現在這一份」，
        // 拿今天的名單回頭套三個月前的行情，算出來的是一份從來沒存在過的歷史，
        // 而且每個交易日各存一份會讓 topics.json 變成幾百份檔案。
        var latestRankings = new Dictionary<int, TradingValueRankingResult>();

        var kLineFileCount = 0;
        var etfFileCount = 0;
        var tdrFileCount = 0;
        var usKLineFileCount = 0;
        var marketIndexKLineWritten = false;

        if (tradingDates.Length > 0 && selectableDates.Count > 0)
        {
            // 權息事件跟著資料集走，跟排行表的漲跌用同一份。
            // MA240 會使用顯示區間以前的收盤，所以那一份本來就涵蓋整段可用歷史，
            // 不是只有畫面上的三個月。
            kLineFileCount = await WriteKLineExportsAsync(
                Path.Combine(dataDirectory, "kline"),
                dataSet,
                selectableDates,
                dataSet.PriceAdjustments,
                tradingDates[^1],
                cancellationToken,
                periodHistoryStore,
                Path.Combine(dataDirectory, "technical"));

            etfFileCount = await WriteEtfExportsAsync(
                Path.Combine(dataDirectory, "etf"),
                dataSet,
                selectableDates,
                cancellationToken);

            tdrFileCount = await WriteTdrExportsAsync(
                Path.Combine(dataDirectory, "tdr"),
                dataSet,
                selectableDates,
                cancellationToken);

            // 指數檔保留完整可用歷史；前端仍只畫三個月，盤中替換當日棒時
            // 才能用足夠的前序收盤重算 MA240。
            var marketIndexStartDate = dataSet.MarketIndices.Count > 0
                ? dataSet.MarketIndices.Min(day => day.TradingDate)
                : selectableDates[0].AddMonths(-DailyKLineSelector.DefaultMonths);

            marketIndexKLineWritten = await WriteMarketIndexKLineExportAsync(
                Path.Combine(dataDirectory, "kline", "market-indexes.json"),
                dataSet,
                marketIndexStartDate,
                selectableDates[^1],
                cancellationToken);
        }

        // 美股回補存在獨立的 data/imports-us，不能混進台股成交值排行；但資產持倉
        // 點名稱仍需要真實 OHLC。只在輸出 K 線時讀這份快取，各 ticker 以自己最新
        // 的交易日為尾端，不拿台股日期或只有 close 的 Supabase 副本硬湊 K 棒。
        var usSnapshots = await usDailyQuotes.LoadAllAsync(cancellationToken);

        usKLineFileCount = await WriteUsKLineExportsAsync(
            Path.Combine(dataDirectory, "kline"),
            usSnapshots,
            cancellationToken);

        var assetCatalogCount = await WriteAssetCatalogAsync(
            Path.Combine(dataDirectory, "asset-catalog.json"),
            dataSet,
            usSnapshots,
            cancellationToken);

        if (tradingDates.Length > 0)
        {
            // 停止交易（停牌）的標的在交易所的日行情裡整列消失。現行公司名單用來分辨「停牌」與「終止上市」；
            // 抓不到就只認官方已公告恢復買賣日的（寧可漏標長期停牌，不誤標已終止上市），不讓匯出失敗。
            var listed = await listedCompanies.TryGetListedTickersAsync(cancellationToken);
            var suspensions = TradingSuspensionBuilder.Build(
                dataSet,
                listed,
                selectableDates.Count > 0 ? selectableDates[0] : null);

            progress?.Report(
                $"停止交易的標的：目前 {suspensions.Count(item => item.IsOngoing)} 檔"
                + (listed is null ? "（現行公司名單沒讀到，只認官方已公告恢復買賣日的，長期停牌這次暫時漏標）" : string.Empty)
                + $"，近期區間共 {suspensions.Count} 段");

            await WriteLatestQuotesAsync(
                Path.Combine(dataDirectory, "quotes-latest.json"),
                dataSet,
                tradingDates[^1],
                suspensions,
                cancellationToken);

            await WriteSuspensionsAsync(
                Path.Combine(dataDirectory, "suspensions.json"),
                suspensions,
                tradingDates[^1],
                cancellationToken);
        }

        progress?.Report(
            $"已寫出 {kLineFileCount} 檔台股最近三個月還原權息日 K 資料"
            + (etfFileCount > 0 ? $"、{etfFileCount} 個 ETF 交易日資料" : string.Empty)
            + (tdrFileCount > 0 ? $"、{tdrFileCount} 個 TDR 交易日資料" : string.Empty)
            + (usKLineFileCount > 0 ? $"、{usKLineFileCount} 檔美股原始日 K 資料" : string.Empty)
            + $"、{assetCatalogCount} 檔持倉名冊"
            + (marketIndexKLineWritten ? "，以及指數 K 線資料" : string.Empty));

        // 一律換算成台北時間，不要用這台機器的時區。
        // 這個值同時決定畫面上的「本快照產生於」與下面查交易限制用的日期；
        // runner 忘了設 TZ 而落在 UTC 時，台北的早上八點會被當成前一天，
        // 拿到的處置股名單就差一天。
        var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
        var generatedAt = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);

        // 這份快照的版本號。資料檔、CSS 與 JS 的網址都會帶上它：
        // 重新發佈後版本號一變，網址跟著變，瀏覽器手上的舊檔就自動失效。
        var version = generatedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        // 配息資料只讀 data branch 的既有觀測，不在網站 export 階段向交易所發請求。
        // 配息檔獨立於每日行情檔，明確輸出 null 金額供前端區分「待公告」與數值 0。
        var dividendRoot = Environment.GetEnvironmentVariable("ETF_DIVIDENDS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(dividendRoot))
            dividendRoot = Path.Combine("data", "imports-etf-dividends");
        var dividendStore = new EtfDividendStore(Path.GetFullPath(dividendRoot));
        var taipeiDate = DateOnly.FromDateTime(generatedAt.DateTime);
        var dividendPayload = await etfDividendProjection.BuildAsync(dividendStore, taipeiDate, cancellationToken);
        var dividendBytes = JsonSerializer.SerializeToUtf8Bytes(dividendPayload, EtfDividendJsonOptions);
        var dividendHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dividendBytes)).ToLowerInvariant();
        await File.WriteAllBytesAsync(Path.Combine(dataDirectory, "etf-dividends.json"), dividendBytes, cancellationToken);
        var dividendManifest = EtfDividendProjectionService.ToManifest(dividendPayload, dividendHash, dividendPayload.BatchId);
        fileCount++;

        var marketStructureDirectory = Path.Combine(dataDirectory, "market-structure");
        Directory.CreateDirectory(marketStructureDirectory);

        // 每個基準日互不相干，平行算；結果依日期順序收回來，輸出與逐日計算逐位元組相同。
        // 先算一次最後一天，把共用的歷史索引建好再分頭進行。
        if (selectableDates.Count > 0)
        {
            await ranking.GetRankingAsync(new RankingQuery { PeriodDays = 1, EndDate = selectableDates[^1] }, cancellationToken);
        }

        var heatByDate = new MarketHeatChartExport?[selectableDates.Count];
        var filesByDate = new int[selectableDates.Count];
        var latestByPeriod = new System.Collections.Concurrent.ConcurrentDictionary<int, TradingValueRankingResult>();
        var completedDates = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, selectableDates.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
            async (index, cancellationToken) =>
        {
            var date = selectableDates[index];

            // 這個交易日往回總共有幾天可用，決定了哪些期間算得出來。
            var historyLength = tradingDates.Count(tradingDate => tradingDate <= date);

            // 市場結構與單日比較各自一個檔：畫面只在需要時下載，換日不必連同用不到的資料整包抓。
            if (structureByDate.GetValueOrDefault(date) is { } structure)
            {
                await WriteJsonAsync(
                    Path.Combine(marketStructureDirectory, $"{date:yyyy-MM-dd}.json"),
                    structure,
                    cancellationToken);
                filesByDate[index]++;
            }

            foreach (var periodDays in PeriodDayOptions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 完整名單：不篩市場、不設門檻、不截斷。模式固定成成交熱度，
                // 因為兩種模式的差別只在排序，而排序交給前端做。
                var query = new RankingQuery
                {
                    PeriodDays = periodDays,
                    EndDate = date,
                    Mode = RankingMode.TradingHeat,
                    Market = MarketFilter.All,
                    MinimumAverageDailyTradingValue = 0m,
                    TopCount = int.MaxValue
                };

                var key = $"{periodDays}-{date:yyyy-MM-dd}";
                var result = await ranking.GetRankingAsync(query, cancellationToken);

                if (date == selectableDates[^1])
                {
                    latestByPeriod[periodDays] = result;
                }

                if (periodDays == 1)
                {
                    if (result.MarketHeat is { } heat)
                    {
                        heatByDate[index] = ToMarketHeatChartExport(heat, dataSet, marketTradingTurnovers);
                    }

                    var comparisons = new List<SingleComparisonExport>(PeriodDayOptions.Length);

                    foreach (var singlePeriodDays in PeriodDayOptions)
                    {
                        var singleResult = await ranking.GetRankingAsync(
                            query with
                            {
                                PeriodDays = singlePeriodDays,
                                ComparisonMode = RankingComparisonMode.SingleDay
                            },
                            cancellationToken);

                        comparisons.Add(ToSingleComparisonExport(
                            singlePeriodDays,
                            historyLength,
                            singleResult));
                    }

                    foreach (var comparison in comparisons)
                    {
                        await WriteGzipJsonAsync(
                            Path.Combine(dataDirectory, $"single-{comparison.PeriodDays}-{date:yyyy-MM-dd}.json.gz"),
                            comparison,
                            cancellationToken);
                        filesByDate[index]++;
                    }
                }

                await WriteGzipJsonAsync(
                    Path.Combine(dataDirectory, key + ".json.gz"),
                    ToExport(key, periodDays, historyLength, result),
                    cancellationToken);

                filesByDate[index]++;
            }

            progress?.Report($"{date:yyyy-MM-dd} 完成（{Interlocked.Increment(ref completedDates)}/{selectableDates.Count} 天）");
        });

        fileCount += filesByDate.Sum();
        marketHeatHistory.AddRange(heatByDate.OfType<MarketHeatChartExport>());
        foreach (var periodDays in PeriodDayOptions)
        {
            if (latestByPeriod.TryGetValue(periodDays, out var latest))
            {
                latestRankings[periodDays] = latest;
            }
        }

        // 交易限制放在 manifest 而不是每日資料檔裡：兩個交易所都只回「現在誰被限制」，
        // 沒有歷史查詢，所以它是一份當下的狀態，跟哪個基準日無關。盤中與盤後共用同一份。
        var dispositions = await marketFlags.GetCurrentAsync(
            DateOnly.FromDateTime(generatedAt.Date), cancellationToken);

        var alteredTrading = await marketFlags.GetAlteredTradingAsync(cancellationToken);

        progress?.Report($"處置中的個股：{dispositions.Count} 檔，全額交割：{alteredTrading.Count} 檔");

        var turnoverCalibration = await LoadTurnoverCalibrationAsync(
            OfficialTurnover.ByDate(dataSet), cancellationToken);

        var intradayCdnExport = await ToIntradayCdnExportAsync(cancellationToken);

        MarketStructureExport? marketStructureExport = null;
        var latestMarketStructure = structureByDate.Values.LastOrDefault();
        if (latestMarketStructure is not null)
        {
            const string relativePath = "data/market-structure/latest.json";
            await WriteJsonAsync(
                Path.Combine(marketStructureDirectory, "latest.json"),
                latestMarketStructure,
                cancellationToken);
            marketStructureExport = new MarketStructureExport(
                relativePath,
                latestMarketStructure.TradeDate.ToString("yyyy-MM-dd"),
                intradayCdnExport?.BaseUrl,
                latestMarketStructure.RulesVersion);
            progress?.Report(
                $"已寫出 {latestMarketStructure.TradeDate:yyyy-MM-dd} 市場結構，"
                + $"上市 {latestMarketStructure.Twse.DisplayName}、上櫃 {latestMarketStructure.Tpex.DisplayName}");
        }

        await WriteJsonAsync(
            Path.Combine(outputDirectory, "manifest.json"),
            new ManifestExport(
                // 靜態網站沒有伺服器可以問「這份資料多新」，所以把產生時間寫進檔案裡。
                generatedAt.ToString("yyyy-MM-dd HH:mm"),
                version,
                tradingDates.Length,
                tradingDates.Length > 0 ? tradingDates[^1].ToString("yyyy/MM/dd") : "—",
                dataSet.Stocks.Count,
                ToThresholdExports(),
                [.. selectableDates.Select(date => date.ToString("yyyy-MM-dd"))],
                ToMarketIndexExports(dataSet, selectableDates),
                [.. marketHeatHistory],
                ToMarketIndexYearStartExports(dataSet, tradingDates),
                ToScheduleExport(),
                ToSupabaseExport(),
                intradayCdnExport,
                await ToMarketOverviewIntradayCdnExportAsync(cancellationToken),
                await ToMarketTurnoverCdnExportAsync(cancellationToken),
                ToDispositionExports(dispositions),
                [.. alteredTrading],
                ToCurveExport(turnoverCalibration),
                ToAccelerationExport(),
                marketStructureExport,
                dividendManifest,
                CryptoOverviewCdn: cryptoOverviewPublisher is not null && await cryptoOverviewPublisher.HasPublishedAsync(cancellationToken)
                    ? new CryptoOverviewCdnExport(cryptoOverviewPublisher.BaseUrl!) : null),
            cancellationToken);

        await WriteMarketOverviewAsync(dataDirectory, cancellationToken);

        var revenueAnnouncementReport = await WriteRevenueAnnouncementsAsync(
            dataDirectory,
            selectableDates.Count > 0 ? selectableDates[0].AddMonths(-3) : null,
            cancellationToken);
        progress?.Report(revenueAnnouncementReport);

        var topicReport = await WriteTopicsAsync(
            dataDirectory,
            latestRankings,
            selectableDates.Count > 0 ? selectableDates[^1] : null,
            tradingDates,
            dataSet.Stocks.Where(stock => stock.IsActive && stock.Kind == StockKind.CommonStock
                    && stock.Market is Market.Twse or Market.Tpex)
                .Select(stock => stock.Ticker).ToHashSet(StringComparer.Ordinal),
            cancellationToken);

        progress?.Report(topicReport);

        var assetNames = await WriteEmbeddedAssetsAsync(outputDirectory, version, cancellationToken);
        progress?.Report($"已寫出頁面檔案：{string.Join("、", assetNames)}");

        return new StaticSiteExportReport(outputDirectory, fileCount, selectableDates.Count, tradingDates.Length);
    }

    private sealed record MarketStructureExport(
        string CloseFile,
        string TradeDate,
        string? IntradayBaseUrl,
        string RulesVersion);

    /// <summary>
    /// 市場切換總覽（美股／日股／韓股／加密貨幣）的指數、產業熱力圖與風險指數，寫成 data/market-overview.json，
    /// 並把收盤市場整批到齊的歷史交易日各自寫成 data/market-overview-{market}-{date}.json，
    /// 供前端「交易日選擇器」瀏覽過去的資料。跟族群分類一樣是附加功能：抓不到資料就寫一份
    /// 帶 warning 的空殼檔，讓前端分得清「還沒發佈」與「這次沒抓到」，絕不能讓它擋掉整份
    /// 排行榜發布。
    ///
    /// 美股、日股、韓股有歷史檔／選擇器；加密貨幣是 24/7 市場，前端只顯示最後完整 UTC 日。
    /// </summary>
    private async Task WriteMarketOverviewAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        MarketOverviewGroup? us = null;
        MarketOverviewGroup? japan = null;
        MarketOverviewGroup? korea = null;
        MarketOverviewGroup? crypto = null;

        try
        {
            var history = await marketOverview.LoadAllAsync(cancellationToken);
            var turnoverHistory = await marketTurnover.LoadAllAsync(cancellationToken);

            if (history.Count == 0)
            {
                warnings.Add("尚未回補市場總覽資料（data/imports-overview 是空的）。");
            }
            else
            {
                var rawScores = new MarketOverviewRawScoreCache();
                foreach (var definition in MarketOverviewCatalog.Definitions)
                {
                    var result = ToGroupExport(history, definition, turnoverHistory, rawScores);
                    var label = definition.Key switch
                    {
                        "us" => "美股指數／VIX／類股 ETF",
                        "jp" => "日股指數／日經波動率／產業 ETF",
                        "kr" => "韓股指數／VKOSPI／產業代表標的",
                        _ => "加密貨幣"
                    };
                    AppendAsOfMismatchWarning(warnings, label, result.AheadSymbols, result.Export.AsOf);

                    switch (definition.Key)
                    {
                        case "us":
                            us = result.Export;
                            break;
                        case "jp":
                            japan = result.Export;
                            break;
                        case "kr":
                            korea = result.Export;
                            break;
                        case "crypto":
                            crypto = result.Export;
                            break;
                    }

                    if (!definition.IsCrypto)
                    {
                        var dates = await WriteMarketOverviewHistoryAsync(
                            dataDirectory,
                            history,
                            turnoverHistory,
                            definition,
                            rawScores,
                            cancellationToken);

                        switch (definition.Key)
                        {
                            case "us" when us is not null:
                                us = us with { Dates = dates };
                                break;
                            case "jp" when japan is not null:
                                japan = japan with { Dates = dates };
                                break;
                            case "kr" when korea is not null:
                                korea = korea with { Dates = dates };
                                break;
                        }
                    }
                }

                await WriteMarketOverviewKLineExportsAsync(
                    Path.Combine(dataDirectory, "kline"),
                    history,
                    cancellationToken);

                await WriteTurnoverLeaderKLineExportsAsync(
                    Path.Combine(dataDirectory, "kline"),
                    turnoverHistory,
                    cancellationToken);
            }
        }
        catch (Exception exception)
        {
            warnings.Add($"讀取市場總覽資料時發生錯誤：{exception.Message}");
        }

        await WriteJsonAsync(
            Path.Combine(dataDirectory, "market-overview.json"),
            new MarketOverviewExport(warnings, us, japan, korea, crypto),
            cancellationToken);
    }

    /// <summary>
    /// 指數已經有更新資料、但同一組裡其餘標的還沒到齊時，把「哪些超前、目前停在哪一天」
    /// 寫成一句人看得懂的警告，附加進 market-overview.json 既有的 warnings 陣列——
    /// 這是 2026-09-11 那次事故最終想要的「跳異常通知」的資料面版本；操作面的通知
    /// 走 <c>verify-us-freshness</c> 的 site_alerts（見 Program.cs 該指令的說明），
    /// 兩者互為備援，不是同一件事重複做兩次：這裡保證「畫面本身」一定自我一致，
    /// 那邊保證「有人會被通知」。
    /// </summary>
    private static void AppendAsOfMismatchWarning(
        List<string> warnings,
        string groupLabel,
        IReadOnlyList<string> aheadSymbols,
        string? asOf)
    {
        if (aheadSymbols.Count == 0)
        {
            return;
        }

        warnings.Add(
            $"{groupLabel}：{string.Join('、', aheadSymbols)} 已經有比 {asOf ?? "（沒有資料）"} 更新的資料，"
            + "但其餘標的還沒到齊，畫面維持在整批到齊的那一天。");
    }

    private static (MarketOverviewGroup Export, IReadOnlyList<string> AheadSymbols) ToGroupExport(
        IReadOnlyList<MarketOverviewSnapshot> history,
        MarketOverviewDefinition definition,
        IReadOnlyList<MarketTurnoverSnapshot> turnoverHistory,
        MarketOverviewRawScoreCache rawScores)
    {
        var result = MarketOverviewProjection.ToLatestGroup(history, definition, rawScores);
        var asOf = result.Group.AsOf is { Length: > 0 } value
            && DateOnly.TryParse(value, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : (DateOnly?)null;
        return (
            MarketTurnoverProjection.Apply(result.Group, turnoverHistory, definition.Key, asOf),
            result.AheadSymbols);
    }

    /// <summary>
    /// 收盤市場總覽整批到齊的歷史交易日，各自寫成 data/market-overview-{market}-{date}.json
    /// （形狀跟 market-overview.json 的 <c>us</c> 欄位相同），供交易日選擇器瀏覽過去的資料；
    /// 同時把可選日期清單（近 <see cref="RankingDates.SelectableTradingDayCount"/> 個交易日、
    /// 整批到齊的那幾天）寫回傳出去，讓 <see cref="WriteMarketOverviewAsync"/> 併進 market-overview.json。
    ///
    /// 「整批到齊」用跟即時面板同一套判斷（<see cref="MarketOverviewCalculator.DetermineAsOfDate"/>），
    /// 逐一往回看候選日期，只收「這天真的是那次計算出的 AsOfDate」的日子——這樣選擇器上
    /// 每一天都保證是自我一致的完整快照，不會選到「指數到了、類股沒到」的半吊子日期。
    /// </summary>
    private async Task<IReadOnlyList<string>> WriteMarketOverviewHistoryAsync(
        string dataDirectory,
        IReadOnlyList<MarketOverviewSnapshot> history,
        IReadOnlyList<MarketTurnoverSnapshot> turnoverHistory,
        MarketOverviewDefinition definition,
        MarketOverviewRawScoreCache rawScores,
        CancellationToken cancellationToken)
    {
        var allSymbols = MarketOverviewCatalog.SymbolsFor(definition);

        // 原本用「120 日曆日」篩選，跟台股日期選擇器的 RankingDates.SelectableTradingDayCount
        // （120 交易日）算法不同，同樣掛「120」實際可選天數卻少了三分之一（遇到週末／休市）。
        // 改成共用 RankingDates.Selectable，兩邊選擇器看到的可選範圍才會對齊。
        var candidateDates = RankingDates.Selectable(history.Select(snapshot => snapshot.TradingDate));

        var qualifyingDates = new List<DateOnly>();

        foreach (var candidate in candidateDates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = history.Where(snapshot => snapshot.TradingDate <= candidate).ToArray();
            var result = MarketOverviewCalculator.DetermineAsOfDate(slice, allSymbols);

            if (result.AsOfDate != candidate)
            {
                continue;
            }

            qualifyingDates.Add(candidate);
            var (export, _) = ToGroupExport(slice, definition, turnoverHistory, rawScores);

            await WriteJsonAsync(
                Path.Combine(dataDirectory, $"market-overview-{definition.Key}-{candidate:yyyy-MM-dd}.json"),
                export,
                cancellationToken);
        }

        return [.. qualifyingDates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))];
    }

    /// <summary>
    /// 市場切換總覽的每個 symbol（指數／VIX／類股 ETF／幣種／成交排行標的）各自的三個月日 K，
    /// 寫法照抄 <see cref="WriteUsKLineExportsAsync"/>：檔名沿用 symbol 本身，
    /// 前端點指數／類股／幣種小卡時走既有的 toggleKLine／data/kline 管線，不必另建一套。
    /// </summary>
    private static async Task<int> WriteMarketOverviewKLineExportsAsync(
        string directory,
        IReadOnlyList<MarketOverviewSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        var rows = snapshots
            .SelectMany(snapshot => snapshot.Quotes.Select(quote => new DailyStockTrading
            {
                TradingDate = snapshot.TradingDate,
                Ticker = quote.Symbol,
                OpenPrice = quote.OpenPrice,
                HighPrice = quote.HighPrice,
                LowPrice = quote.LowPrice,
                ClosePrice = quote.ClosePrice,
                TradingValue = quote.TradingValue,
                TradingVolume = quote.TradingVolume
            }))
            .ToArray();

        if (rows.Length == 0)
        {
            return 0;
        }

        Directory.CreateDirectory(directory);
        var count = 0;

        foreach (var trading in rows
            .GroupBy(row => row.Ticker, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ticker = trading.Key;
            var endDate = trading.Max(row => row.TradingDate);
            var startDate = endDate.AddMonths(-DailyKLineSelector.DefaultMonths);
            var points = DailyKLineCalculator.Calculate(
                trading,
                [],
                ticker,
                startDate,
                endDate,
                endDate);

            if (points.Count == 0)
            {
                continue;
            }

            var marketCode = MarketOverviewTickerMarket(ticker);
            var export = new KLineExport(
                marketCode,
                marketCode == "US" ? "raw-us-daily" : "raw-market-overview-daily",
                endDate.ToString("yyyy-MM-dd"),
                0,
                [.. points.Select(point => new KLineBarExport(
                    point.TradingDate.ToString("yyyy-MM-dd"),
                    RoundKLine(point.Open),
                    RoundKLine(point.High),
                    RoundKLine(point.Low),
                    RoundKLine(point.Close),
                    RoundKLine(point.PreviousClose),
                    RoundKLine(point.Ma5),
                    RoundKLine(point.Ma10),
                    RoundKLine(point.Ma20),
                    RoundKLine(point.Ma60),
                    RoundKLine(point.Ma240),
                    RoundKLine(point.TradingVolume)))]);

            await WriteJsonAsync(
                Path.Combine(directory, ticker + ".json"),
                WithPeriods(WithIndicators(export), trading, ticker, endDate),
                cancellationToken);
            count++;
        }

        return count;
    }

    /// <summary>
    /// 成交排行 2026-09-19 發現的 K 線缺口：<see cref="WriteMarketOverviewKLineExportsAsync"/>
    /// 只覆蓋指數／VIX／類股 ETF 這份固定名冊，<see cref="WriteUsKLineExportsAsync"/> 也只認
    /// imports-us 的固定持倉；排行前 20 的個股（imports-turnover 快照）落在兩份名冊之外，
    /// 快照本身也只留 <see cref="MarketTurnoverRow.LastPrice"/>，沒有 OHLC，畫不出 K 線。
    ///
    /// 日 K 讀 data 分支的 <see cref="TurnoverLeaderBarStore"/>（美股、日韓每日流程更新）。
    /// 已經被上面兩個既有匯出涵蓋的指數／類股／美股持倉不重複寫。
    /// </summary>
    private async Task<int> WriteTurnoverLeaderKLineExportsAsync(
        string directory,
        IReadOnlyList<MarketTurnoverSnapshot> turnoverHistory,
        CancellationToken cancellationToken)
    {
        if (turnoverHistory.Count == 0)
        {
            return 0;
        }

        Directory.CreateDirectory(directory);

        var missingSymbols = turnoverHistory
            .SelectMany(snapshot => snapshot.Rows)
            .GroupBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Symbol: group.Key, Name: group.First().Name))
            .Where(item => NeedsTurnoverLeaderKLineRewrite(Path.Combine(directory, item.Symbol + ".json"), item.Symbol))
            .OrderBy(item => item.Symbol, StringComparer.Ordinal)
            .ToArray();

        var count = 0;
        var fetched = 0;
        var canFetch = true;
        var skipped = new List<string>();

        foreach (var (symbol, name) in missingSymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var bars = await turnoverBars.LoadAsync(MarketOverviewTickerMarket(symbol), symbol, cancellationToken);

            if (bars.Count == 0)
            {
                if (!canFetch || fetched >= TurnoverLeaderKLineFetchLimit)
                {
                    skipped.Add(symbol);
                    continue;
                }

                fetched++;
                try
                {
                    bars = TurnoverLeaderBarStore.From(await turnoverKLineClient.GetDailyTimeSeriesAsync(symbol, name, cancellationToken));
                }
                catch (YahooFinanceRateLimitedException)
                {
                    // 發布不等限流：這次先略過，每日流程會把它補進 data 分支。
                    canFetch = false;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "排行標的 {Symbol} K 線補齊失敗。", symbol);
                }

                await Task.Delay(TurnoverLeaderKLineRequestDelayMilliseconds, cancellationToken);
                if (bars.Count == 0)
                {
                    skipped.Add(symbol);
                    continue;
                }
            }

            // 存檔會一直累積，網站只取最近兩年，檔案大小才不會跟著長。
            var firstDate = bars[^1].Date.AddYears(-2);
            var trading = bars
                .Where(bar => bar.Date >= firstDate)
                .Select(bar => new DailyStockTrading
                {
                    TradingDate = bar.Date,
                    Ticker = symbol,
                    OpenPrice = bar.Open,
                    HighPrice = bar.High,
                    LowPrice = bar.Low,
                    ClosePrice = bar.Close,
                    TradingValue = decimal.Round(bar.Close * bar.Volume, 0),
                    TradingVolume = bar.Volume
                })
                .ToArray();

            var endDate = trading[^1].TradingDate;
            var startDate = endDate.AddMonths(-DailyKLineSelector.DefaultMonths);
            var points = DailyKLineCalculator.Calculate(trading, [], symbol, startDate, endDate, endDate);

            if (points.Count > 0)
            {
                var marketCode = MarketOverviewTickerMarket(symbol);
                var export = new KLineExport(
                    marketCode,
                    marketCode == "US" ? "raw-us-daily" : "raw-market-overview-daily",
                    endDate.ToString("yyyy-MM-dd"),
                    0,
                    [.. points.Select(point => new KLineBarExport(
                        point.TradingDate.ToString("yyyy-MM-dd"),
                        RoundKLine(point.Open),
                        RoundKLine(point.High),
                        RoundKLine(point.Low),
                        RoundKLine(point.Close),
                        RoundKLine(point.PreviousClose),
                        RoundKLine(point.Ma5),
                        RoundKLine(point.Ma10),
                        RoundKLine(point.Ma20),
                        RoundKLine(point.Ma60),
                        RoundKLine(point.Ma240),
                        RoundKLine(point.TradingVolume)))]);

                await WriteJsonAsync(Path.Combine(directory, symbol + ".json"), WithPeriods(WithIndicators(export), trading, symbol, endDate), cancellationToken);
                count++;
            }
        }

        if (skipped.Count > 0)
        {
            Console.WriteLine($"::warning::{skipped.Count} 檔海外上榜股這次沒有 K 線：{string.Join(", ", skipped.Take(20))}。每日流程會補進 data 分支。");
        }

        return count;
    }

    /// <summary>
    /// 2026-09-20 發現舊版把排行標的的 K 線寫成前端不認識的 <c>raw-turnover-leader-daily</c>，
    /// 且 <c>.KQ</c>（韓國 KOSDAQ）被誤判成美股；兩者都需要覆寫既有檔案，不能只靠
    /// <see cref="File.Exists"/> 判斷「已經寫過就跳過」。
    /// </summary>
    private static bool NeedsTurnoverLeaderKLineRewrite(string path, string symbol)
    {
        if (!File.Exists(path))
        {
            return true;
        }

        var expectedMarket = MarketOverviewTickerMarket(symbol);
        var expectedAdjustment = expectedMarket == "US" ? "raw-us-daily" : "raw-market-overview-daily";

        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var market = root.TryGetProperty("market", out var marketElement) ? marketElement.GetString() : null;
            var adjustmentMethod = root.TryGetProperty("adjustmentMethod", out var adjustmentElement)
                ? adjustmentElement.GetString()
                : null;

            return market != expectedMarket || adjustmentMethod != expectedAdjustment
                || !root.TryGetProperty("weeks", out _) || !root.TryGetProperty("months", out _);
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static string MarketOverviewTickerMarket(string ticker)
        => ticker.EndsWith(".T", StringComparison.Ordinal)
            ? "JP"
            : ticker.EndsWith(".KS", StringComparison.Ordinal) || ticker.EndsWith(".KQ", StringComparison.Ordinal)
                ? "KR"
                : ticker.EndsWith("-USD", StringComparison.Ordinal)
                    ? "CRYPTO"
                    : "US";

    private async Task<IReadOnlyDictionary<string, int>?> PreviousTopicRanksAsync(
        TopicMapping mapping,
        TradingValueRankingResult current,
        int periodDays,
        CancellationToken cancellationToken)
    {
        if (!current.HasSufficientData || current.PreviousPeriodEnd is not { } previousEnd)
        {
            return null;
        }

        var previous = await ranking.GetRankingAsync(
            new RankingQuery
            {
                PeriodDays = periodDays,
                EndDate = previousEnd,
                Mode = RankingMode.TradingHeat,
                Market = MarketFilter.All,
                MinimumAverageDailyTradingValue = 0m,
                TopCount = int.MaxValue
            },
            cancellationToken);

        if (!previous.HasSufficientData)
        {
            return null;
        }

        return TopicHeatCalculator.Calculate(mapping, previous)
            .Rows
            .Select((row, index) => (row.TopicId, Rank: index + 1))
            .ToDictionary(item => item.TopicId, item => item.Rank, StringComparer.Ordinal);
    }

    /// <summary>
    /// 族群分類與各期間的族群熱度，全部寫成一份 data/topics.json。
    ///
    /// 檔案只放數字與必要字串，顯示格式（百分比、億元、名次）一律交給前端，作法比照 RowExport。
    /// 讀不到 Supabase 族群來源時仍然會寫出一份空的檔案並帶著警告文字：
    /// 前端才分得出「還沒發佈這個功能」與「這次沒抓到分類」，不必去猜 404 的意思。
    /// </summary>
    private async Task<string> WriteTopicsAsync(
        string dataDirectory,
        IReadOnlyDictionary<int, TradingValueRankingResult> rankings,
        DateOnly? baseDate,
        IReadOnlyList<DateOnly> tradingDates,
        IReadOnlySet<string> newsTickers,
        CancellationToken cancellationToken)
    {
        TopicCatalog catalog;

        try
        {
            catalog = await topics.GetCatalogAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            // 族群是附加功能。抓分類失敗絕不能讓整份排行榜發不出去。
            catalog = new TopicCatalog { Warnings = [$"讀取族群分類時發生錯誤：{exception.Message}"] };
        }

        var active = catalog.Active;
        var newsDates = baseDate is { } end ? tradingDates.Where(day => day <= end).ToArray() : [];
        var (rawEvents, confirmedEmptyDates) = await LoadMaterialEventsAsync(active, baseDate, newsDates, cancellationToken);

        var news = active is null ? null
            : TopicNewsHeatCalculator.Calculate(rawEvents, active, newsDates, newsTickers, confirmedEmptyDates);
        var newsScores = news?.Topics.ToDictionary(item => item.Key, item => item.Value.Score, StringComparer.Ordinal);

        var periods = new List<TopicPeriodExport>();

        if (active is not null)
        {
            foreach (var (periodDays, ranking) in rankings.OrderBy(entry => entry.Key))
            {
                var heat = TopicHeatCalculator.Calculate(active, ranking, newsScores);
                var marketHeat = news is null ? heat : TopicHeatCalculator.Calculate(active, ranking, newsScores, 0m);
                var marketRanks = marketHeat.Rows.Select((row, index) => (row.TopicId, Rank: index + 1))
                    .ToDictionary(item => item.TopicId, item => item.Rank, StringComparer.Ordinal);
                var comparisons = news is null ? null : TopicHeatCalculator.NewsWeights
                    .SelectMany(weight =>
                    {
                        var result = weight == 0m ? marketHeat
                            : weight == TopicHeatCalculator.NewsWeight ? heat
                            : TopicHeatCalculator.Calculate(active, ranking, newsScores, weight);
                        return result.Rows.Select((row, index) => (row.TopicId, Comparison: new TopicHeatComparison(
                            weight, Round(row.CompositeScore, 4), Round(row.FundWeight, 4),
                            Round(row.BreadthWeight, 4), row.NewsWeight, index + 1, marketRanks[row.TopicId] - (index + 1))));
                    })
                    .ToLookup(item => item.TopicId, item => item.Comparison, StringComparer.Ordinal);

                // 族群名次變化沿用個股排行的口徑：前一個相同長度的觀察區間名次 − 本期名次。
                // 熱度結果只保留本期，所以這裡用同一個基準日再查一次前期，避免前端拿不同
                // 長度的期間硬湊出一個看似合理、其實沒有意義的變化值。
                var previousRanks = await PreviousTopicRanksAsync(
                    active,
                    ranking,
                    periodDays,
                    cancellationToken);

                periods.Add(new TopicPeriodExport(
                    periodDays,
                    heat.HasSufficientData,
                    heat.Message,
                    RankingFormatter.ToPeriodText(heat.PeriodStart, heat.PeriodEnd),
                    [.. heat.Rows.Select(row => ToExport(
                        row,
                        previousRanks is not null
                            && previousRanks.TryGetValue(row.TopicId, out var previousRank)
                                ? previousRank - marketRanks[row.TopicId]
                                : null,
                        comparisons?[row.TopicId].ToArray()))]));
            }
        }

        // 排行榜那一格的大題材／當前題材只算顯示中的那一版：
        // 版本一的樹幾乎沒有成員，算出來會有八成的股票是空白。
        var attributions = active is null
            ? []
            : TopicAttributionResolver.Resolve(active);

        var mappings = catalog.Mappings
            .Select(mapping => new TopicMappingExport(
                mapping.Version,
                mapping.Label,
                mapping.Description,
                mapping.Topics.Count(topic => topic.Source == TopicSource.Tree),
                mapping.Topics.Count(topic => topic.Source == TopicSource.Concept),
                mapping.Links.Select(link => link.Ticker).Distinct(StringComparer.Ordinal).Count(),
                mapping.Links.Count,
                [.. mapping.Topics.Select(ToExport)]))
            .ToArray();

        // 「有出現在排行上」用的是所有期間的聯集。最長那一段就是這裡能看到的最寬視窗，
        // 一檔股票要連這段時間都沒交易，才有資格被說成可能已經不在上市櫃了。
        var tradedTickers = rankings.Values
            .SelectMany(ranking => ranking.Rows.Select(row => row.Ticker))
            .ToHashSet(StringComparer.Ordinal);

        // 族群成員的名字原本只從概念股分頁來，因為當初的成員也只有那裡有。
        // 補分類加進來的成員沒有出現在那份分頁上，名字得從排行資料補，
        // 否則畫面上那幾百檔只會剩一串代號，複判的時候根本看不出是哪家公司。
        var stockNames = new Dictionary<string, string>(catalog.StockNames, StringComparer.Ordinal);

        foreach (var row in rankings.Values.SelectMany(ranking => ranking.Rows))
        {
            if (row.Name.Length > 0)
            {
                stockNames.TryAdd(row.Ticker, row.Name);
            }
        }

        var staleMembers = active is null
            ? []
            : TopicMemberAudit.Find(active, stockNames, tradedTickers);

        var topicIdByName = active?.Topics
            .GroupBy(topic => topic.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Id, StringComparer.Ordinal)
            ?? [];

        var catalystEvents = active is null || baseDate is not { } today
            ? []
            : CatalystEventBuilder.Build(rawEvents, active, stockNames, today, MaxCatalystEvents);

        logger.LogInformation(
            "催化事件：讀到 {Raw} 則重大訊息，篩出 {Built} 則掛在族群上的事件，{Topics} 個族群有新聞熱度。",
            rawEvents.Count,
            catalystEvents.Count,
            newsScores?.Count ?? 0);

        await WriteJsonAsync(
            Path.Combine(dataDirectory, "topics.json"),
            new TopicsExport(
                baseDate?.ToString("yyyy-MM-dd") ?? "—",
                catalog.ActiveVersion,
                TopicHeatCalculator.FundWeight,
                TopicHeatCalculator.BreadthWeight,
                TopicHeatCalculator.NewsWeight,
                catalog.Warnings,
                mappings,
                stockNames,
                [.. attributions.Select(item => new TopicAttributionExport(
                    item.Ticker,
                    item.BigTopicId,
                    item.BigTopicName,
                    item.CurrentTopicId,
                    item.CurrentTopicName,
                    item.TopicCount))],
                [.. catalog.PendingMerges],
                catalog.MultiNodeConcepts,
                staleMembers,
                TopicMemberAudit.CheckedOn,
                [.. catalog.ProvisionalMembers.Select(item => new TopicProvisionalExport(
                    item.Ticker,
                    stockNames.GetValueOrDefault(item.Ticker, string.Empty),
                    item.TopicId,
                    item.TopicName,
                    item.IndustryCode,
                    item.Industry))],
                [.. catalystEvents.Select(item => new TopicEventExport(
                    item.Date.ToString("yyyy-MM-dd"),
                    item.Ticker,
                    item.StockName,
                    item.Subject,
                    item.CatalystType,
                    item.Materiality,
                    newsTickers.Contains(item.Ticker) ? TopicNewsHeatCalculator.EventPoints(item.CatalystType) : null,
                    news?.Contributions.GetValueOrDefault(item.Ticker) is { } contribution
                        && contribution.Event.AnnouncedOn == item.Date && contribution.Event.Subject == item.Subject
                            ? contribution.Points : null,
                    item.TopicNames,
                    [.. item.TopicNames.Select(name => topicIdByName.GetValueOrDefault(name))],
                    item.Status))],
                periods,
                news?.Topics,
                news?.Contributions.ToDictionary(item => item.Key, item => new TopicNewsSourceExport(
                    item.Value.Event.AnnouncedOn, item.Value.Event.AnnouncedTime,
                    item.Value.EffectiveDate, item.Value.Event.Subject, item.Value.Points), StringComparer.Ordinal)),
            cancellationToken);

        // 排行榜的族群欄只用得到大題材／當前題材這一小塊，但 topics.json 連五個期間的
        // 成員明細一起將近 2 MB。為了畫兩行字讓每一個開排行榜的人都下載那麼多東西太重，
        // 所以另外寫一份薄的；族群頁自己要看熱度時才去讀完整那份。
        await WriteJsonAsync(
            Path.Combine(dataDirectory, "topic-attributions.json"),
            new TopicAttributionsExport(
                catalog.ActiveVersion,
                [.. attributions.Select(item => new TopicAttributionExport(
                    item.Ticker,
                    item.BigTopicId,
                    item.BigTopicName,
                    item.CurrentTopicId,
                    item.CurrentTopicName,
                    item.TopicCount))]),
            cancellationToken);

        if (catalog.IsEmpty)
        {
            return "族群分類讀不到，topics.json 寫出空的資料，族群頁會顯示尚無資料";
        }

        var report = mappings.Select(mapping =>
            $"{mapping.Label} {mapping.TreeTopicCount} 個階層節點、"
            + $"{mapping.ConceptTopicCount} 個樹外概念、{mapping.LinkCount} 筆股票對應");

        return "族群分類：" + string.Join("；", report);
    }

    private async Task<string> WriteRevenueAnnouncementsAsync(
        string dataDirectory,
        DateOnly? since,
        CancellationToken cancellationToken)
    {
        // 只讀 data 分支的申報紀錄，匯出時不連公開資訊觀測站：那裡連不上時不能擋住當天收盤資料的發布。
        // 申報紀錄由 sync-revenue-filings 另外更新。
        IReadOnlyList<MonthlyRevenueAnnouncement> material = [];
        RevenueFilingCoverage? coverage = null;
        IReadOnlyList<MonthlyRevenueAnnouncement> filings = [];

        if (since is { } start)
        {
            try
            {
                material = MopsMonthlyRevenueAnnouncementParser.Parse(
                    await materialEvents.LoadRevenueAnnouncementsSinceAsync(start, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                logger.LogWarning("讀取 MOPS 重大訊息的營收公告失敗；興櫃公司不會顯示公告日期。");
            }

            if (revenueFilings is not null)
            {
                try
                {
                    coverage = await revenueFilings.LoadCoverageAsync(cancellationToken);
                    filings = await revenueFilings.LoadFirstFilingsAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
                {
                    coverage = null;
                    logger.LogWarning(exception, "營收申報快取無法讀取；K 線不會顯示營收公告日期。");
                }
            }
        }

        var export = BuildRevenueAnnouncements(since, coverage, filings, material);
        await WriteJsonAsync(Path.Combine(dataDirectory, "revenue-announcements.json"), export, cancellationToken);

        return export.Available
            ? $"已輸出 {export.Events.Count} 筆 MOPS 月營收公告日期。"
            : "MOPS 月營收公告日期不可用；K 線不會使用推估日期。";
    }

    /// <summary>
    /// 由已存的官方申報組出 K 線標記。涵蓋範圍不足時明確輸出 unavailable，不拿不完整的歷史充數：
    /// 缺了前面的月份，日後的更正會被誤當成首次公告。
    /// </summary>
    internal static RevenueAnnouncementsExport BuildRevenueAnnouncements(
        DateOnly? since,
        RevenueFilingCoverage? coverage,
        IReadOnlyList<MonthlyRevenueAnnouncement> filings,
        IReadOnlyList<MonthlyRevenueAnnouncement> material)
    {
        // 先備齊完整上個月，讓月中起點以前的首次申報參與去重；不能把後來更正當首次公告。
        var revenueStart = since is { } date ? new DateOnly(date.Year, date.Month, 1).AddMonths(-1) : default;

        if (since is not { } start || coverage?.CompleteThrough is not { } through || coverage.Since > revenueStart)
        {
            return new RevenueAnnouncementsExport(
                1, "MOPS", since?.ToString("yyyy-MM-dd"), false, "官方公告資料目前無法取得。", []);
        }

        var filingKeys = filings.Select(item => (item.Ticker, item.Month)).ToHashSet();
        var visible = filings
            .Where(item => item.Month >= revenueStart && item.AnnouncedOn >= start)
            .Concat(material.Where(item => !filingKeys.Contains((item.Ticker, item.Month))))
            .OrderBy(item => item.AnnouncedOn)
            .ThenBy(item => item.Ticker, StringComparer.Ordinal);

        return new RevenueAnnouncementsExport(
            1,
            "MOPS",
            start.ToString("yyyy-MM-dd"),
            true,
            $"上市櫃使用官方 F22 申報紀錄，已查到 {through:yyyy-MM-dd}；興櫃僅有已取得的官方重大訊息，歷史日期尚未全量涵蓋。",
            [.. visible.Select(item => new RevenueAnnouncementExport(
                item.Ticker,
                item.Month.ToString("yyyy-MM"),
                item.AnnouncedOn.ToString("yyyy-MM-dd"),
                item.AnnouncedTime?.ToString("HH:mm:ss")))]);
    }

    private static TopicExport ToExport(Topic topic) => new(
        topic.Id,
        topic.Name,
        topic.Source == TopicSource.Tree ? "tree" : "concept",
        topic.Category switch
        {
            TopicCategory.Narrative => "narrative",
            TopicCategory.Group => "group",
            TopicCategory.Ecosystem => "ecosystem",
            _ => "fixed"
        },
        topic.Depth,
        topic.ParentIds,
        topic.ChildIds,
        topic.Aliases,
        topic.LinkedTopicId,
        topic.NeedsReview ? true : null,
        topic.MappingNote,
        topic.SourceConcepts,
        topic.DirectTickers,
        topic.Paths);

    private static TopicHeatExport ToExport(
        TopicHeatRow row, int? rankChange = null, TopicHeatComparison[]? comparisons = null) => new(
        row.TopicId,
        rankChange,
        RoundSignificant(row.FundRawShare),
        Round(row.FundScore, 2),
        Round(row.BreadthScore, 2),
        Round(row.WeightedPriceChangeRate, 8),
        Round(row.BreadthAdjustedPriceReactionRate, 8),
        Round(row.NewsScore, 2),
        Round(row.CompositeScore, 2),
        Round(row.FundWeight, 4),
        Round(row.BreadthWeight, 4),
        Round(row.NewsWeight, 4),
        row.MemberCount,
        row.QuotedCount,
        row.TopRankedCount,
        row.RisingCount,
        Round(row.ParticipationRate, 4),
        Round(row.RisingRate, 4),
        Round(row.DispersionRate, 4),
        Round(row.SingleStockPenalty, 4),
        [.. row.Members.Select(member => new TopicMemberExport(
            member.Ticker,
            member.Name.Length == 0 ? null : member.Name,
            member.Market.Length == 0 ? null : member.Market,
            member.MarketShare is null ? null : RoundSignificant(member.MarketShare.Value),
            Round(member.PriceChangeRate, 8),
            member.Rank,
            Round(member.DailyPriceChangeRate),
            Round(member.WeeklyPriceChangeRate),
            Round(member.MonthlyPriceChangeRate),
            member.MonthlyFromListing))],
        comparisons);

    private static decimal Round(decimal value, int digits) => Math.Round(value, digits);

    private static decimal? Round(decimal? value, int digits)
        => value is { } number ? Math.Round(number, digits) : null;

    /// <summary>
    /// 頁面本身（HTML / CSS / JS）以內嵌資源的方式跟著組件走，
    /// 這樣不論從哪個工作目錄執行 export 都找得到。
    ///
    /// index.html 裡的 CSS 與 JS 網址會被補上版本號。少了這一步，
    /// 瀏覽器可能拿到新的 index.html 卻配上快取裡的舊 site.js，
    /// 畫面就會是「新版頁面、舊版按鈕、抓不到資料」。
    /// </summary>
    private static async Task<IReadOnlyList<string>> WriteEmbeddedAssetsAsync(
        string outputDirectory,
        string version,
        CancellationToken cancellationToken)
    {
        const string prefix = "Invest.Web.Infrastructure.StaticSite.Assets.";

        var assembly = typeof(StaticSiteExporter).GetTypeInfo().Assembly;
        var written = new List<string>();

        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var fileName = resourceName[prefix.Length..];
            if (fileName is "asset-performance-ui.js" or "stock-review.js" or "stock-review.css") continue;
            var path = Path.Combine(outputDirectory, fileName);

            await using var source = assembly.GetManifestResourceStream(resourceName)!;

            if (fileName == "index.html")
            {
                using var reader = new StreamReader(source);
                var html = await reader.ReadToEndAsync(cancellationToken);

                await File.WriteAllTextAsync(
                    path,
                    html.Replace("\"site.css\"", $"\"site.css?v={version}\"")
                        .Replace("\"site.js\"", $"\"site.js?v={version}\"")
                        .Replace("\"hint.js\"", $"\"hint.js?v={version}\""),
                    cancellationToken);
            }
            else if (fileName == "site.js")
            {
                using var reader = new StreamReader(source);
                await using var uiSource = assembly.GetManifestResourceStream(prefix + "asset-performance-ui.js")!;
                using var uiReader = new StreamReader(uiSource);
                await using var reviewSource = assembly.GetManifestResourceStream(prefix + "stock-review.js")!;
                using var reviewReader = new StreamReader(reviewSource);
                await File.WriteAllTextAsync(path,
                    Invest.Web.Features.Assets.Services.AssetPerformanceFormulas.BrowserModule()
                    + await reviewReader.ReadToEndAsync(cancellationToken) + "\n"
                    + await reader.ReadToEndAsync(cancellationToken) + "\n"
                    + await uiReader.ReadToEndAsync(cancellationToken), cancellationToken);
            }
            else if (fileName == "site.css")
            {
                using var reader = new StreamReader(source);
                await using var reviewCss = assembly.GetManifestResourceStream(prefix + "stock-review.css")!;
                using var reviewReader = new StreamReader(reviewCss);
                await File.WriteAllTextAsync(path, await reader.ReadToEndAsync(cancellationToken) + "\n"
                    + await reviewReader.ReadToEndAsync(cancellationToken), cancellationToken);
            }
            else
            {
                await using var target = File.Create(path);
                await source.CopyToAsync(target, cancellationToken);
            }

            written.Add(fileName);
        }

        return written;
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
    }

    /// <summary>
    /// 排行檔（期間 × 交易日、單日比較）事先 gzip。內容與 <see cref="WriteJsonAsync{T}"/> 逐位元組相同，
    /// 只是存成壓縮檔：GitHub Pages 以 application/gzip 原樣送出、不帶 Content-Encoding，
    /// 由 site.js 的 decodeStaticJson() 解壓。一份約 1 MB 的檔案壓完約 180 KB，
    /// 網站才裝得下 120 個基準日 × 5 個期間 × 2 類檔案（期間檔、單日比較檔）（Pages 上限 1 GB）。
    /// </summary>
    private static async Task WriteGzipJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        await using var file = File.Create(path);
        await using var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
        await JsonSerializer.SerializeAsync(gzip, value, JsonOptions, cancellationToken);
    }

    /// <summary>
    /// 資金加速排的是量比，前期排名要用前期自己的量比，所以要「本期 + 前期 + 20 日基準」三段；
    /// 成交熱度只需要兩段。同一份檔案要餵兩種模式，所以兩邊的可用狀態都要寫進去。
    /// </summary>
    private static RankingExport ToExport(
        string key,
        int periodDays,
        int historyLength,
        TradingValueRankingResult result)
    {
        var accelerationDays = periodDays * 2 + TradingValueRankingCalculator.BaselineDays;
        var accelerationAvailable = historyLength >= accelerationDays;
        var currentPeriodDays = result.CurrentPeriodDays > 0
            ? result.CurrentPeriodDays
            : result.PeriodDays;

        return new RankingExport(
            key,
            result.HasSufficientData,
            result.InsufficientDataMessage,
            accelerationAvailable,
            accelerationAvailable
                ? null
                : TradingValueRankingResult
                    .InsufficientData(periodDays, RankingMode.CapitalAcceleration, historyLength, accelerationDays)
                    .InsufficientDataMessage,
            RankingFormatter.ToPeriodText(result.CurrentPeriodStart, result.CurrentPeriodEnd),
            RankingFormatter.ToPeriodText(result.PreviousPeriodStart, result.PreviousPeriodEnd),
            result.HasSufficientData
                ? RankingFormatter.ToBillionText(result.MarketTotalTradingValue / currentPeriodDays, 0)
                : "—",
            ToMarketHeatExport(result.MarketHeat),
            [.. result.Rows.Select(ToExport)], RankingSortOrders.RulesVersion, result.CurrentLiquidityFloor,
            result.Rows.Any(row => row.VolumeRatio is not null));
    }

    private static SingleComparisonExport ToSingleComparisonExport(
        int periodDays,
        int historyLength,
        TradingValueRankingResult result)
    {
        var accelerationDays = 1 + periodDays + TradingValueRankingCalculator.BaselineDays;
        var accelerationAvailable = historyLength >= accelerationDays;

        return new SingleComparisonExport(
            periodDays,
            result.HasSufficientData,
            result.InsufficientDataMessage,
            accelerationAvailable,
            accelerationAvailable
                ? null
                : TradingValueRankingResult
                    .InsufficientData(
                        periodDays,
                        RankingMode.CapitalAcceleration,
                        historyLength,
                        accelerationDays,
                        RankingComparisonMode.SingleDay)
                    .InsufficientDataMessage,
            RankingFormatter.ToPeriodText(result.CurrentPeriodStart, result.CurrentPeriodEnd),
            RankingFormatter.ToPeriodText(result.PreviousPeriodStart, result.PreviousPeriodEnd),
            [.. result.Rows.Select(row => new SingleRowExport(
                row.Ticker,
                Math.Round(row.PreviousAverageDailyTradingValue),
                Round(row.TradingValueChangeRate),
                RoundRatio(row.VolumeRatio),
                RoundRatio(row.PreviousVolumeRatio),
                RoundSignificant(row.MarketShareChange), row.PreviousAccelerationSortOrder))],
            RankingSortOrders.RulesVersion, result.CurrentLiquidityFloor);
    }

    private static MarketHeatExport? ToMarketHeatExport(MarketHeatMetrics? heat)
        => heat is null
            ? null
            : new MarketHeatExport(
                heat.TradingDate.ToString("yyyy-MM-dd"),
                Round(heat.Score),
                Round(heat.ShortTrendScore),
                Round(heat.BreadthScore),
                Round(heat.VolumeScore),
                Round(heat.IndexDailyChangePercent),
                Round(heat.IndexWeeklyChangePercent),
                heat.UpCount,
                heat.DownCount,
                heat.FlatCount,
                heat.ComparedStockCount,
                Round(heat.MarketTurnover),
                Round(heat.PreviousMarketTurnover),
                Round(heat.MarketTurnoverChange),
                Round(heat.MarketTurnoverChangeRate),
                Round(heat.AverageMarketTurnover),
                Round(heat.VolumeRatio),
                [.. heat.PreviousDays.Select(day => new MarketHeatHistoryExport(
                    day.TradingDate.ToString("yyyy-MM-dd"),
                    Round(day.Score)))]);

    private static MarketHeatChartExport ToMarketHeatChartExport(
        MarketHeatMetrics heat,
        MarketDataSet dataSet,
        IReadOnlyDictionary<(DateOnly TradingDate, Domain.Stocks.Market Market), decimal> marketTradingTurnovers)
    {
        var day = dataSet.MarketIndices.FirstOrDefault(item => item.TradingDate == heat.TradingDate);
        var twse = day?.Quotes.FirstOrDefault(index => index.Market == Domain.Stocks.Market.Twse);
        var tpex = day?.Quotes.FirstOrDefault(index => index.Market == Domain.Stocks.Market.Tpex);

        return new MarketHeatChartExport(
            heat.TradingDate.ToString("yyyy-MM-dd"),
            Round(heat.Score),
            Round(heat.VolumeRatio),
            Round(twse?.Value),
            marketTradingTurnovers.TryGetValue(
                (heat.TradingDate, Domain.Stocks.Market.Twse),
                out var twseTurnover)
                ? Round(twseTurnover)
                : null,
            Round(tpex?.Value),
            marketTradingTurnovers.TryGetValue(
                (heat.TradingDate, Domain.Stocks.Market.Tpex),
                out var tpexTurnover)
                ? Round(tpexTurnover)
                : null);
    }

    private static IReadOnlyDictionary<(DateOnly TradingDate, Domain.Stocks.Market Market), decimal>
        ToMarketTradingTurnovers(MarketDataSet dataSet)
    {
        var stockMarkets = dataSet.Stocks.ToDictionary(
            stock => stock.Ticker,
            stock => stock.Market,
            StringComparer.Ordinal);

        return dataSet.DailyTrading
            .Where(row => row.TradingValue > 0 && stockMarkets.ContainsKey(row.Ticker))
            .GroupBy(row => (row.TradingDate, Market: stockMarkets[row.Ticker]))
            .ToDictionary(
                group => group.Key,
                group => group.Sum(row => row.TradingValue));
    }

    /// <summary>
    /// 一列只寫數字，顯示文字由前端套用格式。
    ///
    /// 這裡本來連文字都先格式化好，但一份檔案要裝下全市場兩千檔，
    /// 帶著文字的話單檔就將近 1 MB，可選的交易日一多整包網站就撐不住。
    /// 只留數字後單檔大約四分之一，交易日才放得下三個月。
    ///
    /// 名次與名次變化也不在這裡：它們會隨著市場與門檻篩選改變，只能等前端篩完才算得出來。
    /// </summary>
    private static RowExport ToExport(StockRankingRow row) => new(
        row.Ticker,
        row.Name,
        RankingFormatter.ToMarketKey(row.Market),
        Math.Round(row.AverageDailyTradingValue),
        Math.Round(row.PreviousAverageDailyTradingValue),
        Round(row.TradingValueChangeRate),
        RoundRatio(row.VolumeRatio),
        RoundRatio(row.PreviousVolumeRatio),
        RoundSignificant(row.MarketShare),
        RoundSignificant(row.MarketShareChange),
        Round(row.DailyPriceChangeRate),
        Round(row.WeeklyPriceChangeRate),
        row.WeeklyBaselineClosePrice,
        row.ClosePrice, row.AccelerationSortOrder, row.PreviousAccelerationSortOrder, row.CloseDate, row.CarriedClose,
        Round(row.MonthlyPriceChangeRate), row.MonthlyFromListing ? true : null);

    /// <summary>
    /// 比率算出來會帶著 28 位小數，整包 JSON 因此膨脹一倍。
    /// 這些數字只拿來排序，不拿來顯示（顯示文字另外給），八位小數綽綽有餘。
    /// </summary>
    private static decimal Round(decimal value) => Math.Round(value, 8);

    private static decimal? Round(decimal? value) => value is { } number ? Round(number) : null;

    /// <summary>
    /// 量比是「幾倍」等級的數字（多半落在 0.1 ~ 20），四位小數只供顯示；排序另用 C# decimal 序位，
    /// 而且比八位小數短一半——一份檔案有近兩千列，每個位數都要乘上兩千。
    /// </summary>
    private static decimal? RoundRatio(decimal? value)
        => RankingNumericPrecision.Ratio(value);

    /// <summary>
    /// 市佔率是萬分之一等級的小數，固定八位小數只剩兩三位有效數字，
    /// 四捨五入後再套顯示格式會和排行頁差一個位數（0.00 % 變成 0.01 %）。
    /// 改用有效位數，小數字保留精度，大數字也不會變長。
    /// </summary>
    private static decimal RoundSignificant(decimal value, int significantDigits = 8)
        => RankingNumericPrecision.Significant(value, significantDigits);

    /// <summary>
    /// 門檻按鈕的文字。單位就是表格上那一欄「平均每日成交值」，
    /// 用 <see cref="RankingFormatter"/> 產生，前端不自己換算單位。
    /// </summary>
    private static IReadOnlyList<ThresholdExport> ToThresholdExports()
        => [.. ThresholdOptionsInTenThousand.Select(threshold => new ThresholdExport(
            threshold,
            RankingFormatter.ToThresholdText(threshold * 10_000m)))];

    /// <summary>
    /// 指數與交易日綁定，不放進期間排行 JSON，避免同一個交易日的兩個期間重複保存。
    /// 前端只需要四個數字，市場 enum 在這裡轉成固定欄位名稱，避免把 C# enum 整數暴露給靜態頁。
    /// </summary>
    private static IReadOnlyList<MarketIndexExport> ToMarketIndexExports(
        MarketDataSet dataSet,
        IReadOnlyList<DateOnly> tradingDates)
    {
        var byDate = dataSet.MarketIndices.ToDictionary(entry => entry.TradingDate);

        return [.. tradingDates.Select(date =>
        {
            byDate.TryGetValue(date, out var day);
            var twse = day?.Quotes.FirstOrDefault(index => index.Market == Domain.Stocks.Market.Twse);
            var tpex = day?.Quotes.FirstOrDefault(index => index.Market == Domain.Stocks.Market.Tpex);

            // 這一天的指數缺了，年初至今就要一起留白。
            // YearToDateChangePercent 會往回找最近一天有值的收盤，
            // 照著印會變成「指數 —、今年 +12.3%」——右邊那個數字是前幾天的，
            // 但畫面上看起來跟正常的一模一樣，錯了也沒人會發現。
            return new MarketIndexExport(
                date.ToString("yyyy-MM-dd"),
                twse?.Value,
                twse?.ChangePercent,
                twse is null
                    ? null
                    : MarketIndexPerformanceCalculator.YearToDateChangePercent(
                        dataSet.MarketIndices,
                        date,
                        Domain.Stocks.Market.Twse),
                tpex?.Value,
                tpex?.ChangePercent,
                tpex is null
                    ? null
                    : MarketIndexPerformanceCalculator.YearToDateChangePercent(
                        dataSet.MarketIndices,
                        date,
                        Domain.Stocks.Market.Tpex));
        })];
    }

    /// <summary>
    /// 盤中若資料庫還沒套用年初漲幅欄位，前端可以用這份年初基準暫時降級計算，
    /// 但正式的盤中欄位仍由收集器使用同一個 C# 計算器寫入。
    /// </summary>
    private static IReadOnlyList<MarketIndexYearStartExport> ToMarketIndexYearStartExports(
        MarketDataSet dataSet,
        IReadOnlyList<DateOnly> tradingDates)
    {
        var years = tradingDates
            .Select(date => date.Year)
            .Distinct()
            .Order();

        return [.. years.Select(year =>
        {
            var throughDate = new DateOnly(year - 1, 12, 31);
            var twse = dataSet.MarketIndices
                .Where(day => day.TradingDate <= throughDate)
                .OrderByDescending(day => day.TradingDate)
                .Select(day => day.Quotes.FirstOrDefault(index => index.Market == Domain.Stocks.Market.Twse))
                .FirstOrDefault(index => index is not null && index.Value > 0m);
            var tpex = dataSet.MarketIndices
                .Where(day => day.TradingDate <= throughDate)
                .OrderByDescending(day => day.TradingDate)
                .Select(day => day.Quotes.FirstOrDefault(index => index.Market == Domain.Stocks.Market.Tpex))
                .FirstOrDefault(index => index is not null && index.Value > 0m);

            return new MarketIndexYearStartExport(
                year.ToString(CultureInfo.InvariantCulture),
                twse?.Value,
                tpex?.Value);
        })];
    }

    /// <summary>
    /// 每檔標的一份 K 線檔，避免使用者只看一檔卻先下載整個市場。
    ///
    /// 日 K 輸出範圍從最舊可選基準日往前三個月開始，切換歷史基準日時仍有完整圖形；
    /// MA 則由計算器使用更早的有效收盤，不要求那些舊資料也具備完整 OHLC。
    ///
    /// 週 K、月 K 由同一份逐日還原序列彙整，輸出可得的全部歷史（不依基準日截斷）：
    /// 前端要替「還沒走完的最後一根」重算均線，需要前面每個週期的收盤。
    /// 檔案格式是 <see cref="KLineSchemaVersion"/> 版的位置陣列，欄位名稱只寫一次
    /// （見 <see cref="KLineDailyFields"/>、<see cref="KLinePeriodFields"/>），網站容量才放得下週／月 K。
    /// </summary>
    internal static async Task<int> WriteKLineExportsAsync(
        string directory,
        MarketDataSet dataSet,
        IReadOnlyList<DateOnly> selectableDates,
        IReadOnlyList<StockPriceAdjustment> adjustments,
        DateOnly adjustmentThroughDate,
        CancellationToken cancellationToken,
        PeriodHistoryStore? historyStore = null,
        string? technicalDirectory = null)
    {
        if (selectableDates.Count == 0)
        {
            return 0;
        }

        Directory.CreateDirectory(directory);
        var technicalScreens = technicalDirectory is null ? null : new TechnicalScreenExports(selectableDates);
        var startDate = selectableDates[0].AddMonths(-DailyKLineSelector.DefaultMonths);
        var endDate = selectableDates[^1];
        var klineMarketDates = dataSet.DailyTrading.Select(row => row.TradingDate).Distinct().Order().ToArray();
        var historyCalendar = historyStore is null ? null : await historyStore.LoadCalendarAsync(cancellationToken);
        // 新交易日以正式 data 為準；摘要來源暫時失敗，不應讓較舊日期清單阻止日行情發布。
        var coverageDates = (historyCalendar ?? []).Concat(klineMarketDates)
            .Where(date => date <= adjustmentThroughDate).Distinct().Order().ToArray();
        var eventsByTicker = adjustments
            .Where(item => item.EffectiveDate <= adjustmentThroughDate)
            .GroupBy(item => item.Ticker, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var kindsByTicker = dataSet.Stocks.ToDictionary(
            stock => stock.Ticker,
            stock => stock.Kind,
            StringComparer.Ordinal);
        var marketsByTicker = dataSet.Stocks.ToDictionary(
            stock => stock.Ticker,
            stock => stock.Market,
            StringComparer.Ordinal);
        var count = 0;

        foreach (var trading in dataSet.DailyTrading
            .GroupBy(row => row.Ticker, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ticker = trading.Key;
            kindsByTicker.TryGetValue(ticker, out var kind);
            marketsByTicker.TryGetValue(ticker, out var market);
            var adjustmentMethod = KLineAdjustmentMethod(kind, market);

            // 所有台股標的（普通股、ETF、TDR、興櫃）都用官方參考價與官方事件表還原，
            // 沒有事件的標的 tickerEvents 就是空的，K 線等於原始價。
            var tickerEvents = eventsByTicker.TryGetValue(ticker, out var foundEvents)
                ? foundEvents
                : [];
            // 還原倍率只算一次，日、週、月 K 吃同一份逐日序列。
            var adjustedRows = DailyKLineCalculator.AdjustedRows(
                trading,
                tickerEvents,
                ticker,
                adjustmentThroughDate);
            var points = DailyKLineCalculator.Calculate(adjustedRows, startDate, endDate);

            if (points.Count == 0)
            {
                continue;
            }

            var history = historyStore is null ? null : await historyStore.LoadAsync(ticker, cancellationToken);
            var rawTrading = trading.OrderBy(row => row.TradingDate).ToArray();
            var weeks = PeriodKLineHistoryMerger.Merge(
                PeriodKLineCalculator.Calculate(adjustedRows, KLinePeriod.Week), rawTrading,
                coverageDates, history, KLinePeriod.Week, tickerEvents, adjustmentThroughDate);
            var months = PeriodKLineHistoryMerger.Merge(
                PeriodKLineCalculator.Calculate(adjustedRows, KLinePeriod.Month), rawTrading,
                coverageDates, history, KLinePeriod.Month, tickerEvents, adjustmentThroughDate);
            var dailyIndicators = KLineTechnicalIndicatorCalculator.Calculate(
                adjustedRows.Where(row => row.State != AdjustedRowState.Rejected).ToArray(),
                row => row.High, row => row.Low, row => row.Close);
            var indicatorDates = adjustedRows.Where(row => row.State != AdjustedRowState.Rejected)
                .Select(row => row.TradingDate).ToArray();
            var dailyByDate = indicatorDates.Select((date, index) => (date, value: dailyIndicators[index]))
                .ToDictionary(item => item.date, item => item.value);
            var weekIndicators = KLineTechnicalIndicatorCalculator.Calculate(
                weeks, row => row.High, row => row.Low, row => row.Close);
            var monthIndicators = KLineTechnicalIndicatorCalculator.Calculate(
                months, row => row.High, row => row.Low, row => row.Close);

            var export = new KLineFileExport(
                KLineSchemaVersion,
                "TW",
                adjustmentMethod,
                adjustmentThroughDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                tickerEvents.Length,
                KLineDailyFields,
                KLinePeriodFields,
                [.. points.Select(point => KLineDailyRow(point, dailyByDate[point.TradingDate]))],
                [.. weeks.Select((point, index) => KLinePeriodRow(point, weekIndicators[index]))],
                [.. months.Select((point, index) => KLinePeriodRow(point, monthIndicators[index]))]);

            await WriteJsonAsync(
                Path.Combine(directory, ticker + ".json"),
                export,
                cancellationToken);
            count++;

            // ETF 子頁沒有條件篩選，不必佔檔案。
            if (kind != StockKind.Etf)
            {
                technicalScreens?.Add(
                    ticker,
                    trading.Select(row => row.TradingDate).ToHashSet(),
                    [.. points.Select(point => point.TradingDate)],
                    indicatorDates,
                    dailyIndicators,
                    weeks,
                    weekIndicators,
                    months,
                    monthIndicators);
            }
        }

        if (technicalScreens is not null)
        {
            Directory.CreateDirectory(technicalDirectory!);

            foreach (var (date, export) in technicalScreens.Build())
            {
                await WriteGzipJsonAsync(
                    Path.Combine(technicalDirectory!, KLineDate(date) + ".json.gz"),
                    export,
                    cancellationToken);
            }
        }

        return count;
    }

    /// <summary>
    /// 自訂頁「技術指標」篩選用的檔案（筆記 #94）：一個可選交易日一份 <c>data/technical/{日期}.json.gz</c>，
    /// 裝全市場個股在那一天的 KD、MACD。K 線檔是一檔標的一份，篩全市場得下載兩千多個、上百 MB，所以另外彙整。
    ///
    /// 只收那一天真的有行情的標的：停牌、還沒掛牌的日期不寫，也不拿別天的數字頂替。
    /// </summary>
    private sealed class TechnicalScreenExports(IReadOnlyList<DateOnly> dates)
    {
        private readonly TechnicalScreenExport[] _exports =
            [.. dates.Select(date => new TechnicalScreenExport(KLineDate(date)))];

        public void Add(
            string ticker,
            IReadOnlySet<DateOnly> tradedDates,
            IReadOnlyList<DateOnly> barDates,
            IReadOnlyList<DateOnly> indicatorDates,
            IReadOnlyList<KLineTechnicalIndicator> dailyIndicators,
            IReadOnlyList<PeriodKLinePoint> weeks,
            IReadOnlyList<KLineTechnicalIndicator> weekIndicators,
            IReadOnlyList<PeriodKLinePoint> months,
            IReadOnlyList<KLineTechnicalIndicator> monthIndicators)
        {
            var daily = TechnicalScreenCalculator.Calculate(dailyIndicators);
            var dailyIndex = indicatorDates.Select((date, index) => (date, index))
                .ToDictionary(item => item.date, item => item.index);
            var weekly = TechnicalScreenCalculator.Calculate(weekIndicators);
            var monthly = TechnicalScreenCalculator.Calculate(monthIndicators);
            var next = 0;

            for (var index = 0; index < dates.Count; index++)
            {
                var date = dates[index];

                while (next < barDates.Count && barDates[next] <= date)
                {
                    next++;
                }

                // next - 1 是這一天（含）以前最後一根日 K。
                if (next == 0 || !tradedDates.Contains(date))
                {
                    continue;
                }

                var lastBar = barDates[next - 1];
                var export = _exports[index];

                if (lastBar == date)
                {
                    Put(export.Day, ticker, daily, dailyIndex[date]);
                }

                Put(export.Week, ticker, weekly,
                    TechnicalScreenCalculator.LastCompletedIndex(weeks, lastBar, KLinePeriod.Week));
                Put(export.Month, ticker, monthly,
                    TechnicalScreenCalculator.LastCompletedIndex(months, lastBar, KLinePeriod.Month));

                if (index == dates.Count - 1)
                {
                    Put(export.Closed.Week, ticker, weekly, TechnicalScreenCalculator.LastIndexThrough(weeks, lastBar));
                    Put(export.Closed.Month, ticker, monthly, TechnicalScreenCalculator.LastIndexThrough(months, lastBar));
                }
            }
        }

        public IEnumerable<(DateOnly Date, TechnicalScreenExport Export)> Build()
            => dates.Select((date, index) => (date, _exports[index]));

        private static void Put(
            SortedDictionary<string, object?[]> target,
            string ticker,
            IReadOnlyList<TechnicalScreenValue> values,
            int index)
        {
            if (index < 0 || !values[index].HasAny)
            {
                return;
            }

            var value = values[index];
            target[ticker] =
            [
                CompactKLine(value.KdK), CompactKLine(value.KdD), value.KdCrossAge,
                CompactKLine(value.MacdDif), CompactKLine(value.MacdSignal), CompactKLine(value.MacdHistogram),
                value.MacdCrossAge
            ];
        }
    }

    /// <summary>
    /// 一個交易日的技術指標篩選檔；每一列是 <see cref="Fields"/> 順序的位置陣列。
    /// <see cref="Closed"/> 只有最新一個交易日有內容：盤中遇到換週／換月的第一天時，最新收盤那一週／月已經走完。
    /// </summary>
    private sealed record TechnicalScreenExport(string TradingDate)
    {
        public int SchemaVersion { get; } = 1;

        public string[] Fields { get; } =
            ["kdK", "kdD", "kdCrossAge", "macdDif", "macdSignal", "macdHistogram", "macdCrossAge"];

        public SortedDictionary<string, object?[]> Day { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, object?[]> Week { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, object?[]> Month { get; } = new(StringComparer.Ordinal);

        public TechnicalScreenClosedExport Closed { get; } = new();
    }

    private sealed record TechnicalScreenClosedExport
    {
        public SortedDictionary<string, object?[]> Week { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, object?[]> Month { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// K 線檔格式版本。3 = 位置陣列加 KD／MACD（<c>fields</c> 對應 <c>daily</c>，<c>periodFields</c> 對應
    /// <c>weekly</c>、<c>monthly</c>）；舊版（物件陣列 <c>bars</c>）只剩美股、日韓與加密貨幣還在用。
    /// 前端的解碼層（site.js 的 decodeKLinePayload）依這個欄位決定怎麼讀。
    /// </summary>
    internal const int KLineSchemaVersion = 3;

    /// <summary>日 K 每一列的欄位順序。改順序或增減欄位時，前端解碼層是依名稱對應，不必同步改。</summary>
    internal static readonly string[] KLineDailyFields =
    [
        "date", "open", "high", "low", "close", "previousClose",
        "ma5", "ma10", "ma20", "ma60", "ma240", "tradingVolume",
        "kdK", "kdD", "macdDif", "macdSignal", "macdHistogram"
    ];

    /// <summary>
    /// 週 K、月 K 每一列的欄位順序。<c>date</c> 是週期內第一個交易日、<c>endDate</c> 是最後一個交易日；
    /// <c>open</c>／<c>high</c>／<c>low</c> 為 null 的週期不能畫 K 棒，但收盤仍用來算均線。
    /// </summary>
    internal static readonly string[] KLinePeriodFields =
    [
        "date", "endDate", "open", "high", "low", "close", "previousClose",
        "ma5", "ma10", "ma20", "ma60", "ma240", "tradingVolume",
        "kdK", "kdD", "macdDif", "macdSignal", "macdHistogram"
    ];

    private static object?[] KLineDailyRow(DailyKLinePoint point, KLineTechnicalIndicator indicator) =>
    [
        KLineDate(point.TradingDate),
        CompactKLine(point.Open),
        CompactKLine(point.High),
        CompactKLine(point.Low),
        CompactKLine(point.Close),
        CompactKLine(point.PreviousClose),
        CompactKLine(point.Ma5),
        CompactKLine(point.Ma10),
        CompactKLine(point.Ma20),
        CompactKLine(point.Ma60),
        CompactKLine(point.Ma240),
        CompactKLine(point.TradingVolume),
        CompactKLine(indicator.KdK), CompactKLine(indicator.KdD),
        CompactKLine(indicator.MacdDif), CompactKLine(indicator.MacdSignal),
        CompactKLine(indicator.MacdHistogram)
    ];

    private static object?[] KLinePeriodRow(PeriodKLinePoint point, KLineTechnicalIndicator indicator) =>
    [
        KLineDate(point.FirstTradingDate),
        KLineDate(point.LastTradingDate),
        CompactKLine(point.Open),
        CompactKLine(point.High),
        CompactKLine(point.Low),
        CompactKLine(point.Close),
        CompactKLine(point.PreviousClose),
        CompactKLine(point.Ma5),
        CompactKLine(point.Ma10),
        CompactKLine(point.Ma20),
        CompactKLine(point.Ma60),
        CompactKLine(point.Ma240),
        CompactKLine(point.TradingVolume),
        CompactKLine(indicator.KdK), CompactKLine(indicator.KdD),
        CompactKLine(indicator.MacdDif), CompactKLine(indicator.MacdSignal),
        CompactKLine(indicator.MacdHistogram)
    ];

    private static string KLineDate(DateOnly date)
        => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// 先四捨五入到 4 位小數，再去掉尾端多餘的 0（decimal 會保留刻度，1496.6580、2405.00
    /// 會原樣寫出）。數值完全相同，JSON 讀回來是同一個數字，只是檔案少幾個位元組。
    /// </summary>
    private static object? CompactKLine(decimal? value)
        => value is { } number
            ? Math.Round(number, 4) / 1.0000000000000000000000000000m
            : null;

    internal const string ForwardAdjustedKLineMethod = "forward-rights-dividends";

    /// <summary>
    /// 日 K 的價格基準名稱。全部台股都向前還原權息（以官方參考價與官方事件表換算，今天的價格維持真實成交價），
    /// 名稱依種類區分只是給前端決定標題與說明用：
    /// 普通股沿用 forward-rights-dividends；ETF、TDR 與興櫃加上種類字尾。
    /// 興櫃的「收」是日均價、「開」是前日均價（參考價），不是真的開收盤成交價，前端要據此標示，
    /// 不能讓使用者以為那是一般的收盤 K 棒。
    /// </summary>
    internal static string KLineAdjustmentMethod(StockKind kind, Domain.Stocks.Market market) => kind switch
    {
        StockKind.Etf => "forward-official-reference-tw-etf-daily",
        StockKind.Tdr => "forward-official-reference-tw-tdr-daily",
        _ when market == Domain.Stocks.Market.Emerging => "forward-official-reference-tw-emerging-daily",
        _ => ForwardAdjustedKLineMethod
    };

    /// <summary>
    /// ETF 表格的逐交易日快照。ETF 的日／週／年初至今漲跌幅在這裡由同一個
    /// C# 計算器預先產生，前端只依日期載入、篩選與格式化。
    ///
    /// 台股頁籤只顯示新台幣商品，所以外幣交易線（00625K、00687C 這類 K／C 結尾，
    /// 同一檔基金另有新台幣線）不輸出；它們的原始行情仍保存在快取裡。
    /// </summary>
    internal static Task<int> WriteEtfExportsAsync(
        string directory,
        MarketDataSet dataSet,
        IReadOnlyList<DateOnly> selectableDates,
        CancellationToken cancellationToken)
        => WriteTradedSecurityExportsAsync(
            directory,
            dataSet,
            selectableDates,
            stock => stock.Kind == StockKind.Etf
                && stock.Market is Domain.Stocks.Market.Twse or Domain.Stocks.Market.Tpex
                && !TaiwanSecurityRules.IsForeignCurrencyEtfLine(stock.Ticker),
            cancellationToken);

    /// <summary>
    /// TDR 的逐交易日快照，格式與 ETF 相同。TDR 不進成交值排行、族群與市場廣度，
    /// 只在自訂頁的個股清單與搜尋出現，所以這裡只輸出價格與漲跌，沒有營收或族群欄位。
    /// </summary>
    internal static Task<int> WriteTdrExportsAsync(
        string directory,
        MarketDataSet dataSet,
        IReadOnlyList<DateOnly> selectableDates,
        CancellationToken cancellationToken)
        => WriteTradedSecurityExportsAsync(
            directory,
            dataSet,
            selectableDates,
            stock => stock.Kind == StockKind.Tdr
                && stock.Market is Domain.Stocks.Market.Twse or Domain.Stocks.Market.Tpex,
            cancellationToken);

    private static async Task<int> WriteTradedSecurityExportsAsync(
        string directory,
        MarketDataSet dataSet,
        IReadOnlyList<DateOnly> selectableDates,
        Func<Stock, bool> include,
        CancellationToken cancellationToken)
    {
        if (selectableDates.Count == 0)
        {
            return 0;
        }

        Directory.CreateDirectory(directory);

        var rowsByTicker = dataSet.DailyTrading
            .GroupBy(row => row.Ticker, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<DailyStockTrading>)group
                    .OrderBy(row => row.TradingDate)
                    .ToArray(),
                StringComparer.Ordinal);
        var etfs = dataSet.Stocks
            .Where(include)
            .OrderBy(stock => stock.Market)
            .ThenBy(stock => stock.Ticker, StringComparer.Ordinal)
            .ToArray();

        var eventsByTicker = dataSet.PriceAdjustments
            .GroupBy(item => item.Ticker, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<StockPriceAdjustment>)group.ToArray(),
                StringComparer.Ordinal);

        var count = 0;

        foreach (var date in selectableDates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rows = etfs
                .Select(stock =>
                {
                    rowsByTicker.TryGetValue(stock.Ticker, out var history);
                    history ??= [];

                    var day = history.LastOrDefault(row => row.TradingDate == date);

                    if (day is null)
                    {
                        return null;
                    }

                    // ETF、TDR 與普通股吃同一份還原權息事件與掛牌參考價（只算到這個日期以前的事件，
                    // 歷史上每一天的漲跌不會因為之後才發生的事件而改變）。
                    var performance = PricePerformanceCalculator.Calculate(
                        history,
                        eventsByTicker.GetValueOrDefault(stock.Ticker, []),
                        date,
                        dataSet.AdjustmentTable.Listings.GetValueOrDefault(stock.Ticker));

                    return new EtfRowExport(
                        stock.Ticker,
                        stock.Name,
                        RankingFormatter.ToMarketKey(stock.Market),
                        Round(day.ClosePrice),
                        Round(performance.DailyChangeRate),
                        Round(performance.WeeklyChangeRate),
                        Round(performance.YearToDateChangeRate),
                        Round(performance.WeeklyBaselineClose),
                        Round(performance.YearToDateBaselineClose),
                        day.TradingValue is { } tradingValue ? Math.Round(tradingValue) : null,
                        performance.WeeklyFromListing ? true : null,
                        performance.YearToDateFromListing ? true : null,
                        stock.Kind == StockKind.Tdr ? Round(performance.MonthlyChangeRate) : null,
                        stock.Kind == StockKind.Tdr && performance.MonthlyFromListing ? true : null);
                })
                .OfType<EtfRowExport>()
                .ToArray();

            await WriteJsonAsync(
                Path.Combine(directory, $"{date:yyyy-MM-dd}.json"),
                new EtfDailyExport(date.ToString("yyyy-MM-dd"), rows),
                cancellationToken);
            count++;
        }

        return count;
    }

    /// <summary>
    /// 資產頁的名冊：輸入代號時帶回名稱、判斷市場與種類。
    ///
    /// <b>台股條目只有名稱與分類，沒有任何價格。</b>台股報價統一走自訂頁籤同一份資料——盤中是盤中快照，
    /// 盤後是 <c>quotes-latest.json</c>（與排行、ETF、TDR 每日檔同一個計算器、同一份還原權息表產生）。
    /// 名冊以前自己再算一份收盤與漲跌（ETF 還刻意不還原），兩份數字在除權息、分割日對不上，
    /// 資產頁和自訂頁因此看到不同的價格。美股沒有這個問題，維持原樣帶最新收盤與漲跌。
    /// </summary>
    private static async Task<int> WriteAssetCatalogAsync(
        string path,
        MarketDataSet dataSet,
        IReadOnlyList<DailyQuoteSnapshot> usSnapshots,
        CancellationToken cancellationToken)
    {
        var entries = new List<AssetCatalogEntry>();

        foreach (var stock in dataSet.Stocks
            .Where(stock => stock.Market is Market.Twse or Market.Tpex or Market.Emerging)
            .OrderBy(stock => stock.Market)
            .ThenBy(stock => stock.Ticker, StringComparer.Ordinal))
        {
            entries.Add(new AssetCatalogEntry(
                stock.Market switch
                {
                    Market.Twse => "TWSE",
                    Market.Tpex => "TPEX",
                    _ => "EMERGING"
                },
                stock.Ticker,
                stock.Name,
                stock.Kind switch
                {
                    StockKind.Etf => "etf",
                    StockKind.Tdr => "tdr",
                    _ => "stock"
                },
                null,
                null,
                null,
                stock.Kind == StockKind.Etf && TaiwanSecurityRules.IsForeignCurrencyEtfLine(stock.Ticker)
                    ? true
                    : null));
        }

        foreach (var group in usSnapshots
            .SelectMany(snapshot => snapshot.Quotes
                .Where(quote => quote.Market == Market.Us)
                .Select(quote => new AssetQuoteRow(snapshot.TradingDate, quote)))
            .GroupBy(row => row.Quote.Ticker, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var rows = group
                .OrderByDescending(row => row.TradingDate)
                .ToArray();
            var priceRows = rows
                .Where(row => row.Quote.ClosePrice is > 0m)
                .ToArray();
            var latest = priceRows.FirstOrDefault();
            var previous = priceRows.Skip(1).FirstOrDefault();
            var latestClose = latest?.Quote.ClosePrice;
            var previousClose = previous?.Quote.ClosePrice;

            entries.Add(new AssetCatalogEntry(
                "US",
                group.Key,
                rows.FirstOrDefault()?.Quote.Name ?? group.Key,
                "stock",
                latest?.TradingDate.ToString("yyyy-MM-dd"),
                RoundKLine(latestClose),
                ToChangePercent(latestClose, previousClose)));
        }

        await WriteJsonAsync(
            path,
            new AssetCatalogExport(entries),
            cancellationToken);
        return entries.Count;
    }

    /// <summary>
    /// 最新一個交易日全部台股（上市、上櫃、興櫃、ETF、TDR）的收盤與日漲跌，給資產頁與其他只需要
    /// 「現在這個價」的畫面用。檔案不大（約 460 KB，壓縮後約 85 KB），不必為了持倉的幾檔去下載 2 MB 的排行檔。
    ///
    /// 每一檔都和自訂頁用同一個計算器（<see cref="PricePerformanceCalculator"/>）、同一份還原權息表算出，
    /// 不是另一套公式；日、週、今年以來漲跌都是小數（0.0123 = +1.23%），和排行、ETF 每日檔一致。
    ///
    /// <para>
    /// <b>最新一天沒有收盤的標的也要有一列</b>（筆記 #84）：停止交易的標的在交易所的日行情裡整列消失，
    /// 當天沒成交的冷門股則是有列沒收盤；兩者以前都被略過，資產頁因此沒有價格可用，
    /// 持倉市值與整個帳戶的資產總值全部變成「—」。現在這兩種都輸出最後一個收盤與它的日期，
    /// 以 <c>status</c> 標示（<c>suspended</c> 停止交易、<c>noTrade</c> 當天無成交），日漲跌不輸出，
    /// 週與年初至今照最新交易日所在的週、年計算。已終止上市的標的（沒有列、也不在停止交易名單）照舊不輸出。
    /// </para>
    /// </summary>
    internal static async Task WriteLatestQuotesAsync(
        string path,
        MarketDataSet dataSet,
        DateOnly latestDate,
        IReadOnlyList<TradingSuspension> suspensions,
        CancellationToken cancellationToken)
    {
        var rowsByTicker = dataSet.DailyTrading
            .GroupBy(row => row.Ticker, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var eventsByTicker = dataSet.PriceAdjustments
            .GroupBy(item => item.Ticker, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<StockPriceAdjustment>)group.ToArray(),
                StringComparer.Ordinal);
        var ongoing = suspensions
            .Where(item => item.IsOngoing)
            .GroupBy(item => item.Ticker, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MaxBy(item => item.Start)!, StringComparer.Ordinal);
        var quotes = new List<LatestQuoteExport>();

        foreach (var stock in dataSet.Stocks
            .Where(stock => stock.Market is Market.Twse or Market.Tpex or Market.Emerging)
            .OrderBy(stock => stock.Ticker, StringComparer.Ordinal))
        {
            if (!rowsByTicker.TryGetValue(stock.Ticker, out var history))
            {
                continue;
            }

            var todayRow = history.FirstOrDefault(row => row.TradingDate == latestDate);
            var hasClose = todayRow?.ClosePrice is > 0m;
            string? status = null;

            if (!hasClose)
            {
                if (ongoing.ContainsKey(stock.Ticker))
                {
                    status = "suspended";
                }
                else if (todayRow is not null)
                {
                    status = "noTrade";
                }
                else
                {
                    continue;
                }
            }

            var performance = PricePerformanceCalculator.Calculate(
                history,
                eventsByTicker.GetValueOrDefault(stock.Ticker, []),
                latestDate,
                dataSet.AdjustmentTable.Listings.GetValueOrDefault(stock.Ticker),
                carryForward: true);

            // 從來沒有過收盤價（剛掛牌就停牌、從沒成交）：沒有價格可以顯示。
            if (performance.Close is not { } close)
            {
                continue;
            }

            var suspension = status == "suspended" ? ongoing[stock.Ticker] : null;

            quotes.Add(new LatestQuoteExport(
                stock.Ticker,
                stock.Name,
                RankingFormatter.ToMarketKey(stock.Market),
                stock.Kind switch
                {
                    StockKind.Etf => "etf",
                    StockKind.Tdr => "tdr",
                    _ => "stock"
                },
                Round(close),
                Round(performance.DailyChangeRate),
                Round(performance.WeeklyChangeRate),
                Round(performance.YearToDateChangeRate),
                performance.WeeklyFromListing ? true : null,
                performance.YearToDateFromListing ? true : null,
                status,
                status is null ? null : performance.CloseDate?.ToString("yyyy-MM-dd"),
                suspension?.ResumeDate?.ToString("yyyy-MM-dd"),
                suspension?.Reason));
        }

        await WriteJsonAsync(
            path,
            new LatestQuotesExport(latestDate.ToString("yyyy-MM-dd"), quotes),
            cancellationToken);
    }

    /// <summary>
    /// 停止交易的區間（<c>data/suspensions.json</c>）：每一段的標的、起迄交易日、停牌前最後收盤，
    /// 以及停牌期間每個週／年一換時的週、年初至今漲跌。前端用它決定任何一天哪些標的要掛「停」，
    /// 以及自訂頁要補哪些列（這些標的在當天的日行情裡不存在，自訂頁原本根本搜尋不到）。
    /// 輸出的區間依代號、起始日排序，沒有任何隨機順序。
    ///
    /// ETF 的外幣交易線（00625K、00687C 這類）不輸出：台股頁籤只顯示新台幣商品，這份檔案的用途是
    /// 「哪一天掛『停』、自訂頁要補哪些列」。資產頁持倉的報價另走 <c>quotes-latest.json</c>，不受影響。
    /// </summary>
    internal static async Task WriteSuspensionsAsync(
        string path,
        IReadOnlyList<TradingSuspension> suspensions,
        DateOnly latestDate,
        CancellationToken cancellationToken)
    {
        var episodes = suspensions
            .Where(item => !(item.Kind == StockKind.Etf && TaiwanSecurityRules.IsForeignCurrencyEtfLine(item.Ticker)))
            .OrderBy(item => item.Ticker, StringComparer.Ordinal)
            .ThenBy(item => item.Start)
            .Select(item => new SuspensionExport(
                item.Ticker,
                item.Name,
                RankingFormatter.ToMarketKey(item.Market),
                item.Kind switch
                {
                    StockKind.Etf => "etf",
                    StockKind.Tdr => "tdr",
                    _ => "stock"
                },
                item.Start.ToString("yyyy-MM-dd"),
                item.End?.ToString("yyyy-MM-dd"),
                Round(item.Close),
                item.CloseDate.ToString("yyyy-MM-dd"),
                item.ResumeDate?.ToString("yyyy-MM-dd"),
                item.Reason,
                [.. item.Segments.Select(segment => new SuspensionSegmentExport(
                    segment.From.ToString("yyyy-MM-dd"),
                    Round(segment.WeeklyChangeRate),
                    Round(segment.YearToDateChangeRate),
                    segment.WeeklyFromListing ? true : null,
                    segment.YearToDateFromListing ? true : null,
                    Round(segment.MonthlyChangeRate),
                    segment.MonthlyFromListing ? true : null))]))
            .ToArray();

        await WriteJsonAsync(
            path,
            new SuspensionsExport(latestDate.ToString("yyyy-MM-dd"), episodes),
            cancellationToken);
    }

    private static decimal? ToChangePercent(decimal? current, decimal? previous)
        => current is { } currentClose && previous is > 0m
            ? decimal.Round((currentClose / previous.Value - 1m) * 100m, 2)
            : null;

    private static async Task<int> WriteUsKLineExportsAsync(
        string directory,
        IReadOnlyList<DailyQuoteSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        var rows = snapshots
            .SelectMany(snapshot => snapshot.Quotes
                .Where(quote => quote.Market == Market.Us)
                .Select(quote => new DailyStockTrading
                {
                    TradingDate = snapshot.TradingDate,
                    Ticker = quote.Ticker,
                    OpenPrice = quote.OpenPrice,
                    HighPrice = quote.HighPrice,
                    LowPrice = quote.LowPrice,
                    ClosePrice = quote.ClosePrice,
                    TradingValue = quote.TradingValue,
                    TradingVolume = quote.TradingVolume
                }))
            .ToArray();

        if (rows.Length == 0)
        {
            return 0;
        }

        Directory.CreateDirectory(directory);
        var count = 0;

        foreach (var trading in rows
            .GroupBy(row => row.Ticker, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ticker = trading.Key;
            var endDate = trading.Max(row => row.TradingDate);
            var startDate = endDate.AddMonths(-DailyKLineSelector.DefaultMonths);
            var points = DailyKLineCalculator.Calculate(
                trading,
                [],
                ticker,
                startDate,
                endDate,
                endDate);

            if (points.Count == 0)
            {
                continue;
            }

            var export = new KLineExport(
                "US",
                "raw-us-daily",
                endDate.ToString("yyyy-MM-dd"),
                0,
                [.. points.Select(point => new KLineBarExport(
                    point.TradingDate.ToString("yyyy-MM-dd"),
                    RoundKLine(point.Open),
                    RoundKLine(point.High),
                    RoundKLine(point.Low),
                    RoundKLine(point.Close),
                    RoundKLine(point.PreviousClose),
                    RoundKLine(point.Ma5),
                    RoundKLine(point.Ma10),
                    RoundKLine(point.Ma20),
                    RoundKLine(point.Ma60),
                    RoundKLine(point.Ma240),
                    RoundKLine(point.TradingVolume)))]);

            await WriteJsonAsync(
                Path.Combine(directory, ticker + ".json"),
                WithPeriods(WithIndicators(export), trading, ticker, endDate),
                cancellationToken);
            count++;
        }

        return count;
    }

    /// <summary>
    /// 指數共用一份檔案，前端點擊哪個指數才挑哪個市場；下層成交金額則在 C# 依市場加總。
    /// </summary>
    private static async Task<bool> WriteMarketIndexKLineExportAsync(
        string path,
        MarketDataSet dataSet,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken)
    {
        var stockMarkets = dataSet.Stocks.ToDictionary(
            stock => stock.Ticker,
            stock => stock.Market,
            StringComparer.Ordinal);
        var markets = new[]
        {
            (Market: Domain.Stocks.Market.Twse, Key: "twse", Label: "加權指數", TurnoverLabel: "上市成交金額"),
            (Market: Domain.Stocks.Market.Tpex, Key: "tpex", Label: "櫃買指數", TurnoverLabel: "上櫃成交金額")
        };

        var exports = markets.Select(definition =>
        {
            var points = MarketIndexKLineCalculator.Calculate(
                dataSet.MarketIndices,
                dataSet.DailyTrading,
                stockMarkets,
                definition.Market,
                startDate,
                endDate);

            var allPoints = MarketIndexKLineCalculator.Calculate(dataSet.MarketIndices,
                dataSet.DailyTrading, stockMarkets, definition.Market, DateOnly.MinValue, endDate);
            var amounts = allPoints.ToDictionary(p => p.TradingDate, p => p.TradingValue);
            var periodRows = dataSet.MarketIndices.Select(day =>
            {
                var quote = day.Quotes.FirstOrDefault(q => q.Market == definition.Market);
                return new DailyStockTrading
                {
                    Ticker = definition.Key, TradingDate = day.TradingDate,
                    OpenPrice = quote?.OpenPrice, HighPrice = quote?.HighPrice,
                    LowPrice = quote?.LowPrice, ClosePrice = quote?.Value,
                    TradingValue = 0m, TradingVolume = amounts.GetValueOrDefault(day.TradingDate)
                };
            }).ToArray();
            var weeks = RawPeriodKLineProjection.Build(periodRows, definition.Key, KLinePeriod.Week, endDate)
                .Select(bar => bar with { TradingValue = bar.TradingVolume, TradingVolume = null }).ToArray();
            var months = RawPeriodKLineProjection.Build(periodRows, definition.Key, KLinePeriod.Month, endDate)
                .Select(bar => bar with { TradingValue = bar.TradingVolume, TradingVolume = null }).ToArray();

            return WithIndicators(new MarketIndexKLineExport(
                definition.Key,
                definition.Label,
                definition.TurnoverLabel,
                [.. points.Select(point => new MarketIndexKLineBarExport(
                    point.TradingDate.ToString("yyyy-MM-dd"),
                    RoundKLine(point.Open),
                    RoundKLine(point.High),
                    RoundKLine(point.Low),
                    RoundKLine(point.Close),
                    RoundKLine(point.PreviousClose),
                    RoundKLine(point.Ma5),
                    RoundKLine(point.Ma10),
                    RoundKLine(point.Ma20),
                    RoundKLine(point.Ma60),
                    RoundKLine(point.Ma240),
                    RoundKLine(point.TradingValue)))]) with { Weeks = weeks, Months = months });
        }).ToArray();

        await WriteJsonAsync(
            path,
            new MarketIndexKLineFileExport(exports),
            cancellationToken);

        return exports.Any(export => export.Bars.Count > 0);
    }

    private static decimal RoundKLine(decimal value) => Math.Round(value, 4);

    private static decimal? RoundKLine(decimal? value)
        => value is { } number ? RoundKLine(number) : null;

    private static KLineExport WithPeriods(KLineExport export,
        IEnumerable<DailyStockTrading> rows, string ticker, DateOnly through) => export with
    {
        Weeks = RawPeriodKLineProjection.Build(rows, ticker, KLinePeriod.Week, through),
        Months = RawPeriodKLineProjection.Build(rows, ticker, KLinePeriod.Month, through)
    };

    private static KLineExport WithIndicators(KLineExport export)
    {
        var values = KLineTechnicalIndicatorCalculator.Calculate(
            export.Bars, bar => bar.High, bar => bar.Low, bar => bar.Close);
        return export with
        {
            Bars = export.Bars.Select((bar, index) => bar with
            {
                KdK = RoundKLine(values[index].KdK),
                KdD = RoundKLine(values[index].KdD),
                MacdDif = RoundKLine(values[index].MacdDif),
                MacdSignal = RoundKLine(values[index].MacdSignal),
                MacdHistogram = RoundKLine(values[index].MacdHistogram)
            }).ToArray()
        };
    }

    private static MarketIndexKLineExport WithIndicators(MarketIndexKLineExport export)
    {
        var values = KLineTechnicalIndicatorCalculator.Calculate(
            export.Bars, bar => bar.High, bar => bar.Low, bar => bar.Close);
        return export with
        {
            Bars = export.Bars.Select((bar, index) => bar with
            {
                KdK = RoundKLine(values[index].KdK),
                KdD = RoundKLine(values[index].KdD),
                MacdDif = RoundKLine(values[index].MacdDif),
                MacdSignal = RoundKLine(values[index].MacdSignal),
                MacdHistogram = RoundKLine(values[index].MacdHistogram)
            }).ToArray()
        };
    }

    /// <summary>
    /// 收集時間表原封不動搬給前端。時間只有 <see cref="CollectionSchedule"/> 一份定義，
    /// 前端自己抄一份的話，改了排程就會在錯的時間點換行為。
    /// </summary>
    private static ScheduleExport ToScheduleExport()
        => new(
            CollectionSchedule.IntradayStart.ToString("HH:mm", CultureInfo.InvariantCulture),
            CollectionSchedule.IntradayEnd.ToString("HH:mm", CultureInfo.InvariantCulture),
            (int)CollectionSchedule.IntradayInterval.TotalMinutes,
            CollectionSchedule.DailyRefresh.ToString("HH:mm", CultureInfo.InvariantCulture),
            CollectionSchedule.EmergingIntradayEnd.ToString("HH:mm", CultureInfo.InvariantCulture),
            CollectionSchedule.EtfDividendRefresh.ToString("HH:mm", CultureInfo.InvariantCulture));

    /// <summary>
    /// 讀不到（本機沒接 Supabase、樣本天數不足）就退回寫死的實測表，不讓匯出整個中斷——
    /// 跟 <see cref="LoadMaterialEventsAsync"/> 讀重大訊息失敗時降級的道理一樣。
    /// </summary>
    private async Task<IntradayTurnoverCalibration> LoadTurnoverCalibrationAsync(
        IReadOnlyDictionary<DateOnly, decimal> officialTotals,
        CancellationToken cancellationToken)
    {
        try
        {
            var samples = await curveStore.LoadCalibrationSamplesAsync(
                officialTotals, cancellationToken: cancellationToken);

            return IntradayTurnoverCalibration.Build(samples);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "讀取成交額校準曲線失敗，manifest 這次會帶退回表。");

            return IntradayTurnoverCalibration.Fallback;
        }
    }

    /// <summary>
    /// 把 <see cref="IntradayTurnoverCalibration"/> 的桶表原封不動搬給前端。
    /// 這是 f(t) 唯一的定義處——C# 算好之後推給 site.js，前端不得另外寫一份係數或桶表
    /// （見 <see cref="IntradayTurnoverProjection"/> 的類別說明；筆記 #42）。
    /// </summary>
    private static IReadOnlyList<CurvePointExport> ToCurveExport(IntradayTurnoverCalibration calibration)
        => [.. calibration.Points.Select(point => new CurvePointExport(
            point.Time.ToString("HH:mm", CultureInfo.InvariantCulture),
            Math.Round(point.Ratio, 4)))];

    /// <summary>
    /// 「資金加速」排行的收縮量比係數與門檻原封不動搬給前端。這是筆記 #10 的唯一定義處
    /// （見 <see cref="AccelerationRules"/> 的類別說明），site.js 的 <c>rankRows()</c> 與
    /// <c>loadIntraday()</c> 都要讀這裡，不得各自寫死字面量。
    /// </summary>
    private static AccelerationExport ToAccelerationExport()
        => new(
            AccelerationRules.ShrinkageCoefficient,
            AccelerationRules.CurrentLiquidityFloorRatio,
            AccelerationRules.MaxPreviousRankForDisplay);

    /// <summary>
    /// 盤中頁不經過這支程式：瀏覽器拿著這組公開金鑰直接讀 Supabase。
    /// 靜態網站沒有伺服器可以代打，而盤中資料每 2 分鐘就變一次，
    /// 走「重新匯出再發佈」根本追不上。
    ///
    /// 設定不存在時 manifest 裡就沒有這一段，前端會把盤中切換鈕停用，
    /// 盤後的部分完全不受影響。
    /// </summary>
    private SupabaseExport? ToSupabaseExport()
    {
        var url = configuration["Supabase:Url"];
        var anonKey = configuration["Supabase:AnonKey"];

        return string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(anonKey)
            ? null
            : new SupabaseExport(url.TrimEnd('/'), anonKey);
    }

    private sealed record SupabaseExport(string Url, string AnonKey);

    /// <summary>
    /// 盤中 CDN 是額外的公開行情路徑，不取代 <see cref="SupabaseExport"/>：後者仍供筆記、
    /// 資產、提醒、營收等既有功能使用。
    ///
    /// 兩個條件都成立才宣告：收集器的 Storage 祕密已設定，<b>而且</b> CDN 上真的抓得到
    /// 一份完整快照。只看祕密有沒有設定是不夠的——祕密設好但 bucket 還是空的（第一次上線、
    /// bucket 被清空、整場上傳都失敗）一樣會讓盤中頁切到一條抓不到的網址，而前端讀不到
    /// CDN 時不會自己退回 Supabase 直連。寧可這次繼續走舊路徑，也不要把畫面弄壞。
    /// </summary>
    private async Task<IntradayCdnExport?> ToIntradayCdnExportAsync(CancellationToken cancellationToken)
    {
        if (!IntradaySnapshotPublisher.IsPublishingConfigured(configuration))
        {
            return null;
        }

        var baseUrl = IntradaySnapshotPublisher.GetPublicBaseUrl(configuration);

        if (baseUrl is null)
        {
            return null;
        }

        if (!await snapshotPublisher.HasPublishedSnapshotAsync(cancellationToken))
        {
            return null;
        }

        return new IntradayCdnExport(baseUrl, $"{baseUrl}/latest.json");
    }

    private sealed record IntradayCdnExport(string BaseUrl, string LatestUrl);

    /// <summary>
    /// 日韓市場總覽盤中快照是與台股盤中完全獨立的 CDN bucket。至少一個市場已有
    /// 可公開讀取的 latest 與完整檔時才寫進 manifest；尚未收過第一輪時前端維持盤後資料。
    /// </summary>
    private async Task<MarketOverviewIntradayCdnExport?> ToMarketOverviewIntradayCdnExportAsync(
        CancellationToken cancellationToken)
    {
        if (!MarketOverviewIntradaySnapshotPublisher.IsPublishingConfigured(configuration))
        {
            return null;
        }

        var baseUrl = MarketOverviewIntradaySnapshotPublisher.GetPublicBaseUrl(configuration);
        if (baseUrl is null || !await marketOverviewIntradayPublisher.HasPublishedSnapshotAsync(cancellationToken))
        {
            return null;
        }

        return new MarketOverviewIntradayCdnExport(baseUrl);
    }

    private sealed record MarketOverviewIntradayCdnExport(string BaseUrl);
    private sealed record CryptoOverviewCdnExport(string BaseUrl, int SchemaVersion = 1);

    private async Task<MarketTurnoverCdnExport?> ToMarketTurnoverCdnExportAsync(
        CancellationToken cancellationToken)
    {
        if (!MarketTurnoverSnapshotPublisher.IsPublishingConfigured(configuration))
        {
            return null;
        }

        var baseUrl = MarketTurnoverSnapshotPublisher.GetPublicBaseUrl(configuration);
        if (baseUrl is null || !await marketTurnoverPublisher.HasPublishedSnapshotAsync(cancellationToken))
        {
            return null;
        }

        return new MarketTurnoverCdnExport(baseUrl);
    }

    private sealed record MarketTurnoverCdnExport(string BaseUrl);

    /// <summary>
    /// 前端只需要「哪些股號被處置」加上滑鼠停上去要說什麼，所以日期在這裡就先轉成文字。
    /// </summary>
    private static IReadOnlyList<DispositionExport> ToDispositionExports(
        IReadOnlyDictionary<string, Disposition> dispositions)
        => [.. dispositions.Values
            .OrderBy(entry => entry.Ticker, StringComparer.Ordinal)
            .Select(entry => new DispositionExport(
                entry.Ticker,
                $"{entry.Start:yyyy/MM/dd} ~ {entry.End:yyyy/MM/dd}",
                entry.MatchingMinutes))];

    private sealed record DispositionExport(string Ticker, string Period, int? MatchingMinutes);

    private sealed record ManifestExport(
        string GeneratedAt,
        string Version,
        int TradingDayCount,
        string LatestTradingDate,
        int StockCount,
        IReadOnlyList<ThresholdExport> Thresholds,

        // 可以點的交易日（yyyy-MM-dd），由舊到新。月曆上不在這份清單裡的日子一律反灰。
        IReadOnlyList<string> Dates,

        // 所選交易日的加權／櫃買收盤指數與漲跌幅。舊快照缺資料時欄位會是 null。
        IReadOnlyList<MarketIndexExport> MarketIndices,

        // 熱絡分析用的精簡歷史；保存兩張三線疊圖需要的原始指數與成交額，百分比轉換交給前端呈現。
        IReadOnlyList<MarketHeatChartExport> MarketHeatHistory,

        // 盤中舊版資料庫沒有年初欄位時的降級基準。沒有基準就顯示 —。
        IReadOnlyList<MarketIndexYearStartExport> MarketIndexYearStarts,

        // 收集時間表。前端拿它決定選項要記到什麼時候作廢，以及盤中那句說明的文字。
        ScheduleExport Schedule,

        SupabaseExport? Supabase,

        // 僅限盤中資料使用。其他頁面不讀這個網址，仍走既有資料來源。
        IntradayCdnExport? IntradayCdn,

        // 日股／韓股精簡盤中總覽，與台股全市場 intradayCdn 的 bucket、latest 指標分離。
        MarketOverviewIntradayCdnExport? MarketOverviewIntradayCdn,

        // 全市場成交金額排行，固定快照與日韓盤中共用版本化 Storage CDN。
        MarketTurnoverCdnExport? MarketTurnoverCdn,

        // 目前處於處置期間的個股。撮合被改成人工分盤，成交值會被壓低，名次不能照字面讀。
        IReadOnlyList<DispositionExport> Dispositions,

        // 目前被變更交易方法（全額交割）的個股。買賣都要先付足款券，願意接手的人本來就少。
        IReadOnlyList<string> AlteredTrading,

        // 校準過的日內量能曲線 f(t)（筆記 #42）。site.js 的 sessionProgress() 拿它內插，
        // 取代舊版的線性時間比例；不得在前端另外寫一份係數或桶表。
        IReadOnlyList<CurvePointExport> Curve,

        // 「資金加速」排行的收縮量比係數與當期流動性門檻（筆記 #10）。
        // site.js 的 rankRows() 與 loadIntraday() 都要讀這裡，不得各自寫死字面量。
        AccelerationExport Acceleration,

        // 市場結構只輸出最新單日結果；舊日期沒有 basis 時不以目前名單重算。
        MarketStructureExport? MarketStructure,

        // 獨立 ETF 配息檔；以內容 SHA 快取，失敗狀態由各市場分開標示。
        EtfDividendManifestExport EtfDividends, string RankingRulesVersion = RankingSortOrders.RulesVersion,
        CryptoOverviewCdnExport? CryptoOverviewCdn = null);

    private sealed record ThresholdExport(int Key, string Text);

    private sealed record MarketIndexExport(
        string Date,
        decimal? TwseIndex,
        decimal? TwseChangePercent,
        decimal? TwseYearToDateChangePercent,
        decimal? TpexIndex,
        decimal? TpexChangePercent,
        decimal? TpexYearToDateChangePercent);

    private sealed record MarketHeatChartExport(
        string TradingDate,
        decimal? Score,
        decimal? VolumeRatio,
        decimal? TwseIndex,
        decimal? TwseTurnover,
        decimal? TpexIndex,
        decimal? TpexTurnover);

    private sealed record MarketIndexYearStartExport(
        string Year,
        decimal? TwseIndex,
        decimal? TpexIndex);

    /// <summary>
    /// 市場切換總覽（美股／日股／韓股／加密貨幣），寫成獨立的 data/market-overview.json。
    /// 跟排行榜用的 manifest.json 分開，因為兩者的更新／失效節奏完全無關。
    /// </summary>
    private sealed record MarketOverviewExport(
        IReadOnlyList<string> Warnings,
        MarketOverviewGroup? Us,
        [property: JsonPropertyName("jp")] MarketOverviewGroup? Japan,
        [property: JsonPropertyName("kr")] MarketOverviewGroup? Korea,
        MarketOverviewGroup? Crypto);

    private sealed record KLineExport(
        string Market,
        string AdjustmentMethod,
        string AdjustmentThrough,
        int AdjustmentEventCount,
        IReadOnlyList<KLineBarExport> Bars)
    {
        public IReadOnlyList<RawPeriodKLineBar> Weeks { get; init; } = [];
        public IReadOnlyList<RawPeriodKLineBar> Months { get; init; } = [];
    }

    /// <summary>
    /// 台股 K 線檔（<see cref="KLineSchemaVersion"/> 版）。<see cref="Daily"/> 的每一列依
    /// <see cref="Fields"/> 排欄位，<see cref="Weekly"/>、<see cref="Monthly"/> 依 <see cref="PeriodFields"/>。
    /// </summary>
    private sealed record KLineFileExport(
        int SchemaVersion,
        string Market,
        string AdjustmentMethod,
        string AdjustmentThrough,
        int AdjustmentEventCount,
        IReadOnlyList<string> Fields,
        IReadOnlyList<string> PeriodFields,
        IReadOnlyList<object?[]> Daily,
        IReadOnlyList<object?[]> Weekly,
        IReadOnlyList<object?[]> Monthly);

    private sealed record EtfDailyExport(
        string TradeDate,
        IReadOnlyList<EtfRowExport> Rows);

    private sealed record EtfRowExport(
        string Ticker,
        string Name,
        string Market,
        decimal? Close,
        decimal? DailyPriceChange,
        decimal? WeeklyPriceChange,
        decimal? YearToDatePriceChange,
        decimal? WeeklyBaselineClose,
        decimal? YearToDateBaselineClose,
        decimal? TradingValue,
        bool? WeeklyFromListing = null,
        bool? YearToDateFromListing = null,
        decimal? MonthlyPriceChange = null,
        bool? MonthlyFromListing = null);

    private sealed record AssetCatalogExport(IReadOnlyList<AssetCatalogEntry> Entries);

    private sealed record LatestQuotesExport(string TradeDate, IReadOnlyList<LatestQuoteExport> Rows);

    /// <param name="Status">
    /// 最新交易日沒有收盤的標的才有：<c>suspended</c> 停止交易（日行情裡整列消失）、<c>noTrade</c> 當天無成交。
    /// 此時 <paramref name="Close"/> 是最後一個收盤、<paramref name="CloseDate"/> 是那一天，日漲跌不輸出。
    /// </param>
    private sealed record LatestQuoteExport(
        string Ticker,
        string Name,
        string Market,
        string Kind,
        decimal? Close,
        decimal? PriceChange,
        decimal? WeeklyPriceChange,
        decimal? YearToDatePriceChange,
        bool? WeeklyFromListing = null,
        bool? YearToDateFromListing = null,
        string? Status = null,
        string? CloseDate = null,
        string? ResumeDate = null,
        string? Reason = null);

    private sealed record SuspensionsExport(string AsOf, IReadOnlyList<SuspensionExport> Episodes);

    private sealed record SuspensionExport(
        string Ticker,
        string Name,
        string Market,
        string Kind,
        string Start,
        string? End,
        decimal Close,
        string CloseDate,
        string? ResumeDate,
        string? Reason,
        IReadOnlyList<SuspensionSegmentExport> Segments);

    private sealed record SuspensionSegmentExport(
        string From,
        decimal? Weekly,
        decimal? YearToDate,
        bool? WeeklyFromListing,
        bool? YearToDateFromListing,
        decimal? Monthly,
        bool? MonthlyFromListing);

    /// <param name="ForeignCurrency">
    /// 只有外幣交易線（00625K、00687C 這類 K／C 結尾的 ETF）才是 true，其餘一律 null 不輸出。
    /// 台股頁籤只顯示新台幣商品，前端用這個旗標把它們排除在 ETF 名冊之外；
    /// 資產頁查名稱與報價仍保留它們，持倉不會因此失去報價。
    /// </param>
    private sealed record AssetCatalogEntry(
        string Market,
        string Ticker,
        string Name,
        string Kind,
        string? QuoteDate,
        decimal? ClosePrice,
        decimal? ChangePercent,
        bool? ForeignCurrency = null);

    private sealed record AssetQuoteRow(DateOnly TradingDate, DailyQuote Quote);

    private sealed record KLineBarExport(
        string Date,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        decimal? PreviousClose,
        decimal? Ma5,
        decimal? Ma10,
        decimal? Ma20,
        decimal? Ma60,
        decimal? Ma240,
        decimal? TradingVolume)
    {
        public decimal? KdK { get; init; }
        public decimal? KdD { get; init; }
        public decimal? MacdDif { get; init; }
        public decimal? MacdSignal { get; init; }
        public decimal? MacdHistogram { get; init; }
    }

    private sealed record MarketIndexKLineFileExport(
        IReadOnlyList<MarketIndexKLineExport> Markets);

    private sealed record MarketIndexKLineExport(
        string Market,
        string Label,
        string TurnoverLabel,
        IReadOnlyList<MarketIndexKLineBarExport> Bars)
    {
        public IReadOnlyList<RawPeriodKLineBar> Weeks { get; init; } = [];
        public IReadOnlyList<RawPeriodKLineBar> Months { get; init; } = [];
    }

    private sealed record MarketIndexKLineBarExport(
        string Date,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        decimal? PreviousClose,
        decimal? Ma5,
        decimal? Ma10,
        decimal? Ma20,
        decimal? Ma60,
        decimal? Ma240,
        decimal? TradingValue)
    {
        public decimal? KdK { get; init; }
        public decimal? KdD { get; init; }
        public decimal? MacdDif { get; init; }
        public decimal? MacdSignal { get; init; }
        public decimal? MacdHistogram { get; init; }
    }

    private sealed record ScheduleExport(
        string IntradayStart,
        string IntradayEnd,
        int IntradayIntervalMinutes,
        string DailyRefresh,
        string EmergingIntradayEnd,
        string EtfDividendRefresh);

    /// <summary>f(t) 曲線上的一個桶：時刻與該時刻累計成交額通常已經跑掉的比例。</summary>
    private sealed record CurvePointExport(string Time, double Ratio);

    /// <summary>
    /// 資金加速排行的收縮量比係數與門檻，唯一定義處是 <see cref="AccelerationRules"/>。
    /// </summary>
    private sealed record AccelerationExport(
        decimal ShrinkageCoefficient,
        decimal CurrentLiquidityFloorRatio,
        int MaxPreviousRankForDisplay);

    private sealed record RankingExport(
        string Key,
        bool HasSufficientData,
        string? Message,
        bool HasAccelerationData,
        string? AccelerationMessage,
        string CurrentPeriod,
        string PreviousPeriod,
        string MarketDailyAverage,
        MarketHeatExport? MarketHeat,
        IReadOnlyList<RowExport> Rows, string RankingRulesVersion, decimal? CurrentLiquidityFloor,
        bool HasCurrentAccelerationData);

    private sealed record SingleComparisonExport(
        int PeriodDays,
        bool HasSufficientData,
        string? Message,
        bool HasAccelerationData,
        string? AccelerationMessage,
        string CurrentPeriod,
        string PreviousPeriod,
        IReadOnlyList<SingleRowExport> Rows, string RankingRulesVersion, decimal? CurrentLiquidityFloor);

    private sealed record SingleRowExport(
        string Ticker,
        decimal PreviousValue,
        decimal? Rate,
        decimal? VolumeRatio,
        decimal? PreviousVolumeRatio,
        decimal ShareChange, int PreviousAccelerationSortOrder);

    private sealed record MarketHeatExport(
        string TradingDate,
        decimal? Score,
        decimal? ShortTrendScore,
        decimal? BreadthScore,
        decimal? VolumeScore,
        decimal? IndexDailyChangePercent,
        decimal? IndexWeeklyChangePercent,
        int UpCount,
        int DownCount,
        int FlatCount,
        int ComparedStockCount,
        decimal? MarketTurnover,
        decimal? PreviousMarketTurnover,
        decimal? MarketTurnoverChange,
        decimal? MarketTurnoverChangeRate,
        decimal? AverageMarketTurnover,
        decimal? VolumeRatio,
        IReadOnlyList<MarketHeatHistoryExport> PreviousDays);

    private sealed record MarketHeatHistoryExport(string TradingDate, decimal Score);

    private sealed record RowExport(
        string Ticker,
        string Name,
        string Market,
        decimal Value,
        decimal PreviousValue,
        decimal? Rate,
        decimal? VolumeRatio,
        decimal? PreviousVolumeRatio,
        decimal Share,
        decimal ShareChange,
        decimal? PriceChange,
        decimal? WeeklyPriceChange,
        decimal? WeeklyBaselineClose,
        decimal? Close, int AccelerationSortOrder, int PreviousAccelerationSortOrder,
        DateOnly? CloseDate, bool CarriedClose,
        decimal? MonthlyPriceChange, bool? MonthlyFromListing);

    /// <summary>
    /// 重大訊息。資料在 Supabase 的 material_events，由每日排程累積。
    /// 催化事件頁與新聞熱度都吃這一份，所以只讀一次。
    ///
    /// 讀不到就回空的，不讓整份排行榜發不出去——這跟族群分類抓失敗是同一個道理，
    /// 而且更常見：本機沒設 SUPABASE_DB_URL 就跑 export 是日常。
    /// </summary>
    private async Task<(IReadOnlyList<MaterialEvent> Events, IReadOnlySet<DateOnly> ConfirmedEmptyDates)> LoadMaterialEventsAsync(
        TopicMapping? active,
        DateOnly? baseDate,
        IReadOnlyList<DateOnly> tradingDates,
        CancellationToken cancellationToken)
    {
        var confirmedEmptyDates = new HashSet<DateOnly>();
        if (active is null || baseDate is not { } today)
        {
            return ([], confirmedEmptyDates);
        }

        IReadOnlyList<MaterialEvent> stored;
        try
        {
            stored = await materialEvents.LoadSinceAsync(
                today.AddDays(-CatalystEventBuilder.FadingDays),
                cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "讀取重大訊息失敗，催化事件與新聞熱度這次會是空的。");
            return ([], confirmedEmptyDates);
        }

        var missing = TopicNewsHeatCalculator.MissingAnnouncementDates(stored, tradingDates);
        if (missing.Count == 0 || stored.Count == 0)
        {
            return (stored, confirmedEmptyDates);
        }

        var result = stored.ToList();
        var trading = tradingDates.ToHashSet();
        foreach (var day in missing)
        {
            try
            {
                var rows = await materialEventClient.GetDayAsync(day, cancellationToken);
                if (rows.Any(row => row.AnnouncedOn != day) || (rows.Count == 0 && trading.Contains(day)))
                {
                    logger.LogWarning("新聞熱度缺日 {Day}，官方查詢未回傳該交易日的公告。", day);
                    break;
                }
                if (rows.Count == 0)
                {
                    confirmedEmptyDates.Add(day);
                }
                else
                {
                    result.AddRange(rows);
                }
                logger.LogInformation("新聞熱度由公開資訊觀測站唯讀補齊 {Day}，共 {Count} 則。", day, rows.Count);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "新聞熱度缺日 {Day} 無法從公開資訊觀測站補齊。", day);
                break;
            }
        }

        return (result, confirmedEmptyDates);
    }

    /// <summary>
    /// topics.json 的最外層。
    ///
    /// BaseDate 是族群熱度算在哪一天上。族群分類只有「現在這一份」，
    /// 拿今天的名單回頭套三個月前的行情會算出一份從來沒存在過的歷史，
    /// 所以熱度只做最新一天，前端要把這個日期寫在畫面上讓人知道自己在看什麼。
    ///
    /// StockNames 是代號到名稱的對照表，抽出來放一份是因為同一檔股票會出現在很多族群裡，
    /// 每個 member 都重複寫一次名字會讓檔案大上一截。
    /// </summary>
    private sealed record TopicsExport(
        string BaseDate,
        int ActiveVersion,
        decimal DefaultFundWeight,
        decimal DefaultBreadthWeight,
        decimal DefaultNewsWeight,
        IReadOnlyList<string> Warnings,
        IReadOnlyList<TopicMappingExport> Mappings,
        IReadOnlyDictionary<string, string> StockNames,
        IReadOnlyList<TopicAttributionExport> Attributions,
        IReadOnlyList<IReadOnlyList<string>> PendingMerges,
        IReadOnlyDictionary<string, IReadOnlyList<string>> MultiNodeConcepts,
        IReadOnlyList<TopicMemberAudit.StaleMember> StaleMembers,
        string StaleCheckedOn,
        IReadOnlyList<TopicProvisionalExport> ProvisionalMembers,
        IReadOnlyList<TopicEventExport> Events,
        IReadOnlyList<TopicPeriodExport> Periods,
        IReadOnlyDictionary<string, TopicNewsHeatCalculator.TopicNews>? NewsByTopic,
        IReadOnlyDictionary<string, TopicNewsSourceExport>? NewsSources);

    internal sealed record RevenueAnnouncementsExport(
        int SchemaVersion,
        string Source,
        string? From,
        bool Available,
        string? Warning,
        IReadOnlyList<RevenueAnnouncementExport> Events);

    internal sealed record RevenueAnnouncementExport(
        string Ticker,
        string Month,
        string AnnouncedOn,
        string? AnnouncedTime);

    /// <summary>
    /// 一筆照產業別暫掛的成員。名字在這裡重複寫一次而不是查 StockNames：
    /// 這一份是拿去給人一列一列複判的，少一個欄位就得多繞一次查表。
    /// </summary>
    private sealed record TopicProvisionalExport(
        string Ticker,
        string Name,
        string TopicId,
        string TopicName,
        string IndustryCode,
        string Industry);

    /// <summary>
    /// topic-attributions.json：排行榜族群欄的專用檔案，只有大題材／當前題材。
    /// 內容是 topics.json 的子集，重複寫一份是為了不讓排行榜為了兩行字下載整份熱度明細。
    /// </summary>
    private sealed record TopicAttributionsExport(
        int ActiveVersion,
        IReadOnlyList<TopicAttributionExport> Attributions);

    /// <summary>
    /// 一份分類。兩份一起送到前端，畫面預設顯示 ActiveVersion 那一份，
    /// 另一份留著讓使用者對照「原本的表格長什麼樣」。
    /// </summary>
    private sealed record TopicMappingExport(
        int Version,
        string Label,
        string Description,
        int TreeTopicCount,
        int ConceptTopicCount,
        int StockCount,
        int LinkCount,
        IReadOnlyList<TopicExport> Topics);

    /// <summary>
    /// 一個族群節點。Source 分成 tree（F:J 五層分類）與 concept（沒有進樹的概念）。
    /// Category 再分固定族群、市場敘事、集團與客戶生態系——後三者不是供應鏈段位，
    /// 混在一起排熱度會看不出誰是誰。
    ///
    /// ParentIds 是複數：同一個名字可能掛在兩個母題底下（例如 FOPLP），
    /// 硬要它只有一個父節點就得把它拆成兩個節點，成員數會被重複計算。
    /// </summary>
    private sealed record TopicExport(
        string Id,
        string Name,
        string Source,
        string Category,
        int Depth,
        IReadOnlyList<string> ParentIds,
        IReadOnlyList<string> ChildIds,
        IReadOnlyList<string> Aliases,
        string? LinkedTopicId,
        bool? NeedsReview,
        string? MappingNote,
        IReadOnlyList<string> SourceConcepts,
        IReadOnlyList<string> DirectTickers,
        IReadOnlyList<IReadOnlyList<string>> Paths);

    /// <summary>
    /// 排行榜「族群」欄那一格：這檔股票要顯示哪一個大題材與當前題材。
    /// 挑法在 TopicAttributionResolver，是暫定規則不是 AI 判斷，畫面上要標明。
    /// </summary>
    private sealed record TopicAttributionExport(
        string Ticker,
        string? BigTopicId,
        string? BigTopicName,
        string? CurrentTopicId,
        string? CurrentTopicName,
        int TopicCount);

    private sealed record TopicNewsSourceExport(
        DateOnly Date, TimeOnly? Time, DateOnly EffectiveDate, string Subject, decimal Points);

    private sealed record TopicEventExport(
        string Date,
        string Ticker,
        string StockName,
        string Summary,
        string CatalystType,
        double Materiality,
        decimal? NewsPoints,
        decimal? CurrentContribution,
        IReadOnlyList<string> TopicNames,
        IReadOnlyList<string?> TopicIds,
        string Status);

    /// <summary>
    /// 單一期間的族群熱度。結構刻意跟 RankingExport 一致：
    /// 資料不足時只有 Message，前端照樣有話可說，不會是一片空白。
    /// </summary>
    private sealed record TopicPeriodExport(
        int PeriodDays,
        bool HasSufficientData,
        string? Message,
        string Period,
        IReadOnlyList<TopicHeatExport> Rows);

    private sealed record TopicHeatComparison(
        decimal Weight, decimal Score, decimal FundWeight, decimal BreadthWeight, decimal NewsWeight,
        int Rank, int MarketRankChange);

    private sealed record TopicHeatExport(
        string TopicId,
        int? RankChange,
        decimal FundRawShare,
        decimal FundScore,
        decimal? BreadthScore,
        decimal? WeightedPriceChangeRate,
        decimal? BreadthAdjustedPriceReactionRate,
        decimal? NewsScore,
        decimal CompositeScore,
        decimal FundWeight,
        decimal BreadthWeight,
        decimal NewsWeight,
        int MemberCount,
        int QuotedCount,
        int TopRankedCount,
        int RisingCount,
        decimal? ParticipationRate,
        decimal? RisingRate,
        decimal? DispersionRate,
        decimal? SingleStockPenalty,
        IReadOnlyList<TopicMemberExport> Members,
        TopicHeatComparison[]? Comparisons);

    /// <summary>
    /// 族群展開後的成員個股。MarketShare 與 Rank 是 null 代表這一檔在這個期間沒有成交資料
    /// （下市、剛上市、或者名單裡的代號本來就有誤），前端要顯示「—」而不是 0：
    /// 0 的意思是「有成交但金額極小」，跟「查不到」是兩件事。
    /// </summary>
    private sealed record TopicMemberExport(
        string Ticker,
        string? Name,
        string? Market,
        decimal? MarketShare,
        decimal? PriceChangeRate,
        int? Rank,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] decimal? DailyPriceChangeRate,
        decimal? WeeklyPriceChangeRate,
        decimal? MonthlyPriceChangeRate,
        bool? MonthlyFromListing);
}

public sealed record StaticSiteExportReport(
    string OutputDirectory,
    int FileCount,
    int SelectableDateCount,
    int TradingDayCount);
