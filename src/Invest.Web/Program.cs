using Invest.Web.Components;
using Invest.Web.Domain.Stocks;
using Invest.Web.Features.Assets.Ocr.Services;
using Invest.Web.Features.Assets.Services;
using Invest.Web.Features.Etfs.Dividends.Models;
using Invest.Web.Features.Etfs.Dividends.Services;
using Invest.Web.Features.MarketStructure.Services;
using Invest.Web.Features.Revenue;
using Invest.Web.Features.StockTopics.Models;
using Invest.Web.Features.StockTopics.Services;
using Invest.Web.Features.TradingValueRanking.Models;
using Invest.Web.Features.TradingValueRanking.Services;
using Invest.Web.Infrastructure.Database;
using Invest.Web.Infrastructure.Ai.Cli;
using Invest.Web.Infrastructure.Assets;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.MarketData.EtfDividends;
using Invest.Web.Infrastructure.MarketData.CorporateActions;
using Invest.Web.Infrastructure.MarketData.ForeignExchange;
using Invest.Web.Infrastructure.MarketData.IndexWeights;
using Invest.Web.Infrastructure.MarketData.Intraday;
using Invest.Web.Infrastructure.MarketData.Overview;
using Invest.Web.Infrastructure.MarketData.Reference;
using Invest.Web.Infrastructure.MarketData.PeriodHistory;
using Invest.Web.Infrastructure.MarketData.Turnover;
using Invest.Web.Infrastructure.MarketData.Tpex;
using Invest.Web.Infrastructure.MarketData.Twse;
using Invest.Web.Infrastructure.MarketData.UsStocks;
using Invest.Web.Infrastructure.MarketData.Structure;
using Invest.Web.Infrastructure.StaticSite;
using Invest.Web.Infrastructure.StockTopics;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

// 命令列模式：
//   dotnet run --project src/Invest.Web -- backfill [交易日數] [起始日期]
//   dotnet run --project src/Invest.Web -- backfill-bars [交易日數] [起始日期]
//   dotnet run --project src/Invest.Web -- backfill-etfs [交易日數] [起始日期]
//   dotnet run --project src/Invest.Web -- backfill-emerging [交易日數] [起始日期]
//   dotnet run --project src/Invest.Web -- backfill-tdr [交易日數] [起始日期]
//   dotnet run --project src/Invest.Web -- verify-kline-cache [交易日數] [起始日期]
//   dotnet run --project src/Invest.Web -- backfill-index-weights [交易日數] [--archive]
//   dotnet run --project src/Invest.Web -- backfill-us
//   dotnet run --project src/Invest.Web -- backfill-overview [--markets us,crypto|jp,kr]
//   dotnet run --project src/Invest.Web -- market-overview-intraday [--markets jp,kr] [--loop]
//   dotnet run --project src/Invest.Web -- market-turnover --markets us,jp,kr [--intraday]
//   dotnet run --project src/Invest.Web -- backfill-turnover-bars --markets us,jp,kr
//   dotnet run --project src/Invest.Web -- backfill-turnover --markets us,jp,kr [--since yyyy-MM-dd] [--overwrite]
//   dotnet run --project src/Invest.Web -- export   [輸出目錄]
//   dotnet run --project src/Invest.Web -- intraday [--loop|--probe]
//   dotnet run --project src/Invest.Web -- backfill-intraday-heat [--via-management-api]
//   dotnet run --project src/Invest.Web -- backfill-intraday-topic
//   dotnet run --project src/Invest.Web -- close-coverage check|check-before-today|repair|date yyyy-MM-dd|manifest <manifest.json>
//   dotnet run --project src/Invest.Web -- market-day
//   dotnet run --project src/Invest.Web -- export-market-calendar <輸出檔路徑>
//   dotnet run --project src/Invest.Web -- import-asset-operation-sheet
//   dotnet run --project src/Invest.Web -- sync     [保留交易日數]
//   dotnet run --project src/Invest.Web -- sync-fx
//   dotnet run --project src/Invest.Web -- verify
//   dotnet run --project src/Invest.Web -- status  [來源] [輸出檔]
//   dotnet run --project src/Invest.Web -- curve
//   dotnet run --project src/Invest.Web -- revenue [--backfill 月數] [--backfill-emerging 月數]
//   dotnet run --project src/Invest.Web -- alert   <來源> <error|warning> <訊息> [連結]
//   dotnet run --project src/Invest.Web -- alert-clear <來源>
//   dotnet run --project src/Invest.Web -- ocr-poc --input <圖片目錄> --truth <標準答案.json> --output <報告目錄>
//   OCR_WORKER_PASSWORD=<本機 Secret> dotnet run --project src/Invest.Web -- ocr-worker [--once]
// 這種位置引數不符合 CommandLineConfigurationProvider 的格式，會讓它丟例外，
// 所以不能原封不動傳給 CreateBuilder。
var command = args is [var first, ..] ? first.ToLowerInvariant() : null;
if (command is "stock-review-sync" or "asset-snapshot-sync")
{
    try
    {
        if (command == "stock-review-sync") await StockReviewSync.RunAsync(args[1..]);
        else await AssetSnapshotSync.RunAsync(args[1..]);
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error is PostgresException postgres
            ? $"{command} 失敗（PostgreSQL {postgres.SqlState}）。"
            : $"{command} 失敗（{error.GetType().Name}）。");
        Environment.ExitCode = 1;
    }
    return;
}
if (command == "asset-formulas")
{
    Console.Write(AssetPerformanceFormulas.BrowserModule());
    return;
}
var isConsoleCommand =
    command == "backfill-periods" ||
    command is "backfill" or "backfill-bars" or "backfill-index-weights" or "backfill-etfs" or "backfill-emerging" or "backfill-tdr" or "backfill-reference" or "close-coverage" or "verify-kline-cache" or "backfill-us" or "backfill-overview" or "crypto-overview" or "market-overview-intraday" or "market-turnover" or "backfill-turnover" or "backfill-turnover-bars" or "verify-turnover" or "sync-revenue-filings" or "verify-us-freshness" or "export" or "intraday" or "backfill-intraday-heat" or "backfill-intraday-topic"
        or "market-structure-intraday-audit" or "market-structure-audit" or "repair-market-indices" or "rebuild-market-structure" or "rebuild-intraday-ranking" or "sync" or "sync-fx" or "verify" or "status" or "curve" or "revenue" or "material-events" or "alert" or "alert-clear" or "ocr-poc" or "ocr-worker" or "market-day" or "export-market-calendar" or "import-asset-operation-sheet" or "etf-dividends";

string[] hostArgs = isConsoleCommand || command == "asset-preview" ? [] : args;

var builder = WebApplication.CreateBuilder(hostArgs);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.Configure<MarketDataOptions>(
    builder.Configuration.GetSection(MarketDataOptions.SectionName));
builder.Services.Configure<UsMarketDataOptions>(
    builder.Configuration.GetSection(UsMarketDataOptions.SectionName));
builder.Services.Configure<YahooScreenerMarketDataOptions>(
    builder.Configuration.GetSection(YahooScreenerMarketDataOptions.SectionName));

// 官方網站會擋掉沒有 User-Agent 的請求，這些 client 一定要帶。
builder.Services.AddHttpClient<TwseDailyQuoteClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TpexDailyQuoteClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TpexEmergingDailyQuoteClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TaiwanEtfCatalogClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TwseEtfDividendClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TpexEtfDividendClient>(ConfigureQuoteClient);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<EtfDividendProjectionService>();
builder.Services.AddTransient<EtfDividendCollector>();
builder.Services.AddHttpClient<TpexMarketIndexClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TwseNonRegularTradingClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TpexNonRegularTradingClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<MarketFlagClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<ListedCompanyClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<CorporateActionClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TwseHolidayCalendar>(ConfigureQuoteClient);

// 統一的「今天開不開盤」判定，intraday 探測跟休市日曆都在裡面。
builder.Services.AddScoped<TradingDayResolver>();

// 族群分類讀的是公開的 Google Sheet，一樣要帶 User-Agent 才不會被擋。
builder.Services.AddHttpClient<GoogleSheetTopicClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<AssetOperationSheetClient>(ConfigureQuoteClient);
builder.Services.AddTransient<AssetOperationSheetImporter>();

// 分類的最後兜底：交易所登記的產業別。
builder.Services.AddHttpClient<CompanyIndustryClient>(ConfigureQuoteClient);

// 使用者在人工編輯頁改過的族群分類，匯出時要套回樹上。
builder.Services.AddSingleton<TopicEditStore>();

// Supabase 族群權威來源（db/050_topic_source_authority_and_share_policy.sql）。
builder.Services.AddSingleton<TopicSheetCacheStore>();

builder.Services.AddHttpClient<StockUniverseClient>(ConfigureQuoteClient);
// MIS 連線沿用預設的連線池。2026-10-06 實測：曾試過把閒置 20 秒的連線丟掉、每輪重新連線，
// 結果每輪第一批請求有八成卡滿 15 秒逾時（舊連線池約兩到三成），整輪中位數從 88 秒拉長到 123 秒，已還原。
// 重用中的連線反而比每輪重新建立可靠。
builder.Services.AddHttpClient<MisIntradayClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<EmergingIntradayClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<IntradaySnapshotPublisher>()
    .ConfigurePrimaryHttpMessageHandler(IntradaySnapshotPublisher.CreatePrimaryHandler);
builder.Services.AddHttpClient<MarketOverviewIntradaySnapshotPublisher>();
builder.Services.AddHttpClient<CryptoOverviewPublisher>();
builder.Services.AddHttpClient<CryptoOverviewClient>(ConfigureQuoteClient);
builder.Services.AddTransient<CryptoOverviewCollector>();
builder.Services.AddHttpClient<MarketTurnoverSnapshotPublisher>();
// crumb 認證需要跨 GET/POST 帶同一組 cookie，handler 要固定用同一個 CookieContainer。
builder.Services.AddHttpClient(nameof(YahooScreenerMarketTurnoverClient), ConfigureQuoteClient)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        CookieContainer = new System.Net.CookieContainer(),
        UseCookies = true
    });
// 權值前 20 的官方原始資料。期交所月表的過去各期要從網頁封存取回，封存網站回應慢，逾時放寬。
builder.Services.AddHttpClient<TaifexIndexWeightClient>(client => { ConfigureQuoteClient(client); client.Timeout = TimeSpan.FromSeconds(120); });
builder.Services.AddHttpClient<TwseIssuedSharesClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<TpexMarketCapClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<RevenueClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<MaterialEventClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<MopsRevenueFilingClient>(ConfigureQuoteClient)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All
    });
builder.Services.AddHttpClient<TaifexExchangeRateClient>(ConfigureQuoteClient);

// 美股主要資料源：Yahoo Finance 公開 chart API，UsMarketDataDownloader 實際呼叫這支。
builder.Services.AddHttpClient<YahooFinanceDailyQuoteClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<YahooFinanceIntradayQuoteClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<NikkeiIndexDailyQuoteClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<PeriodSummaryClient>(ConfigureQuoteClient);
builder.Services.AddHttpClient<OfficialPeriodDataClient>(ConfigureQuoteClient);
builder.Services.AddSingleton<PeriodHistoryStore>();
builder.Services.AddTransient<PeriodHistoryBackfiller>();

// 備援：Alpha Vantage，目前沒有接線，留著在 Yahoo Finance 被擋時可以手動切回。
builder.Services.AddHttpClient<AlphaVantageDailyQuoteClient>(
    client => client.Timeout = TimeSpan.FromSeconds(30));

builder.Services.AddSingleton<DailyQuoteStore>();
builder.Services.AddSingleton<DailyReferenceStore>();
builder.Services.AddSingleton<ReferenceActionStore>();
builder.Services.AddSingleton<UsDailyQuoteStore>();
builder.Services.AddSingleton<MarketOverviewStore>();
builder.Services.AddSingleton<MarketTurnoverStore>();
builder.Services.AddSingleton<IntradayQuoteStore>();
builder.Services.AddSingleton<IntradayCurveStore>();
builder.Services.AddSingleton<IntradayTopicHeatStore>();
builder.Services.AddTransient<IntradayTopicHeatWorker>();
builder.Services.AddTransient<IntradayMarketStructureWorker>();
builder.Services.AddSingleton<MarketFlagStore>();
builder.Services.AddSingleton<RevenueStore>();
builder.Services.AddSingleton<RevenueFilingStore>();
builder.Services.AddTransient<RevenueFilingCollector>();
builder.Services.AddSingleton<MaterialEventStore>();
builder.Services.AddSingleton<DailyQuoteSyncStore>();
builder.Services.AddSingleton<HeartbeatStore>();
builder.Services.AddSingleton<SiteAlertStore>();
builder.Services.AddSingleton<SchemaMigrations>();
builder.Services.AddSingleton<ExchangeRateStore>();
builder.Services.AddTransient<MarketDataDownloader>();
builder.Services.AddTransient<ReferenceDownloader>();
builder.Services.AddTransient<UsMarketDataDownloader>();
builder.Services.AddTransient<MarketOverviewDownloader>();
builder.Services.AddTransient<IMarketOverviewIntradayQuoteClient>(services =>
    services.GetRequiredService<YahooFinanceIntradayQuoteClient>());
builder.Services.AddTransient<MarketOverviewIntradayCollector>();
builder.Services.AddTransient<YahooScreenerMarketTurnoverClient>();
builder.Services.AddTransient<MarketTurnoverCollector>();
builder.Services.AddTransient<MarketTurnoverBackfiller>();
builder.Services.AddSingleton<TurnoverLeaderBarStore>(services => new(services.GetRequiredService<IHostEnvironment>()));
builder.Services.AddTransient<TurnoverLeaderBarBackfiller>();
builder.Services.AddSingleton<TradingValueRankingCalculator>();
builder.Services.AddSingleton<TradingValueRankingQueryService>();
builder.Services.AddSingleton<IndexWeightStore>();
builder.Services.AddSingleton<IndexWeightService>();
builder.Services.AddTransient<IndexWeightBackfiller>();
builder.Services.AddSingleton<MarketStructureQueryService>();
builder.Services.AddTransient<MarketIndexRepairService>();
builder.Services.AddTransient<MarketStructureAuditService>();
builder.Services.AddTransient<StaticSiteExporter>();
builder.Services.AddSingleton(_ => new ClaudeCodeCliRunner(
    OcrAgentExecutableResolver.Resolve(OcrAgentKind.Claude)));
builder.Services.AddSingleton(_ => new CodexCliRunner(
    OcrAgentExecutableResolver.Resolve(OcrAgentKind.Codex)));
builder.Services.AddSingleton<AgentQuotaRouter>(services =>
    new AgentQuotaRouter(
        [
            services.GetRequiredService<ClaudeCodeCliRunner>(),
            services.GetRequiredService<CodexCliRunner>()
        ],
        OcrAgentRouterOptions.FromEnvironment()));
builder.Services.AddSingleton<OcrEngineFallbackPolicy>();
builder.Services.AddTransient<IOcrPassCheckpointStore, InMemoryOcrPassCheckpointStore>();
builder.Services.AddTransient<IAiOcrRecognizer, AiOcrOrchestrator>();
builder.Services.AddTransient<OcrExecutionCoordinator>();
builder.Services.AddTransient<OcrPocRunner>();
builder.Services.AddSingleton<OcrRecognitionValidator>();
builder.Services.AddTransient<OcrWorkerRunner>();

var app = builder.Build();

if (command == "asset-preview")
{
    await Invest.Web.Features.Assets.Preview.AssetPerformancePreview.RunAsync(app);
    return;
}

if (command is "market-structure-intraday-audit")
{
    if (args.Length < 3) throw new ArgumentException("market-structure-intraday-audit <raw-json> <output-json> [--all-db]");
    try
    {
        var allDatabase = args.Contains("--all-db");
        var results = await app.Services.GetRequiredService<MarketStructureAuditService>().AuditAsync(args[1], allDatabase);
        await File.WriteAllTextAsync(args[2], System.Text.Json.JsonSerializer.Serialize(new
        {
            note = allDatabase ? "DB保留精度／欄位的診斷；非原raw hash逐位重播，尾段時間為run記錄時間。" : "同輪完整raw組裝；不選另一時點價格。",
            results
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Console.WriteLine($"盤中驗證 {results.Count} 輪；" + string.Join("、", results.GroupBy(x => x.Twse.DataStatus + "/" + x.Tpex.DataStatus).Select(x => x.Key + "=" + x.Count())));
        if (results.Count == 0 || results.Any(x => x.Twse.DataStatus == "insufficient" || x.Tpex.DataStatus == "insufficient")) Environment.ExitCode = 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine("盤中唯讀驗證失敗：" + exception.GetType().Name);
        Environment.ExitCode = 1;
    }
    return;
}

if (command is "repair-market-indices")
{
    var count = await app.Services.GetRequiredService<MarketIndexRepairService>().RepairAsync(Console.WriteLine);
    Console.WriteLine($"修復 {count} 個既有交易日的指數；未新增衍生資料。");
    return;
}
if (command is "market-structure-audit")
{
    var results = await app.Services.GetRequiredService<MarketStructureQueryService>().CalculateAllCloseAsync();
    if (args.Length > 1)
        await File.WriteAllTextAsync(args[1], System.Text.Json.JsonSerializer.Serialize(results.Values,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    Console.WriteLine($"市場結構全量驗證：{results.Count} 個交易日");
    foreach (var market in new[] { Market.Twse, Market.Tpex })
    {
        var rows = results.Values.Select(x => market == Market.Twse ? x.Twse : x.Tpex).ToArray();
        Console.WriteLine($"{market}：" + string.Join("、", rows.GroupBy(x => x.StatusCode).Select(x => $"{x.Key}={x.Count()}")));
        var insufficient = results.Where(x => (market == Market.Twse ? x.Value.Twse : x.Value.Tpex).DataStatus == "insufficient").ToArray();
        foreach (var (date, result) in insufficient)
            Console.WriteLine($"{date:yyyy-MM-dd} {market}：{string.Join(',', (market == Market.Twse ? result.Twse : result.Tpex).ReasonCodes)}");
        if (insufficient.Length > 0) Environment.ExitCode = 1;
    }
    return;
}
if (command is "rebuild-intraday-ranking")
{
    if (!IntradaySnapshotPublisher.IsPublishingConfigured(app.Configuration))
        throw new InvalidOperationException("缺少既有盤中 Storage 發布設定，停止，不使用假值。");
    var publisher = app.Services.GetRequiredService<IntradaySnapshotPublisher>();
    var store = app.Services.GetRequiredService<DailyQuoteStore>();
    var history = await store.LoadAllAsync();
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Asia/Taipei").DateTime);
    var raw = await publisher.TryLoadLatestPublishedSnapshotAsync(today, includeEmerging: true);
    if (raw is null && history.Count > 0)
        raw = await publisher.TryLoadLatestPublishedSnapshotAsync(history[^1].TradingDate, includeEmerging: true);
    if (raw is null) { Console.WriteLine("沒有適用的真實盤中快照，等待下一輪。"); return; }
    var ranking = new IntradayRankingProjection(history).Calculate(raw.Snapshot, raw.CapturedAt);
    if (!await publisher.PublishRankingAsync(raw, ranking))
        throw new InvalidOperationException("盤中 raw 已改變或排行未發布，不能視為成功。");
    Console.WriteLine($"已重建盤中排行 {raw.TradeDate:yyyy-MM-dd} run {raw.RunId}，{ranking.Rows.Count} 檔；{RankingSortOrders.RulesVersion}。");
    return;
}

if (command is "rebuild-market-structure")
{
    if (!IntradaySnapshotPublisher.IsPublishingConfigured(app.Configuration))
        throw new InvalidOperationException("缺少既有盤中Storage發佈設定，停止，不使用假值。");
    var publisher = app.Services.GetRequiredService<IntradaySnapshotPublisher>();
    var store = app.Services.GetRequiredService<DailyQuoteStore>();
    var latestDay = await store.LoadLatestAsync();
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Asia/Taipei").DateTime);
    var raw = await publisher.TryLoadLatestPublishedSnapshotAsync(today);
    if (raw is null && latestDay is not null)
        raw = await publisher.TryLoadLatestPublishedSnapshotAsync(latestDay.TradingDate);
    if (raw is null) { Console.WriteLine("無適用的既有raw快照，保留來源狀態，等待下一輪。"); return; }
    var result = await app.Services.GetRequiredService<MarketStructureQueryService>().CalculateIntradayAsync(raw.RunId, raw.Snapshot, raw.CapturedAt);
    var published = await publisher.PublishMarketStructureAsync(raw.RunId, result);
    Console.WriteLine($"同輪重算 {raw.TradeDate:yyyy-MM-dd} run {raw.RunId}：上市 {result.Twse.DisplayName}／上櫃 {result.Tpex.DisplayName}；發布={published.Published}");
    if (!published.Published)
        throw new InvalidOperationException("盤中raw已更新或結構未發布；請確認最新輪次後重試，不能將本次發布視為成功。");
    return;
}

if (command is "backfill")
{
    await RunBackfillAsync(app.Services, args);
    return;
}

if (command is "backfill-index-weights")
{
    var days = args.Length > 1 && int.TryParse(args[1], out var parsedDays) && parsedDays > 0 ? parsedDays : 10;
    var report = await app.Services.GetRequiredService<IndexWeightBackfiller>()
        .RunAsync(days, args.Contains("--archive"), Console.WriteLine);
    Console.WriteLine($"權值前 20 原始資料：新增 {report.Saved}、略過 {report.Skipped}、失敗 {report.Failed}。");
    if (report.Failed > 0) Environment.ExitCode = 1;
    return;
}

if (command is "close-coverage")
{
    Environment.ExitCode = await RunCloseCoverageAsync(app.Services, args);
    return;
}

if (command is "backfill-periods")
{
    using var scope = app.Services.CreateScope();
    var data = await scope.ServiceProvider.GetRequiredService<TradingValueRankingQueryService>().GetDataSetAsync();
    if (args.Length > 2 && args[1] == "--export-only")
    {
        var selected = args.Skip(3).ToHashSet(StringComparer.Ordinal);
        var subset = new MarketDataSet
        {
            Stocks = data.Stocks.Where(s => selected.Count == 0 || selected.Contains(s.Ticker)).ToArray(),
            DailyTrading = data.DailyTrading.Where(r => selected.Count == 0 || selected.Contains(r.Ticker)).ToArray(),
            MarketIndices = data.MarketIndices, PriceAdjustments = data.PriceAdjustments
        };
        var dates = data.DailyTrading.Select(r => r.TradingDate).Distinct().Order().ToArray();
        var count = await StaticSiteExporter.WriteKLineExportsAsync(args[2], subset,
            RankingDates.Selectable(dates), data.PriceAdjustments, dates[^1], CancellationToken.None,
            scope.ServiceProvider.GetRequiredService<PeriodHistoryStore>());
        Console.WriteLine($"已從本輪 data 與週期摘要匯出 {count} 檔 K 線至 {Path.GetFullPath(args[2])}。");
        return;
    }
    var tickers = args.Skip(1).Where(a => a != "--warmup60" && a != "--refresh-existing").ToArray();
    var warmup = args.Contains("--warmup60") ? 59 : 239;
    var failed = await scope.ServiceProvider.GetRequiredService<PeriodHistoryBackfiller>().BackfillAsync(
        data, tickers, warmup, new Progress<string>(Console.WriteLine), CancellationToken.None,
        args.Contains("--refresh-existing"));
    if (failed > 0) Environment.ExitCode = 1;
    return;
}

if (command is "backfill-bars")
{
    await RunDailyBarBackfillAsync(app.Services, args);
    return;
}

if (command is "backfill-etfs")
{
    await RunEtfBackfillAsync(app.Services, args);
    return;
}

if (command is "backfill-emerging")
{
    await RunEmergingBackfillAsync(app.Services, args);
    return;
}

if (command is "backfill-tdr")
{
    await RunTdrBackfillAsync(app.Services, args);
    return;
}

if (command is "backfill-reference")
{
    await RunReferenceBackfillAsync(app.Services, args);
    return;
}

if (command is "verify-kline-cache")
{
    await RunDailyBarCacheVerificationAsync(app.Services, args);
    return;
}

if (command is "backfill-us")
{
    await RunUsBackfillAsync(app.Services);
    return;
}

if (command is "crypto-overview")
{
    using var scope = app.Services.CreateScope();
    try
    {
        if (args.Length < 3 || args[1] is not ("prepare" or "publish"))
            throw new ArgumentException("crypto-overview prepare|publish ABS_DIRECTORY [--bootstrap] [--data-commit SHA]");
        var directory = Path.GetFullPath(args[2]);
        var path = Path.Combine(directory, "stage.json");
        if (args[1] == "prepare")
        {
            var collector = scope.ServiceProvider.GetRequiredService<CryptoOverviewCollector>();
            var stage = await collector.PrepareAsync(args.Contains("--bootstrap"));
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(stage, CryptoOverviewJson.Options));
            Console.WriteLine($"九幣收集完成；來源 {stage.Snapshot.SourceAsOf:O}，完整日線 {stage.Snapshot.Daily?.AsOf ?? "未到齊"}。");
        }
        else
        {
            var stage = System.Text.Json.JsonSerializer.Deserialize<CryptoOverviewStage>(await File.ReadAllBytesAsync(path), CryptoOverviewJson.Options)
                ?? throw new InvalidOperationException("加密 staging 無效。");
            var index = Array.IndexOf(args, "--data-commit");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("publish 必須指定 --data-commit。");
            var publisher = scope.ServiceProvider.GetRequiredService<CryptoOverviewPublisher>();
            var pointer = await publisher.PublishAsync(stage, args[index + 1], args.Contains("--retain-daily"));
            Console.WriteLine($"加密快照發布成功；SHA256 {pointer.Sha256}，來源 {pointer.SourceAsOf:O}。");
        }
    }
    catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or ArgumentException
        or System.Text.Json.JsonException or IOException or KeyNotFoundException)
    {
        // 不輸出可能包含端點／權杖的 HTTP exception 內容。
        Console.Error.WriteLine(exception is HttpRequestException ? "加密資料連線失敗，請檢查來源／Storage HTTP 狀態。" : exception.Message);
        Environment.ExitCode = 1;
    }
    return;
}

if (command is "backfill-overview")
{
    await RunMarketOverviewBackfillAsync(app.Services, args);
    return;
}

if (command is "market-overview-intraday")
{
    await RunMarketOverviewIntradayAsync(app.Services, args);
    return;
}

if (command is "market-turnover")
{
    await RunMarketTurnoverAsync(app.Services, args);
    return;
}

if (command is "backfill-turnover")
{
    await RunMarketTurnoverBackfillAsync(app.Services, args);
    return;
}

if (command is "backfill-turnover-bars")
{
    await RunTurnoverLeaderBarsAsync(app.Services, args);
    return;
}

if (command is "verify-turnover")
{
    await RunMarketTurnoverCheckAsync(app.Services, args);
    return;
}

if (command is "sync-revenue-filings")
{
    await RunRevenueFilingSyncAsync(app.Services);
    return;
}

if (command is "verify-us-freshness")
{
    await RunUsFreshnessCheckAsync(app.Services);
    return;
}

if (command is "export")
{
    try
    {
        await RunExportAsync(app.Services, args);
    }
    catch (Exception exception)
    {
        // 命令列匯出失敗要回傳非零狀態，但不要讓 Windows 把未處理的
        // .NET 例外升級成 Invest.Web.exe 應用程式錯誤對話框。
        Console.Error.WriteLine($"匯出失敗：{exception.Message}");
        Console.Error.WriteLine(exception);
        Environment.ExitCode = 1;
    }

    return;
}

if (command is "etf-dividends")
{
    try
    {
        await RunEtfDividendCommandAsync(app.Services, args);
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"ETF 配息命令失敗：{exception.Message}");
        Environment.ExitCode = 1;
    }

    return;
}

if (command is "import-asset-operation-sheet")
{
    await RunAssetOperationSheetImportAsync(app.Services, args);
    return;
}

if (command is "intraday")
{
    if (args.Any(argument =>
        string.Equals(argument, "--probe", StringComparison.OrdinalIgnoreCase)))
    {
        await RunIntradayProbeAsync(app.Services);
    }
    else
    {
        await RunIntradayAsync(app.Services, args);
    }

    return;
}

if (command is "backfill-intraday-heat")
{
    await RunIntradayHeatBackfillAsync(app.Services, args);
    return;
}

if (command is "backfill-intraday-topic")
{
    await RunIntradayTopicBackfillAsync(app.Services);
    return;
}

if (command is "sync")
{
    await RunSyncAsync(app.Services, args);
    return;
}

if (command is "sync-fx")
{
    await RunExchangeRateSyncAsync(app.Services, args);
    return;
}

if (command is "verify")
{
    Environment.ExitCode = await RunVerifyAsync(app.Services);
    return;
}

if (command is "market-day")
{
    Environment.ExitCode = await RunMarketDayAsync(app.Services);
    return;
}

if (command is "export-market-calendar")
{
    await RunExportMarketCalendarAsync(app.Services, args);
    return;
}

if (command is "status")
{
    await RunStatusAsync(app.Services, args);
    return;
}

if (command is "alert" or "alert-clear")
{
    await RunAlertAsync(app.Services, command, args);
    return;
}

if (command is "curve")
{
    await RunCurveAsync(app.Services);
    return;
}

if (command is "revenue")
{
    await RunRevenueAsync(app.Services, args);
    return;
}

if (command is "material-events")
{
    await RunMaterialEventAsync(app.Services, args);
    return;
}

if (command is "ocr-poc")
{
    try
    {
        var runner = app.Services.GetRequiredService<OcrPocRunner>();
        await runner.RunAsync(args);
    }
    catch (OcrAllAgentsQuotaExhaustedException exception)
    {
        Console.Error.WriteLine($"OCR 暫停：Claude 與 Codex 訂閱額度都不足（Pass={exception.Pass}）。");
        if (exception.RetryAfter is { } retryAfter)
        {
            Console.Error.WriteLine($"可於約 {retryAfter.LocalDateTime:yyyy-MM-dd HH:mm:ss} 後重試。");
        }

        Environment.ExitCode = 32;
    }
    catch (OcrNoAvailableAgentException exception)
    {
        Console.Error.WriteLine($"OCR 沒有可用的訂閱 Agent（Pass={exception.Pass}）：{string.Join(", ", exception.Reasons.Values)}");
        Environment.ExitCode = 33;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"OCR POC 失敗：{exception.Message}");
        Console.Error.WriteLine(exception);
        Environment.ExitCode = 1;
    }

    return;
}

if (command is "ocr-worker")
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancelHandler;

    try
    {
        var runner = app.Services.GetRequiredService<OcrWorkerRunner>();
        await runner.RunAsync(args, cancellation.Token);
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Console.WriteLine("D+ OCR Worker 已停止。");
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"D+ OCR Worker 啟動失敗：{exception.Message}");
        Environment.ExitCode = 1;
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }

    return;
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

static void ConfigureQuoteClient(HttpClient client)
{
    client.Timeout = TimeSpan.FromSeconds(60);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 "
        + "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/javascript, */*; q=0.01");
}

/// <summary>
/// 把排行榜輸出成靜態網站。排行頁是 Interactive Server，本機不開就看不到，
/// 所以先在本機把所有篩選組合算好，再把產出丟到免費的靜態空間。
/// </summary>
static async Task RunExportAsync(IServiceProvider services, string[] args)
{
    var outputDirectory = Path.GetFullPath(args.Length > 1 ? args[1] : "publish/site");

    using var scope = services.CreateScope();
    var exporter = scope.ServiceProvider.GetRequiredService<StaticSiteExporter>();

    Console.WriteLine($"輸出靜態網站到 {outputDirectory}");

    var progress = new Progress<string>(Console.WriteLine);
    var report = await exporter.ExportAsync(outputDirectory, progress);

    Console.WriteLine();
    Console.WriteLine(
        $"完成。{report.TradingDayCount} 個交易日、"
        + $"{report.SelectableDateCount} 個可選基準日、{report.FileCount} 個檔案。");
}

static async Task RunEtfDividendCommandAsync(IServiceProvider services, string[] args)
{
    if (args.Length < 2 || args[1] is "--help" or "help")
    {
        Console.WriteLine("etf-dividends collect --as-of YYYY-MM-DD --directory ABS --summary-file ABS");
        Console.WriteLine("etf-dividends export --as-of YYYY-MM-DD --directory ABS --output ABS");
        Console.WriteLine("etf-dividends verify --input ABS --as-of YYYY-MM-DD [--sha256 HEX] [--batch-id ID]");
        Console.WriteLine("etf-dividends accept-review --batch-id ID --market twse|tpex --directory ABS --reason TEXT --evidence-url HTTPS");
        return;
    }

    static string Option(string[] values, string name)
    {
        var index = Array.FindIndex(values, value => string.Equals(value, name, StringComparison.Ordinal));
        if (index < 0 || index + 1 >= values.Length || values[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"缺少必要參數 {name}。");
        return values[index + 1];
    }

    static string AbsoluteOption(string[] values, string name)
    {
        var path = Option(values, name);
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException($"{name} 必須是絕對路徑。");
        return Path.GetFullPath(path);
    }

    static DateOnly AsOf(string[] values)
    {
        var value = Option(values, "--as-of");
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new ArgumentException("--as-of 格式必須是 YYYY-MM-DD。");
        return date;
    }

    var subcommand = args[1].ToLowerInvariant();
    if (subcommand == "collect")
    {
        var date = AsOf(args);
        var root = AbsoluteOption(args, "--directory");
        var summaryPath = AbsoluteOption(args, "--summary-file");
        using var scope = services.CreateScope();
        var collector = scope.ServiceProvider.GetRequiredService<EtfDividendCollector>();
        var summary = await collector.CollectAsync(date, new EtfDividendStore(root));
        Directory.CreateDirectory(Path.GetDirectoryName(summaryPath)!);
        await File.WriteAllTextAsync(summaryPath, JsonSerializer.Serialize(summary,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        Console.WriteLine($"status={summary.Status}; batchId={summary.BatchId}; markets={summary.Markets.Count}");
        if (summary.Message is not null) Console.WriteLine(summary.Message);
        Environment.ExitCode = summary.Status == "partial" ? 2 : 0;
        return;
    }

    if (subcommand == "export")
    {
        var date = AsOf(args);
        var root = AbsoluteOption(args, "--directory");
        var output = AbsoluteOption(args, "--output");
        var projection = services.GetRequiredService<EtfDividendProjectionService>();
        var payload = await projection.BuildAsync(new EtfDividendStore(root), date);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            WriteIndented = true
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, options);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllBytesAsync(output, bytes);
        Console.WriteLine($"output={output}; bytes={bytes.Length}; batchId={payload.BatchId ?? "none"}");
        return;
    }

    if (subcommand == "verify")
    {
        var input = AbsoluteOption(args, "--input");
        var date = AsOf(args);
        var bytes = await File.ReadAllBytesAsync(input);
        var expectedHashIndex = Array.FindIndex(args, value => value == "--sha256");
        if (expectedHashIndex >= 0)
        {
            if (expectedHashIndex + 1 >= args.Length) throw new ArgumentException("--sha256 缺少值。");
            var actualHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actualHash, args[expectedHashIndex + 1], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ETF 配息檔 SHA256 與預期值不符。");
        }

        var expectedBatchIndex = Array.FindIndex(args, value => value == "--batch-id");
        string? expectedBatchId = null;
        if (expectedBatchIndex >= 0)
        {
            if (expectedBatchIndex + 1 >= args.Length)
                throw new ArgumentException("--batch-id 缺少值。");
            expectedBatchId = args[expectedBatchIndex + 1];
        }

        var payload = JsonSerializer.Deserialize<EtfDividendExport>(bytes,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("ETF 配息檔為空或不是有效 JSON。");
        EtfDividendExportValidator.Validate(payload, date, expectedBatchId);

        Console.WriteLine($"驗證成功：{input}");
        return;
    }

    if (subcommand == "accept-review")
    {
        var root = AbsoluteOption(args, "--directory");
        var batchId = Option(args, "--batch-id");
        var market = Option(args, "--market").ToLowerInvariant();
        var reason = Option(args, "--reason");
        if (!Uri.TryCreate(Option(args, "--evidence-url"), UriKind.Absolute, out var evidenceUri))
            throw new ArgumentException("--evidence-url 必須是 HTTPS 網址。");
        await new EtfDividendStore(root).WriteDecisionAsync(batchId, market, reason, evidenceUri, CancellationToken.None);
        Console.WriteLine($"已寫入不可變版本決策：batchId={batchId}; market={market}");
        return;
    }

    throw new ArgumentException("未知的 etf-dividends 子命令；請使用 --help 查看用法。");
}

static async Task RunAssetOperationSheetImportAsync(IServiceProvider services, string[] args)
{
    var write = args.Contains("--write", StringComparer.OrdinalIgnoreCase);
    if (write)
    {
        Console.Error.WriteLine(
            "已停用舊版 --write：完整 48 欄、刪除同步、營收創高與 Google hash 對帳 "
            + "必須透過 asset-operation-sync Edge Function 執行。此命令只允許 dry-run。"
        );
        Environment.ExitCode = 2;
        return;
    }

    using var scope = services.CreateScope();
    var importer = scope.ServiceProvider.GetRequiredService<AssetOperationSheetImporter>();

    Console.WriteLine("開始執行 Google Sheet → Supabase 操作表 dry-run（不寫入）。");

    var report = await importer.RunAsync(write);
    foreach (var warning in report.Warnings)
    {
        Console.WriteLine($"警告：{warning}");
    }

    foreach (var ignored in report.IgnoredColumns)
    {
        Console.WriteLine(
            $"未投影欄位：{ignored.SourceColumn}「{ignored.Label}」；"
            + $"非空資料 {ignored.NonEmptyValueCount} 格。");
    }

    if (report.Errors.Count > 0)
    {
        foreach (var error in report.Errors)
        {
            Console.Error.WriteLine($"錯誤：{error}");
        }

        Environment.ExitCode = 1;
        return;
    }

    Console.WriteLine(
        $"完成：來源 {report.SourceRowCount} 列；新增 {report.AddedCount}、"
        + $"更新 {report.UpdatedCount}、不變 {report.UnchangedCount}；"
        + $"Supabase 既有 {report.ExistingCount} 列。"
        + " 尚未寫入；正式同步請使用 asset-operation-sync Edge Function。");
}

/// <summary>
/// 只探測一次全市場 MIS，不寫入資料庫或公開快照。
///
/// 手動診斷 MIS 的健康狀態。單一熱門股無法代表整個
/// 一批約 150 檔的請求路徑，因此沿用正式收集器的完整清單與批次邏輯。
/// </summary>
static async Task RunIntradayProbeAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var universeClient = scope.ServiceProvider.GetRequiredService<StockUniverseClient>();
    var quoteClient = scope.ServiceProvider.GetRequiredService<MisIntradayClient>();
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(quoteClient.RecoveryMode ? 15 : 3));
    var dailyQuoteStore = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();

    // 跟正式收集器一樣：公開清單失敗退回資料庫備援時，要剔除存成 TPEX 的興櫃，否則探測的
    // 覆蓋率分母含 MIS 根本沒有的代號。讀不到最近行情就不剔除，探測不能因此失敗。
    var knownEmerging = new HashSet<string>(StringComparer.Ordinal);

    try
    {
        knownEmerging = (await dailyQuoteStore.LoadLatestAsync(cts.Token))?.Quotes
            .Where(quote => quote.Market == Market.Emerging)
            .Select(quote => quote.Ticker)
            .ToHashSet(StringComparer.Ordinal) ?? knownEmerging;
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
        Console.WriteLine($"讀不到最近的盤後行情，探測不剔除興櫃：{exception.Message}");
    }

    var universe = await universeClient.GetTickersAsync(knownEmerging, cts.Token);
    var snapshot = await quoteClient.GetQuotesAsync(universe, cts.Token);

    var coverage = new IntradayStockCoverage(universe.Count,
        snapshot.Quotes.Count(quote => quote.Kind == StockKind.CommonStock),
        new IntradayCarryForward.CarryReport(snapshot.MissingTickers.Count, 0, 0, 0));
    if (!coverage.HasMinimumQuotes || coverage.HasExcessiveBatchLoss)
    {
        throw new InvalidOperationException(
            $"MIS 全市場探測收到 {coverage.Available}/{coverage.Requested} 檔，整批失敗 {coverage.Carry.Missing} 檔。");
    }

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var today = DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei).DateTime);

    var dateNote = snapshot.TradeDate == today
        ? "今天的交易日資料。"
        : $"目前仍是 {snapshot.TradeDate:yyyy-MM-dd}；開盤前允許，正式收集器會繼續等今天資料。";

    Console.WriteLine(
        $"MIS 全市場探測成功：交易日 {snapshot.TradeDate:yyyy-MM-dd}、"
        + $"清單 {universe.Count} 檔、報價 {snapshot.Quotes.Count} 檔、"
        + $"整批失敗缺席 {snapshot.MissingTickers.Count} 檔、"
        + $"指數 {snapshot.MarketIndices.Count} 個；{dateNote}");
}

/// <summary>
/// 抓一輪（或整個交易時段）的盤中報價寫進資料庫。
///
/// 累計成交量是自開盤起算，所以單跑一次也拿得到當日完整數字，
/// 中午才從別台電腦開始跑不會少算。--loop 只是為了留下一輪一輪的軌跡。
/// </summary>
static async Task RunIntradayAsync(IServiceProvider services, string[] args)
{
    // --tail：興櫃尾段。13:35 上市櫃收盤之後到 15:05 興櫃收盤之前，只更新興櫃（見 CollectionSchedule.EmergingIntradayEnd）。
    var tail = args.Contains("--tail", StringComparer.OrdinalIgnoreCase);
    var loop = tail || args.Contains("--loop", StringComparer.OrdinalIgnoreCase);
    var source = Environment.GetEnvironmentVariable("INTRADAY_SOURCE") ?? Environment.MachineName;

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var sessionEnd = tail ? CollectionSchedule.EmergingIntradayEnd : CollectionSchedule.IntradayEnd;
    IntradaySnapshot? frozenSnapshot = null;
    var interval = CollectionSchedule.IntradayInterval;

    using var scope = services.CreateScope();
    var universeClient = scope.ServiceProvider.GetRequiredService<StockUniverseClient>();
    var etfCatalogClient = scope.ServiceProvider.GetRequiredService<TaiwanEtfCatalogClient>();
    var quoteClient = scope.ServiceProvider.GetRequiredService<MisIntradayClient>();
    var emergingClient = scope.ServiceProvider.GetRequiredService<EmergingIntradayClient>();
    var store = scope.ServiceProvider.GetRequiredService<IntradayQuoteStore>();
    var dailyQuoteStore = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();
    var marketFlagClient = scope.ServiceProvider.GetRequiredService<MarketFlagClient>();
    var marketFlagStore = scope.ServiceProvider.GetRequiredService<MarketFlagStore>();
    var snapshotPublisher = scope.ServiceProvider.GetRequiredService<IntradaySnapshotPublisher>();
    var topicWorker = scope.ServiceProvider.GetRequiredService<IntradayTopicHeatWorker>();
    var marketStructureWorker = scope.ServiceProvider.GetRequiredService<IntradayMarketStructureWorker>();
    var curveStore = scope.ServiceProvider.GetRequiredService<IntradayCurveStore>();
    var alertStore = scope.ServiceProvider.GetRequiredService<SiteAlertStore>();
    var twseQuoteClient = scope.ServiceProvider.GetRequiredService<TwseDailyQuoteClient>();
    var corporateActionClient = scope.ServiceProvider.GetRequiredService<CorporateActionClient>();
    var referenceStore = scope.ServiceProvider.GetRequiredService<DailyReferenceStore>();
    var actionStore = scope.ServiceProvider.GetRequiredService<ReferenceActionStore>();

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };
    topicWorker.Start(cts.Token);
    marketStructureWorker.Start(cts.Token);

    // 收工時要靠這三個數字判斷這一場到底算成功還是失敗，所以每一輪的結果都要記。
    var writtenRounds = 0;
    var staleRounds = 0;
    var failedRounds = 0;
    var rejectedRounds = 0;
    var withheldCoverageRounds = 0;
    var cdnPublishFailures = 0;
    var diagnosticPath = Environment.GetEnvironmentVariable("INTRADAY_ALERT_DIAGNOSTIC");
    string? pendingCdnDiagnostic = null;

    void SaveCdnDiagnostic(string message)
    {
        if (string.IsNullOrEmpty(diagnosticPath)) return;
        try
        {
            File.WriteAllText(diagnosticPath, message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"無法保存盤中發布診斷（{error.GetType().Name}）。");
        }
    }

    var failureCircuitBreaker = new IntradayFailureCircuitBreaker();
    IntradayCollectorAlert NewWarningAlert(string alertSource) => new(
        alertSource,
        (message, token) => alertStore.RaiseAsync(alertSource, "warning", message, null, token),
        token => alertStore.ResolveAsync(alertSource, token));

    var coverageAlert = NewWarningAlert("盤中報價缺漏");
    var etfAlert = NewWarningAlert("ETF 盤中報價");

    Task UpdateCoverageAlertAsync(string? warning) => coverageAlert.UpdateAsync(warning, cts.Token);

    // 整場要紅燈時，先把原因寫進診斷檔，鈴鐺才看得到為什麼，不必翻執行紀錄（2026-12-23 使用者定案）。
    // 發布失敗已經有更詳細的診斷，不覆寫。訊息會公開顯示，不放例外原文。
    InvalidOperationException SessionFailure(string message, string? publicMessage = null, Exception? inner = null)
    {
        if (cdnPublishFailures == 0)
        {
            SaveCdnDiagnostic(publicMessage ?? message);
        }

        return new InvalidOperationException(message, inner);
    }

    // 成交金額的逐輪累加狀態。必須活過整個迴圈，不能每輪重建，
    // 否則每一輪都變回「現價 × 全日累計量」。
    var turnoverAccumulator = new IntradayTurnoverAccumulator();

    // 單批讀取失敗時沿用上一輪剛收到的報價，不為了一批的抖動丟掉整輪（見 IntradayCarryForward）。
    var carryForward = new IntradayCarryForward();

    // 分層抓取：熱門股與持倉每輪問、冷門股輪流問（見 IntradayRefreshPlanner）。
    // 預設開啟；repo 變數 INTRADAY_TIERED=false 可關閉，下一棒起恢復每輪全市場。
    var refreshPlanner = new IntradayRefreshPlanner(IntradayRefreshPlanner.IsEnabled(
        scope.ServiceProvider.GetRequiredService<IConfiguration>()));
    IReadOnlySet<string> holdingTickers = new HashSet<string>(StringComparer.Ordinal);
    var holdingsRefreshAt = DateTimeOffset.MinValue;

    // 持倉代號開場讀一次、之後每 30 分鐘更新；讀不到就沿用上一份（第一次讀不到則暫時沒有），
    // 10 分鐘後再試。持倉只決定「多問哪幾檔」，不能因此讓收集停下來。
    async Task RefreshHoldingTickersAsync(DateTimeOffset now, DateTimeOffset localNow)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            holdingTickers = await IntradayHoldingTickers.LoadAsync(timeout.Token);
            holdingsRefreshAt = now + TimeSpan.FromMinutes(30);
            Console.WriteLine($"{localNow:HH:mm:ss} 使用者持倉台股 {holdingTickers.Count} 檔，每輪都問。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
        {
            holdingsRefreshAt = now + TimeSpan.FromMinutes(10);
            Console.WriteLine(
                $"{localNow:HH:mm:ss} 讀不到使用者持倉（{exception.GetType().Name}），沿用上一份 {holdingTickers.Count} 檔，10 分鐘後再試。");
        }
    }

    // ETF 官方名冊的 ETF 裡，有一小撮 MIS 本來就查不到（10/05 夜間實測約 9 檔上櫃債券 ETF），
    // 所以覆蓋率門檻不是 100%。低於門檻的輪次會在日誌裡標出來，超過兩成輪次缺漏時亮黃色警報（IntradayEtfGapMonitor）。
    const double minEtfCoverage = 0.85;
    var etfGaps = new IntradayEtfGapMonitor();

    // 年初基準只需指數欄位，所以走只讀指數的入口，不要為了兩三個數字
    // 把三百多天的全市場個股報價全部反序列化。
    var dailyIndexHistory = await dailyQuoteStore.LoadMarketIndicesAsync(cts.Token);
    // 市場熱絡只用前收、成交值與指數，與權息還原無關。不能經由排行榜資料集載入，
    // 否則 TPEx 除權息來源暫時失敗會讓一整場即時報價根本無法開始收集。
    var historySnapshots = await dailyQuoteStore.LoadAllAsync(cts.Token);
    var rankingProjection = new IntradayRankingProjection(historySnapshots);
    var historicalDataSet = ToMarketHeatHistory(historySnapshots, null);

    // 盤中的基準價、週與今年以來漲跌、今天的還原倍數：和盤後同一套規則（見 IntradayAdjustment）。
    // 這是加值資訊，任何一步失敗都不能讓報價收集開不了工——退回 MIS 的昨收、沒有週／年漲跌。
    IntradayAdjustment? adjustment = null;
    var heatHistoryAdjusted = false;
    var adjustmentRetryAt = DateTimeOffset.MinValue;

    try
    {
        var references = await referenceStore.LoadAllAsync(cts.Token);
        var book = await actionStore.LoadAsync(cts.Token);
        var actions = book.Actions;

        // 事件簿是每天盤後更新的；今天的除權息公告在昨晚就公布了，但這個月之後才新增的事件要現場補。
        try
        {
            var taipeiToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei).DateTime);
            var monthStart = new DateOnly(taipeiToday.Year, taipeiToday.Month, 1);
            var fresh = await corporateActionClient.GetAllKindsAsync(
                monthStart, monthStart.AddMonths(1).AddDays(-1), cts.Token);
            actions = ReferenceActionStore.Merge(book, fresh, [], DateTimeOffset.UtcNow).Actions;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
        {
            Console.WriteLine($"本月除權息事件現場補查失敗，用 data 分支的事件簿：{exception.Message}");
        }

        adjustment = new IntradayAdjustment(historySnapshots, references, actions);
        Console.WriteLine(
            $"還原權息資料：歷史 {historySnapshots.Count} 個交易日、官方參考價 {references.Count} 天、除權息事件 {actions.Count} 筆。");
    }
    catch (Exception exception) when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
    {
        Console.WriteLine($"還原權息資料載入失敗，這一場盤中只用 MIS 的昨收（沒有週與今年以來漲跌）：{exception.Message}");
    }

    // 成交額預估的校準曲線活過整個交易時段就好，不必每一輪重新查一次資料庫。
    var turnoverCalibration = await LoadTurnoverCalibrationAsync(
        curveStore, OfficialTurnover.ByDate(historicalDataSet.DailyTrading), cts.Token);

    // 個股清單擺在迴圈裡拿。開場拿不到就整場結束的話，交易所那支 API 抖一下就報銷一天。
    IReadOnlyList<(Market Market, string Ticker)>? universe = null;
    IReadOnlyList<(Market Market, string Ticker)>? tdrUniverse = null;

    // 公開個股清單是交易所現行公司名單（而不是資料庫備援清單）時，「名單上有、MIS 卻沒回報價」才能判成停止交易
    //（筆記 #84）。備援清單可能含已終止上市的公司，這種判斷就不成立。
    var universeIsOfficial = false;

    // 興櫃是額外資料源，偶爾一輪讀不到不能讓排行與市場成交額跟著抖一下（興櫃約占 1%）。
    // 同一個交易日內沿用上一輪的興櫃最多三輪（約 6 分鐘），再讀不到就如實不含興櫃。
    const int maxEmergingCarryRounds = 3;
    IReadOnlyList<IntradayQuote> lastEmergingQuotes = [];
    DateOnly? lastEmergingDate = null;
    var emergingMissedRounds = 0;

    // 上市、上櫃名冊分開讀，讀不到的那邊用備援清單頂著、每 2 分鐘再試（見 IntradayEtfRoster）。
    var etfRoster = new IntradayEtfRoster();
    IReadOnlyList<(Market Market, string Ticker)> previousDayEtfs = [];
    IntradaySnapshot? publishedToday = null;
    var publishedSeedTried = false;

    // 今天網站上最後一份快照：盤中換棒接續報價、ETF 名冊備援共用，讀到一次就留著。讀不到回傳 null。
    async Task<IntradaySnapshot?> LoadPublishedAsync(DateOnly tradeDate, DateTimeOffset localNow)
    {
        if (publishedToday?.TradeDate == tradeDate)
        {
            return publishedToday;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            publishedToday = await snapshotPublisher.TryLoadLatestSnapshotAsync(tradeDate, timeout.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
        {
            Console.WriteLine($"{localNow:HH:mm:ss} 讀不到今天已發布的快照（{exception.GetType().Name}）。");
        }

        return publishedToday;
    }

    async Task RefreshEtfRosterAsync(DateOnly tradeDate, DateTimeOffset now, DateTimeOffset localNow)
    {
        var before = etfRoster.Universe?.Count ?? 0;
        await etfRoster.ReadAsync(etfCatalogClient.GetMarketAsync, now, cts.Token);

        if (etfRoster.NeedsBackup)
        {
            var published = await LoadPublishedAsync(tradeDate, localNow);
            etfRoster.UseBackup(
                (published?.Quotes ?? []).Where(quote => quote.Kind == StockKind.Etf).Select(quote => (quote.Market, quote.Ticker)),
                previousDayEtfs);
        }

        if (etfRoster.FailureSummary is { } failure)
        {
            Console.WriteLine(
                $"{localNow:HH:mm:ss} ETF 名冊更新失敗：{failure}，先用備援清單 {etfRoster.BackupTickers.Count} 檔"
                + $"{(etfRoster.HasMissingMarket ? "（仍有市場沒有清單可用）" : string.Empty)}，"
                + $"{IntradayEtfRoster.RetryInterval.TotalMinutes:0} 分鐘後再試。");
        }

        Console.WriteLine($"{localNow:HH:mm:ss} ETF 清單共 {etfRoster.Universe?.Count ?? 0} 檔。");

        // 名冊晚到時，接續快照的那一次已經過了：新增的 ETF 在這裡補接，不會只剩熱門那 100 檔。
        if (publishedSeedTried && publishedToday is { } seed && seed.TradeDate == tradeDate
            && (etfRoster.Universe?.Count ?? 0) > before)
        {
            SeedGroup(seed, tradeDate, localNow, "etf", etfRoster.Universe);
        }
    }

    // 把已發布的報價放回來沿用；已經有報價的代號不動。
    int SeedGroup(
        IntradaySnapshot published, DateOnly tradeDate, DateTimeOffset localNow,
        string group, IReadOnlyList<(Market Market, string Ticker)>? list)
    {
        var snapshotAt = published.ListedCapturedAt ?? localNow;
        var tickers = (list ?? []).Select(item => item.Ticker).ToHashSet(StringComparer.Ordinal);
        IntradayQuote[] quotes = [.. published.Quotes.Where(quote => tickers.Contains(quote.Ticker))];
        refreshPlanner.Seed(tradeDate, quotes,
            (published.Suspended ?? []).Select(item => item.Ticker).Where(tickers.Contains), snapshotAt);
        return carryForward.Seed(group, tradeDate, quotes, snapshotAt);
    }

    // 盤中換棒的第一輪：把今天網站上最後一份快照放回來沿用。讀不到就照舊先問完全市場。
    async Task SeedFromPublishedAsync(DateOnly tradeDate, DateTimeOffset localNow)
    {
        if (await LoadPublishedAsync(tradeDate, localNow) is not { Quotes.Count: > 0 } published)
        {
            Console.WriteLine($"{localNow:HH:mm:ss} 沒有今天已發布的快照可以接續，第一輪先問完全市場。");
            return;
        }

        var seeded = SeedGroup(published, tradeDate, localNow, "stock", universe)
            + SeedGroup(published, tradeDate, localNow, "etf", etfRoster.Universe)
            + SeedGroup(published, tradeDate, localNow, "tdr", tdrUniverse);

        Console.WriteLine(
            $"{localNow:HH:mm:ss} 接續今天 {TimeZoneInfo.ConvertTime(published.ListedCapturedAt ?? localNow, taipei):HH:mm} "
            + $"已發布的快照 {seeded} 檔，第一輪只等熱門股。");
    }

    // ETF、TDR 整路都讀不到時，當成「全部整批失敗」交給補洞沿用，不能讓整批從這一輪的快照消失。
    async Task<IntradaySnapshot> AskOrCarryAsync(
        string label,
        IReadOnlyList<(Market Market, string Ticker)> asked,
        DateOnly tradeDate,
        DateTimeOffset localNow,
        Func<Task<IntradaySnapshot>> ask)
    {
        try
        {
            return await ask();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
        {
            Console.WriteLine($"{localNow:HH:mm:ss} {label} 盤中報價失敗，沿用先前的報價：{exception.Message}");
            return new IntradaySnapshot { TradeDate = tradeDate, Quotes = [], MissingTickers = asked };
        }
    }

    // 發布之後接著問冷門股，到點就停。回傳還沒問到的檔數（含失敗）。
    // 這一段出錯只影響冷門股的新舊，不能算成這一輪失敗。
    async Task<int> CollectColdPhaseAsync(
        IReadOnlyList<IntradayColdTicker> cold, DateOnly tradeDate, DateTimeOffset startedAt, DateTimeOffset until)
    {
        var received = 0;
        var failed = 0;
        var answered = 0;

        try
        {
            var left = await quoteClient.CollectColdAsync(cold, until - startedAt, batch =>
            {
                var at = DateTimeOffset.UtcNow;
                answered += batch.Asked.Count;

                if (batch.TradeDate != tradeDate)
                {
                    failed += batch.Asked.Count;
                    refreshPlanner.ObserveCold(tradeDate, at, batch.Asked, [], batch.Asked);
                    return;
                }

                received += batch.Quotes.Count;
                carryForward.Absorb(
                    batch.Kind switch { StockKind.Etf => "etf", StockKind.Tdr => "tdr", _ => "stock" },
                    tradeDate, at, batch.Quotes);
                refreshPlanner.ObserveCold(tradeDate, at, batch.Asked, batch.Quotes, []);
            }, cts.Token);
            refreshPlanner.ObserveSpeed(answered, DateTimeOffset.UtcNow - startedAt);

            Console.WriteLine(
                $"{startedAt:HH:mm:ss} 冷門接續：收到 {received} 檔、失敗 {failed} 檔、留到下一輪 {left} 檔，"
                + $"耗時 {(DateTimeOffset.UtcNow - startedAt).TotalSeconds:0} 秒。");
            return left + failed;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
        {
            Console.WriteLine($"{startedAt:HH:mm:ss} 冷門接續中斷（{exception.GetType().Name}），下一輪再問。");
            return cold.Count;
        }
    }

    // 有補洞才印，平常的輪次不多一行。悄悄少了的代號若沒補（一次少太多），這裡會看得出來。
    static void ReportCarry(DateTimeOffset localNow, string label, IntradayCarryForward.CarryReport report)
    {
        if (report.Missing == 0 && report.Vanished == 0)
        {
            return;
        }

        Console.WriteLine(
            $"{localNow:HH:mm:ss} {label}報價補洞：整批失敗缺席 {report.Missing} 檔（沿用上一輪 {report.CarriedMissing} 檔）、"
            + $"回應正常卻悄悄少了 {report.Vanished} 檔（沿用上一輪 {report.CarriedVanished} 檔）。"
            + (report.KeptMissing > 0 ? $"另有 {report.KeptMissing} 檔連續失敗或太久沒更新，保留最後報價並標示時間。" : string.Empty));
    }

    // 今天沒有報價、而且確定是停止交易的標的（含停牌前最後收盤）。回傳 null 代表這一輪沒有判斷。
    // 判斷本身在 IntradayAdjustment.DescribeSuspendedRound（有單元測試）；這裡只負責把這一輪問過哪些代號交給它、寫日誌。
    static IReadOnlyList<IntradaySuspendedQuote>? DescribeSuspendedQuotes(
        IntradayAdjustment adjustment,
        IntradaySnapshot snapshot,
        IReadOnlyList<(Market Market, string Ticker)>? universe,
        IReadOnlyList<(Market Market, string Ticker)>? etfUniverse,
        IReadOnlyList<(Market Market, string Ticker)>? tdrUniverse,
        IReadOnlyList<string> knownAbsent,
        IReadOnlySet<string> failed,
        bool universeIsOfficial,
        DateTimeOffset localNow)
    {
        var askedGroups = new List<IReadOnlyList<string>> { knownAbsent };

        foreach (var list in new[] { universe, etfUniverse, tdrUniverse })
        {
            if (list is not null)
            {
                askedGroups.Add([.. list.Select(item => item.Ticker)]);
            }
        }

        var round = adjustment.DescribeSuspendedRound(snapshot, askedGroups, failed, universeIsOfficial);

        if (round.Suspended is null && round.AbsentCount > IntradayAdjustment.MaxAbsentCandidates)
        {
            Console.WriteLine(
                $"{localNow:HH:mm:ss} 沒有報價的代號有 {round.AbsentCount} 檔，多到不像停牌（多半是 MIS 異常），這一輪不判斷停止交易。");
        }
        else if (round.Suspended is { Count: > 0 } suspended)
        {
            Console.WriteLine(
                $"{localNow:HH:mm:ss} 停止交易 {suspended.Count} 檔：{string.Join("、", suspended.Select(item => item.Ticker))}。");
        }

        return round.Suspended;
    }

    try
    {
        Console.WriteLine($"來源標記：{source}");
        Console.WriteLine(loop
            ? $"每 {interval.TotalMinutes:0} 分鐘一輪，撐到 {sessionEnd:HH\\:mm} 為止。"
            : "抓一輪後結束。");
        Console.WriteLine();

        var roundStartedAt = DateTimeOffset.MinValue;
        DateTimeOffset? coldPhaseEnd = null;

        for (var firstRound = true; ; firstRound = false)
        {
            if (!firstRound)
            {
                if (!loop)
                {
                    break;
                }

                // 下一輪的時刻對齊時鐘，不是「從現在起再等 interval」：
                // 後者會把每一輪的工作時間疊進輪距裡，說好的 2 分鐘會走成 2 分半。
                var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);
                // 發布後問過冷門股的輪次，問到幾點就是下一輪幾點；其他輪次照時鐘格子，
                // 分層時段內超時改等下一個整分鐘，不空等到下一個 2 分鐘格子。
                var next = coldPhaseEnd ?? refreshPlanner.NextRound(roundStartedAt, now);
                coldPhaseEnd = null;

                if (next < now)
                {
                    next = now;
                }

                // 過了 13:35 還有收盤價沒補齊就繼續（最晚 13:50），不能因為前一輪拖過頭就少收最後一輪。
                var closingPending = !tail && refreshPlanner.ClosingPending(DateOnly.FromDateTime(now.DateTime), next);

                if (TimeOnly.FromDateTime(next.DateTime) > sessionEnd && !closingPending)
                {
                    if (!tail && refreshPlanner.Enabled && writtenRounds > 0
                        && refreshPlanner.ClosingRemaining(now) is > 0 and var remaining)
                    {
                        Console.WriteLine($"{now:HH:mm:ss} 還有 {remaining} 檔沒問到收盤價，維持最後一次的報價。");
                    }

                    Console.WriteLine("已過收盤時間，結束。");
                    break;
                }

                // 颱風假這種臨時休市不會事先知道，但長相很好認：MIS 一直答得出來，
                // 日期卻始終停在上一個交易日。開盤一小時後還是這樣就收工，不空轉到 13:35。
                // 只要有任何一輪是「失敗」而不是「日期對不上」，就分不出休市與故障，繼續跑。
                if (writtenRounds == 0
                    && staleRounds > 0
                    && withheldCoverageRounds == 0
                    && failedRounds == 0
                    && rejectedRounds == 0
                    && TimeOnly.FromDateTime(next.DateTime) > CollectionSchedule.IntradayGiveUp)
                {
                    Console.WriteLine(
                        $"到 {CollectionSchedule.IntradayGiveUp:HH\\:mm} 為止 {staleRounds} 輪都是上一個交易日的資料，"
                        + "判定今天沒有開盤，提早收工。");
                    break;
                }

                await Task.Delay(next - now, cts.Token);
            }

            var capturedAt = DateTimeOffset.UtcNow;
            var localTime = TimeZoneInfo.ConvertTime(capturedAt, taipei);
            var today = DateOnly.FromDateTime(localTime.DateTime);
            roundStartedAt = localTime;

            try
            {
                IntradaySnapshot snapshot;
                // 這一輪 ETF 不完整的原因；null 代表完整。
                string? etfGap = null;
                var stockCoverageWarning = false;
                // 全市場個股是否齊全。熱門個股夠就發布，但報價夠新的個股占成交值不到 95% 時不寫量能曲線（見 IntradayStockCoverage.WholeMarketComplete）。
                var wholeMarketComplete = true;

                // 這一輪「查詢失敗」的代號，以及 ETF／TDR 這一路有沒有併進來。判斷停止交易時，
                // 查詢失敗的代號只是這一輪沒讀到，不是停牌，必須排除；沒併進來的 ETF／TDR 整路都不判斷。
                var roundFailed = new HashSet<string>(StringComparer.Ordinal);
                var etfRoundMerged = false;
                var tdrRoundMerged = false;
                IntradayRefreshPlan? roundPlan = null;
                // 時間到還沒問到的熱門股：不是失敗，沿用上一次的報價，發布後最先補問。
                IReadOnlySet<string> hotUnasked = new HashSet<string>();

                if (tail)
                {
                    // 尾段（13:35～15:05）：只有興櫃還在交易。上市櫃、ETF、TDR 凍結成 CDN 上最後一輪的樣子——
                    // 收盤後再問 MIS 只會得到掛單中價，不是成交價。凍結的報價連同已算好的基準價與
                    // 週、月、年漲跌一起沿用；只有舊版沒帶月漲跌時補算這個欄位。
                    frozenSnapshot ??= await snapshotPublisher.TryLoadLatestSnapshotAsync(today, cts.Token);

                    if (frozenSnapshot is null)
                    {
                        // 今天沒有開盤（颱風假之類），或收集器今天一輪都沒寫成：沒有可以凍結的上市櫃資料，
                        // 尾段什麼都不用做，正常收工，不能因此讓整棒轉紅。
                        Console.WriteLine(
                            $"{localTime:HH:mm:ss} CDN 上沒有 {today:yyyy-MM-dd} 的盤中快照，尾段沒有可以凍結的上市櫃資料，結束。");
                        break;
                    }

                    snapshot = frozenSnapshot;
                }
                else
                {
                    if (universe is null)
                    {
                        // 最近一個交易日的行情：已知的興櫃代號與六碼 TDR 名單都從這裡來。
                        // 讀不到時兩者都退回「不知道」，不能因此讓整場收集開不了工。
                        DailyQuoteSnapshot? latestDaily = null;

                        try
                        {
                            latestDaily = await dailyQuoteStore.LoadLatestAsync(cts.Token);
                        }
                        catch (Exception exception)
                            when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                        {
                            Console.WriteLine(
                                $"{localTime:HH:mm:ss} 讀不到最近的盤後行情，不剔除興櫃、這一場只收主清單內的 TDR：{exception.Message}");
                        }

                        // 興櫃在資料庫裡存成 TPEX（securities.market 的 check constraint 不允許 EMERGING）：
                        // 交易所公開清單不含興櫃，但資料庫備援清單會含，而 MIS 沒有興櫃、查了只回空殼。
                        // 2026-10-06 公開清單暫時失敗、改用備援的 2,373 檔，其中 392 檔是興櫃：
                        // 白占三批請求，還把 80% 的健康門檻從 1,585 檔墊高到 1,899 檔，MIS 只答得出 1,976 檔，
                        // 每輪都在門檻邊緣，有五輪因此被判定殘缺而丟掉。
                        var knownEmerging = (latestDaily?.Quotes ?? [])
                            .Where(quote => quote.Market == Market.Emerging)
                            .Select(quote => quote.Ticker)
                            .ToHashSet(StringComparer.Ordinal);

                        universe = await universeClient.GetTickersAsync(knownEmerging, cts.Token);
                        universeIsOfficial = !universeClient.LastLoadUsedFallback;
                        Console.WriteLine($"{localTime:HH:mm:ss} 個股清單共 {universe.Count} 檔。");

                        // 六碼 TDR 不在公司基本資料名單裡，用最近一個交易日行情裡已知的 TDR 另外問
                        //（四碼 TDR 已在主清單，同一輪就會依名稱解析成 TDR）。
                        var mainTickers = universe.Select(item => item.Ticker).ToHashSet(StringComparer.Ordinal);
                        tdrUniverse = [.. (latestDaily?.Quotes ?? [])
                            .Where(quote => quote.Kind == StockKind.Tdr
                                && !mainTickers.Contains(quote.Ticker))
                            .Select(quote => (quote.Market, quote.Ticker))];
                        Console.WriteLine($"{localTime:HH:mm:ss} 六碼 TDR 清單共 {tdrUniverse.Count} 檔。");

                        previousDayEtfs = [.. (latestDaily?.Quotes ?? [])
                            .Where(quote => quote.Kind == StockKind.Etf)
                            .Select(quote => (quote.Market, quote.Ticker))];

                        // 開盤初期今天的成交值還排不出名次，先用最近一個交易日的成交值決定哪些是熱門。
                        refreshPlanner.SeedPreviousDay((latestDaily?.Quotes ?? [])
                            .GroupBy(quote => quote.Ticker, StringComparer.Ordinal)
                            .ToDictionary(
                                group => group.Key, group => group.Max(quote => quote.TradingValue), StringComparer.Ordinal));

                        // 處置與全額交割不會在交易時段中途變動，開場抓一次寫進 market_flags 就夠。
                        // 盤中頁面直接讀那張表，不再沿用 manifest.json 裡「上次盤後 export」時的舊快照
                        // ——那份最晚在前一天 18:00 產生，跨過午夜到今天盤中之間解禁的個股會顯示錯誤。
                        try
                        {
                            var dispositions = await marketFlagClient.GetCurrentAsync(today, cts.Token);
                            var alteredTrading = await marketFlagClient.GetAlteredTradingAsync(cts.Token);

                            await marketFlagStore.SaveAsync(dispositions, alteredTrading, cts.Token);

                            Console.WriteLine(
                                $"{localTime:HH:mm:ss} 更新交易限制名單：處置 {dispositions.Count} 檔、"
                                + $"全額交割 {alteredTrading.Count} 檔。");
                        }
                        catch (Exception exception)
                            when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                        {
                            // 抓不到就沿用資料庫裡上一場留下的名單，不能因此讓整場報價收集跟著中止。
                            Console.WriteLine(
                                $"{localTime:HH:mm:ss} 交易限制名單更新失敗，沿用舊名單：{exception.Message}");
                        }
                    }

                    // 第一輪讀名冊；有任一邊讀不到就在這裡定期重試，讀到官方名冊就換掉備援清單。
                    if (etfRoster.ShouldRead(capturedAt))
                    {
                        await RefreshEtfRosterAsync(today, capturedAt, localTime);
                    }

                    var etfUniverse = etfRoster.Universe;

                    if (capturedAt >= holdingsRefreshAt)
                    {
                        await RefreshHoldingTickersAsync(capturedAt, localTime);
                    }

                    // 盤中換棒：用今天已發布的快照接續，第一輪只等熱門股，不必先問完全市場（2026-12-22 使用者定案）。
                    if (loop && !publishedSeedTried && refreshPlanner.Enabled
                        && TimeOnly.FromDateTime(localTime.DateTime.AddSeconds(1)) >= IntradayRefreshPlanner.TieredFrom)
                    {
                        publishedSeedTried = true;

                        if (writtenRounds == 0)
                        {
                            await SeedFromPublishedAsync(today, localTime);
                        }
                    }

                    var plan = refreshPlanner.Plan(localTime, universe, etfUniverse, tdrUniverse, holdingTickers);
                    roundPlan = plan;
                    var misWatch = System.Diagnostics.Stopwatch.StartNew();

                    // 分層輪：個股、ETF、TDR 混在一起問，時間到就先發布（2026-12-24 使用者定案）。
                    // 三份清單都空代表熱門股的收盤價已經發布，這一輪只把剛補到的冷門股收盤價發布出去。
                    var hotRound = plan.Hot.Count > 0
                        ? await quoteClient.CollectHotAsync(
                            plan.Hot, CollectionSchedule.HotPhaseLastStart, CollectionSchedule.HotPhaseLimit, cts.Token)
                        : null;
                    hotUnasked = hotRound?.Unasked ?? hotUnasked;
                    snapshot = hotRound?.Stocks ?? (plan.Stocks.Count > 0
                        ? await quoteClient.GetQuotesAsync(plan.Stocks, cts.Token)
                        : new IntradaySnapshot { TradeDate = today, Quotes = [] });
                    var askedStocks = IntradayRefreshPlan.Asked(plan.Stocks, hotUnasked);
                    refreshPlanner.Observe(snapshot.TradeDate, capturedAt, askedStocks, snapshot.Quotes, snapshot.MissingTickers);
                    var hotStockCount = plan.Full ? 0 : askedStocks.Count;
                    var hotStockMissing = plan.Full ? 0 : snapshot.MissingTickers.Count;

                    // 先嘗試沿用同日剛收到的報價，再檢查能否產生全市場排行與量能。
                    // 分層時這一輪沒問的個股沿用最後一次的報價並標示時間，超過 20 分鐘的也保留。
                    snapshot = snapshot with
                    {
                        Quotes = carryForward.Complete(
                            "stock",
                            snapshot.TradeDate,
                            capturedAt,
                            snapshot.Quotes,
                            snapshot.MissingTickers,
                            required: false,
                            plan.Requested(plan.Stocks, hotUnasked)),
                        MarketIndices = carryForward.CompleteIndices(
                            snapshot.TradeDate, capturedAt, snapshot.MarketIndices)
                    };
                    ReportCarry(localTime, "個股", carryForward.LastReport);
                    roundFailed.UnionWith(snapshot.MissingTickers.Select(item => item.Ticker));
                    var staleBefore = capturedAt - IntradayCarryForward.MaxAge;

                    // 發布只看熱門個股（2026-12-21 使用者定案）：冷門股輪不到、過期或整批失敗只通知，不擋整輪。
                    var hotCoverage = IntradayHotCoverage.Measure(
                        refreshPlanner.PublishGateStocks(plan, universe, holdingTickers),
                        snapshot.Quotes,
                        snapshot.MissingTickers,
                        carryForward.KeptFailures,
                        staleBefore);
                    var coverage = new IntradayStockCoverage(universe.Count,
                        snapshot.Quotes.Count(quote => quote.Kind == StockKind.CommonStock), carryForward.LastReport,
                        askedStocks.Count, hotStockCount, hotStockMissing, hotCoverage,
                        IntradayStockCoverage.MeasureFreshTurnover(
                            universe.Select(item => item.Ticker).Where(ticker => !refreshPlanner.SuspendedTickers.Contains(ticker)),
                            snapshot.Quotes, refreshPlanner.TurnoverWeight, staleBefore, carryForward.KeptFailures));
                    wholeMarketComplete = coverage.WholeMarketComplete;
                    if (snapshot.TradeDate == today && coverage.NeedsNotice)
                    {
                        var loss = coverage.HasExcessiveBatchLoss
                            ? $"整批取價缺漏 {coverage.Carry.Missing}/{askedStocks.Count} 檔，超過 {MisIntradayClient.BatchLossWarningShare:P0}。"
                            : $"整批取價缺漏 {coverage.Carry.Missing}/{askedStocks.Count} 檔。";
                        if (coverage.HasExcessiveHotLoss)
                        {
                            loss += $" 熱門層缺漏 {coverage.HotMissing}/{coverage.HotAsked} 檔，超過 {IntradayStockCoverage.HotLossWarningShare:P0}。";
                        }

                        if (coverage.HasExpiredQuotes)
                        {
                            loss += $" {coverage.Carry.Expired} 檔超過 {IntradayCarryForward.MaxAge.TotalMinutes:0} 分鐘沒有更新，保留最後報價並標示時間。";
                        }

                        if (!coverage.WholeMarketComplete)
                        {
                            loss += (coverage.FreshTurnoverShare is { } share ? $" 報價夠新的個股占成交值 {share:P1}" : " 沒有成交值可以比較")
                                + $"（{coverage.Current}/{coverage.Requested} 檔），本輪不寫入量能曲線。";
                        }

                        Console.WriteLine($"{localTime:MM/dd HH:mm} {loss} 其中 {coverage.Carry.CarriedMissing} 檔沿用上一次的舊報價，"
                            + $"共有 {coverage.Available} 檔個股報價；熱門個股 {hotCoverage.Available}/{hotCoverage.Count} 檔有夠新的報價。"
                            + (coverage.CanPublish ? "本輪繼續驗證並發布。"
                                : "熱門個股報價不足，盤中繼續收集，網站沿用有效的盤中或盤後排行。"));

                        // 只有熱門股真的缺漏才亮黃色警報；冷門股過期只留在上面那行日誌。
                        if (coverage.NeedsWarning)
                        {
                            stockCoverageWarning = true;
                            var warning = coverage.DescribeWarning(localTime);
                            await UpdateCoverageAlertAsync(warning);
                        }

                        if (!coverage.CanPublish)
                        {
                            withheldCoverageRounds++;
                            failureCircuitBreaker.RecordSuccess();
                            continue;
                        }
                    }

                    // 這一輪 ETF 是否不完整：連備援清單都沒有、查詢失敗、日期不符或覆蓋率偏低都算。
                    // 用備援清單而報價齊全不算缺漏。
                    if (etfUniverse is not { Count: > 0 } || etfRoster.HasMissingMarket)
                    {
                        etfGap = etfRoster.FailureSummary ?? "沒有 ETF 清單";
                    }

                    if (etfUniverse is { Count: > 0 })
                    {
                        try
                        {
                            var etfSnapshot = hotRound?.Etfs ?? (plan.Etfs.Count > 0
                                ? await AskOrCarryAsync("ETF", plan.Etfs, snapshot.TradeDate, localTime,
                                    () => quoteClient.GetEtfQuotesAsync(plan.Etfs, cts.Token))
                                : new IntradaySnapshot { TradeDate = snapshot.TradeDate, Quotes = [] });
                            if (plan.Etfs.Count > 0 && etfSnapshot.MissingTickers.Count == plan.Etfs.Count)
                            {
                                etfGap ??= "ETF 報價整批查詢失敗";
                            }

                            if (etfSnapshot.TradeDate == snapshot.TradeDate)
                            {
                                refreshPlanner.Observe(
                                    etfSnapshot.TradeDate, capturedAt, IntradayRefreshPlan.Asked(plan.Etfs, hotUnasked),
                                    etfSnapshot.Quotes, etfSnapshot.MissingTickers);
                                var etfQuotes = carryForward.Complete(
                                    "etf",
                                    etfSnapshot.TradeDate,
                                    capturedAt,
                                    etfSnapshot.Quotes,
                                    etfSnapshot.MissingTickers,
                                    required: false,
                                    plan.Requested(plan.Etfs, hotUnasked));
                                ReportCarry(localTime, "ETF", carryForward.LastReport);
                                etfRoundMerged = true;
                                roundFailed.UnionWith(etfSnapshot.MissingTickers.Select(item => item.Ticker));

                                snapshot = snapshot with
                                {
                                    Quotes = [.. snapshot.Quotes, .. etfQuotes]
                                };

                                // 連續失敗後只供顯示的舊報價不算收到，ETF 長時間讀不到仍要通知。
                                var etfCurrent = etfQuotes.Count - carryForward.LastReport.KeptMissing;

                                if (etfCurrent < etfUniverse.Count * minEtfCoverage)
                                {
                                    etfGap ??= $"只有 {etfCurrent}/{etfUniverse.Count} 檔有夠新的報價";
                                    Console.WriteLine(
                                        $"{localTime:HH:mm:ss} ETF 盤中報價只有 {etfCurrent}/{etfUniverse.Count} 檔，"
                                        + $"低於 {minEtfCoverage:P0}。");
                                }
                            }
                            else
                            {
                                etfGap ??= "ETF 報價日期與個股不同";
                                Console.WriteLine(
                                    $"{localTime:HH:mm:ss} ETF API 日期 {etfSnapshot.TradeDate:yyyy-MM-dd} "
                                    + $"與個股 {snapshot.TradeDate:yyyy-MM-dd} 不同，本輪不併入 ETF。");
                            }
                        }
                        catch (Exception exception)
                            when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                        {
                            // ETF 是額外資料源；個股快照已通過健康檢查時，不能因 ETF 端點抖動
                            // 丟掉整個市場的盤中輪次。
                            etfGap ??= "ETF 報價查詢失敗";
                            Console.WriteLine(
                                $"{localTime:HH:mm:ss} ETF 盤中報價失敗，本輪保留個股：{exception.Message}");
                        }
                    }

                    if (tdrUniverse is { Count: > 0 })
                    {
                        try
                        {
                            var tdrSnapshot = hotRound?.Tdrs ?? (plan.Tdrs.Count > 0
                                ? await AskOrCarryAsync("六碼 TDR", plan.Tdrs, snapshot.TradeDate, localTime,
                                    () => quoteClient.GetTdrQuotesAsync(plan.Tdrs, cts.Token))
                                : new IntradaySnapshot { TradeDate = snapshot.TradeDate, Quotes = [] });

                            if (tdrSnapshot.TradeDate == snapshot.TradeDate)
                            {
                                refreshPlanner.Observe(
                                    tdrSnapshot.TradeDate, capturedAt, IntradayRefreshPlan.Asked(plan.Tdrs, hotUnasked),
                                    tdrSnapshot.Quotes, tdrSnapshot.MissingTickers);
                                var tdrQuotes = carryForward.Complete(
                                    "tdr",
                                    tdrSnapshot.TradeDate,
                                    capturedAt,
                                    tdrSnapshot.Quotes,
                                    tdrSnapshot.MissingTickers,
                                    required: false,
                                    plan.Requested(plan.Tdrs, hotUnasked));
                                ReportCarry(localTime, "TDR", carryForward.LastReport);
                                tdrRoundMerged = true;
                                roundFailed.UnionWith(tdrSnapshot.MissingTickers.Select(item => item.Ticker));

                                snapshot = snapshot with
                                {
                                    Quotes = [.. snapshot.Quotes, .. tdrQuotes]
                                };
                            }
                        }
                        catch (Exception exception)
                            when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                        {
                            Console.WriteLine(
                                $"{localTime:HH:mm:ss} 六碼 TDR 盤中報價失敗，本輪不含：{exception.Message}");
                        }
                    }

                    misWatch.Stop();
                    // 沒問到的不能算進速度，否則時間到的輪次看起來反而比較快。
                    var askedCount = plan.Total - hotUnasked.Count;
                    refreshPlanner.ObserveSpeed(askedCount, misWatch.Elapsed);
                    // 沒問到就不能判斷是不是停牌。
                    roundFailed.UnionWith(hotUnasked);
                    Console.WriteLine(plan.Full
                        ? $"{localTime:HH:mm:ss} 全市場抓取（{plan.Reason}）：本輪問 MIS {plan.Total} 檔，"
                            + $"耗時 {misWatch.Elapsed.TotalSeconds:0} 秒。"
                        : $"{localTime:HH:mm:ss} 分層抓取（{plan.Reason}）：發布前問熱門 {plan.Total} 檔（其中持倉 {plan.HoldingCount}），"
                            + $"耗時 {misWatch.Elapsed.TotalSeconds:0} 秒、每秒 {askedCount / Math.Max(1, misWatch.Elapsed.TotalSeconds):0.0} 檔；"
                            + (hotUnasked.Count > 0 ? $"時間到先發布，{hotUnasked.Count} 檔熱門股留到發布後先補；" : string.Empty)
                            + $"冷門 {plan.Cold.Count} 檔發布後接著問（最舊 {plan.OldestColdAge.TotalMinutes:0.0} 分鐘）。");
                }

                // 興櫃走櫃買中心自己的行情來源（MIS 沒有興櫃）。日期必須跟上市櫃同一天，
                // 否則是開盤前還停在上一個交易日的資料，不能併進今天的快照。
                try
                {
                    var emergingSnapshot = await emergingClient.GetQuotesAsync(cts.Token);

                    if (emergingSnapshot.TradeDate == snapshot.TradeDate)
                    {
                        snapshot = snapshot with
                        {
                            Quotes = [.. snapshot.Quotes, .. emergingSnapshot.Quotes]
                        };
                        lastEmergingQuotes = emergingSnapshot.Quotes;
                        lastEmergingDate = emergingSnapshot.TradeDate;
                        emergingMissedRounds = 0;
                    }
                    else
                    {
                        Console.WriteLine(
                            $"{localTime:HH:mm:ss} 興櫃來源日期 {emergingSnapshot.TradeDate:yyyy-MM-dd} "
                            + $"與個股 {snapshot.TradeDate:yyyy-MM-dd} 不同，本輪不併入興櫃。");
                    }
                }
                catch (Exception exception)
                    when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                {
                    emergingMissedRounds++;

                    if (lastEmergingDate == snapshot.TradeDate
                        && lastEmergingQuotes.Count > 0
                        && emergingMissedRounds <= maxEmergingCarryRounds)
                    {
                        snapshot = snapshot with
                        {
                            Quotes = [.. snapshot.Quotes, .. lastEmergingQuotes]
                        };
                        Console.WriteLine(
                            $"{localTime:HH:mm:ss} 興櫃盤中報價失敗，沿用上一輪（第 {emergingMissedRounds} 輪）：{exception.Message}");
                    }
                    else
                    {
                        Console.WriteLine(
                            $"{localTime:HH:mm:ss} 興櫃盤中報價失敗，本輪只收上市櫃：{exception.Message}");
                    }
                }

                // 休市時 MIS 照樣回應，但給的是上一個交易日的數字。日期對不上就是不寫，
                // 但也不能因此收工——開盤前本來就會對不上，盤中對不上則代表還沒輪到我們。
                if (snapshot.TradeDate != today)
                {
                    staleRounds++;

                    Console.WriteLine(
                        $"{localTime:HH:mm:ss} API 給的是 {snapshot.TradeDate:yyyy-MM-dd} 而不是今天，不寫入"
                        + $"（第 {staleRounds} 次）。");
                }
                else
                {
                    // 成交金額改成逐輪累加，一定要在算市場熱絡程度與寫入之前做：
                    // 熱絡程度的分母就是這裡的成交金額合計。
                    // 尾段不再累加：凍結的上市櫃成交金額已經是最後一輪的結果，興櫃本來就是精確的累計金額。
                    if (!tail)
                    {
                        snapshot = snapshot with
                        {
                            Quotes = turnoverAccumulator.Apply(snapshot.TradeDate, snapshot.Quotes)
                        };
                    }

                    snapshot = snapshot with
                    {
                        MarketIndices = snapshot.MarketIndices
                            .Select(index => index with
                            {
                                YearToDateChangePercent =
                                    MarketIndexPerformanceCalculator.YearToDateChangePercent(
                                        dailyIndexHistory,
                                        snapshot.TradeDate,
                                        index.Market,
                                        index.Value)
                            })
                            .ToArray()
                    };

                    if (adjustment is not null)
                    {
                        // 還原權息是加值資訊：這一段無論哪裡出錯，都只能停用它、退回 MIS 的昨收，
                        // 絕不能變成「這一輪失敗」——連續三輪失敗會讓整棒收集中止，整場盤中就沒有資料。
                        try
                        {
                            // 還沒準備好（第一輪、上市的官方參考價之前沒讀到、興櫃剛出現）才現場準備。
                            // 準備一次要把歷史跑一遍（數秒），所以讀不到上市參考價時每十分鐘才再試一次。
                            var hasEmerging = snapshot.Quotes.Any(quote => quote.Market == Market.Emerging);

                            if (adjustment.NeedsPrepare(snapshot.TradeDate, hasEmerging, capturedAt >= adjustmentRetryAt))
                            {
                                IReadOnlyList<ReferenceRow>? twseReferenceRows = null;

                                try
                                {
                                    var rows = await twseQuoteClient.GetReferenceRowsAsync(
                                        snapshot.TradeDate, _ => true, cts.Token);

                                    // 空清單代表官方還沒公布（或今天其實休市）；當成沒讀到，稍後再試。
                                    twseReferenceRows = rows.Count > 0 ? rows : null;
                                }
                                catch (Exception exception)
                                    when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                                {
                                    Console.WriteLine(
                                        $"{localTime:HH:mm:ss} 上市官方參考價讀取失敗，上市標的先用 MIS 的昨收：{exception.Message}");
                                }

                                adjustment.Prepare(snapshot.TradeDate, twseReferenceRows, snapshot.Quotes);
                                if (tail && frozenSnapshot is not null)
                                {
                                    frozenSnapshot = adjustment.FillFrozenMonthlyPerformance(frozenSnapshot);
                                }

                                adjustmentRetryAt = capturedAt + TimeSpan.FromMinutes(10);

                                var report = adjustment.Report;
                                Console.WriteLine(
                                    $"{localTime:HH:mm:ss} 還原權息已準備：上市參考價{(twseReferenceRows is null ? "缺" : $" {twseReferenceRows.Count} 檔")}，"
                                    + $"事件表 {report.TableEvents} 筆、參考價事件 {report.ReferenceEvents} 筆（含歷史）。");

                                if (!heatHistoryAdjusted)
                                {
                                    // 市場熱絡的歷史點（廣度）也要用同一套基準價，盤中與盤後匯出的歷史才一致。
                                    historicalDataSet = ToMarketHeatHistory(historySnapshots, adjustment.Table);
                                    heatHistoryAdjusted = true;
                                }
                            }

                            snapshot = tail
                                ? snapshot with
                                {
                                    // 興櫃用本輪報價；其餘沿用收盤時的報價與已算好的漲跌。
                                    Suspended = frozenSnapshot!.Suspended,
                                    Quotes =
                                    [
                                        .. frozenSnapshot.Quotes,
                                        .. adjustment.Apply(
                                            snapshot.TradeDate,
                                            [.. snapshot.Quotes.Where(quote => quote.Market == Market.Emerging)])
                                    ]
                                }
                                : snapshot with { Quotes = adjustment.Apply(snapshot.TradeDate, snapshot.Quotes) };
                        }
                        catch (Exception exception)
                            when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                        {
                            Console.WriteLine(
                                $"{localTime:HH:mm:ss} 還原權息計算失敗，這一場停用、只用 MIS 的昨收（沒有週與今年以來漲跌）：{exception}");
                            adjustment = null;
                        }
                    }

                    // 停止交易（停牌）的標的盤中 MIS 只回空殼，畫面因此看不到、搜尋不到。這裡補上它們與停牌前最後收盤，
                    // 隨快照發布（筆記 #84）。尾段沿用凍結的最後一輪，不重算。這是加值資訊：出錯只記錄、不影響這一輪。
                    if (adjustment is not null && !tail)
                    {
                        try
                        {
                            snapshot = snapshot with
                            {
                                Suspended = DescribeSuspendedQuotes(
                                    adjustment,
                                    snapshot,
                                    roundPlan?.Stocks ?? universe,
                                    etfRoundMerged ? roundPlan?.Etfs : null,
                                    tdrRoundMerged ? roundPlan?.Tdrs ?? tdrUniverse : null,
                                    // 冷門股在發布後才問到「沒有報價」的，不在這一輪的清單裡，另外帶進來判斷。
                                    refreshPlanner.AbsentTickers,
                                    // 備援清單的 ETF 不確定還在不在名冊上，沒有報價時不判斷。
                                    roundFailed.Union(etfRoster.BackupTickers).ToHashSet(StringComparer.Ordinal),
                                    universeIsOfficial,
                                    localTime)
                            };

                            // 確認停牌的當天不再查詢；今天就恢復買賣的隨時會有報價，照常問。
                            var confirmed = refreshPlanner.ConfirmSuspended((snapshot.Suspended ?? [])
                                .Where(item => item.ResumeDate is null || item.ResumeDate > snapshot.TradeDate)
                                .Select(item => item.Ticker));
                            if (confirmed.Count > 0)
                            {
                                Console.WriteLine(
                                    $"{localTime:HH:mm:ss} 確認今天停牌 {confirmed.Count} 檔，之後不再查詢：{string.Join("、", confirmed)}。");
                            }
                        }
                        catch (Exception exception)
                            when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                        {
                            Console.WriteLine($"{localTime:HH:mm:ss} 停止交易名單計算失敗，這一輪不含：{exception.Message}");
                        }
                    }

                    snapshot = snapshot with
                    {
                        MarketHeat = CalculateIntradayMarketHeat(
                            historicalDataSet, snapshot, capturedAt, turnoverCalibration)
                    };

                    try
                    {
                        snapshot = snapshot with { Ranking = rankingProjection.Calculate(snapshot, capturedAt) };
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // 排行基準不可用仍發布 raw，下一輪自動再準備；絕不退回前端的 share 版公式。
                        Console.WriteLine($"盤中排行投影暫未完成：{exception.GetType().Name}");
                    }

                    // 尾段不寫全市場成交額曲線：那條曲線是用來校準「某個時刻通常已跑掉幾成」的，
                    // 收盤後的點會把 13:35 之後的比例灌成一堆 1.0。
                    // 冷門股缺一塊的輪次照樣發布，但全市場成交額偏低，不寫進校準用的量能曲線。
                    var result = await store.SaveAsync(
                        snapshot, capturedAt, source,
                        recordCurve: !tail && wholeMarketComplete
                            && TimeOnly.FromDateTime(localTime.DateTime) <= CollectionSchedule.IntradayEnd,
                        cts.Token);

                    if (result.Written)
                    {
                        if (roundPlan is not null)
                        {
                            refreshPlanner.MarkPublished(roundPlan, localTime);
                        }

                        if (result.RunId is { } publishedRunId)
                        {
                            try
                            {
                                // Collector 只負責 raw 報價與 raw CDN；分類、計算與 topic CDN
                                // 由獨立 consumer 追同一個 run，不得阻塞下一個兩分鐘輪次。
                                var rawPublish = await snapshotPublisher.PublishRawAsync(
                                    publishedRunId,
                                    snapshot,
                                    capturedAt,
                                    cts.Token);
                                if (rawPublish.Published)
                                {
                                    if (pendingCdnDiagnostic is not null)
                                    {
                                        var recovered = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);
                                        SaveCdnDiagnostic(pendingCdnDiagnostic
                                            + $"\n資料恢復：{recovered:yyyy-MM-dd HH:mm:ss}（台北），輪次 {publishedRunId} 成功發布。");
                                        pendingCdnDiagnostic = null;
                                    }
                                    if (!tail && !stockCoverageWarning && result.Total > 0)
                                    {
                                        await UpdateCoverageAlertAsync(null);
                                    }

                                    marketStructureWorker.Signal(new PublishedIntradaySnapshot(
                                        publishedRunId,
                                        snapshot.TradeDate,
                                        capturedAt,
                                        snapshot));
                                }
                            }
                            catch (Exception exception)
                                when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
                            {
                                // 原始資料已在前一個 transaction 寫好，CDN 暫時失敗不能讓下一輪報價
                                // 也跟著停掉；但收工時必須讓 workflow 轉紅並留下警報，不能悄悄用舊快照。
                                cdnPublishFailures++;
                                var failedAt = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);
                                var uploadError = exception as IntradaySnapshotUploadException;
                                var stage = uploadError?.Path switch
                                {
                                    "latest.json" => "更新 latest.json",
                                    not null => "上傳盤中原始快照",
                                    _ => "發布盤中快照"
                                };
                                var reason = uploadError?.Reason ?? exception.GetType().Name;
                                pendingCdnDiagnostic = $"異常時間：{failedAt:yyyy-MM-dd HH:mm:ss}（台北）"
                                    + $"\n失敗階段：{stage}\n失敗證據：{reason}"
                                    + $"\n資料影響：輪次 {publishedRunId} 已入庫，CDN 發布未完成。"
                                    + $"\n本次累計 CDN 發布失敗：{cdnPublishFailures} 輪。";
                                if (uploadError?.RayId is { } rayId)
                                    pendingCdnDiagnostic += $"\nCloudflare Ray ID：{rayId}";
                                SaveCdnDiagnostic(pendingCdnDiagnostic);
                                Console.WriteLine(
                                    $"{localTime:HH:mm:ss} CDN 快照發佈失敗（第 {cdnPublishFailures} 次）：{exception.Message}");
                            }
                        }

                        // Channel 只是低成本喚醒；若訊號遺失，worker 仍會從 Supabase
                        // 的「尚未有族群熱度」待辦掃描補回。
                        topicWorker.Signal();

                        writtenRounds++;

                        // 興櫃尾段的 ETF 是凍結的，不能拿來判斷恢復。
                        if (!tail)
                        {
                            var (updateEtfAlert, etfWarning) = etfGaps.Record(etfGap, localTime);

                            if (etfWarning is not null)
                            {
                                Console.WriteLine($"{localTime:HH:mm:ss} {etfWarning}");
                            }

                            if (updateEtfAlert)
                            {
                                await etfAlert.UpdateAsync(etfWarning, cts.Token);
                            }
                        }

                        Console.WriteLine(
                            $"{localTime:HH:mm:ss} 交易日 {snapshot.TradeDate:yyyy-MM-dd}："
                            + $"寫入 {result.QuoteCount} 檔，估算總成交值 {result.Total / 100_000_000m:N0} 億。");
                    }
                    else
                    {
                        // 累計金額倒退代表這一輪的報價本身有問題，寫進去只會讓畫面上的數字亂跳。
                        // 下一輪重抓就好，比較基準留在上一個好的數字上，所以不會被壞資料帶著走。
                        rejectedRounds++;

                        Console.WriteLine(
                            $"{localTime:HH:mm:ss} 估算總成交值 {result.Total / 100_000_000m:N0} 億"
                            + $"比上一輪的 {result.PreviousTotal / 100_000_000m:N0} 億還少，"
                            + $"累計金額不可能倒退，整輪丟掉不寫（第 {rejectedRounds} 次）。");
                    }
                }

                failureCircuitBreaker.RecordSuccess();

                // 熱門股已經發布，剩下的時間才問冷門股；到點就停，沒問完的下一輪接著問。
                if (loop && roundPlan is { Full: false } published && snapshot.TradeDate == today
                    && published.AfterPublish(roundFailed, hotUnasked) is { Count: > 0 } afterPublish)
                {
                    var phaseStart = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);
                    coldPhaseEnd = CollectionSchedule.ColdPhaseEnd(localTime, phaseStart);
                    var left = await CollectColdPhaseAsync(afterPublish, today, phaseStart, coldPhaseEnd.Value);

                    // 收盤價全部問到就立刻發布，不必等到下一個格子。
                    if (left == 0 && refreshPlanner.ClosingHotPublished)
                    {
                        coldPhaseEnd = DateTimeOffset.MinValue;
                    }
                }
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException || !cts.IsCancellationRequested)
            {
                failedRounds++;
                var shouldStop = failureCircuitBreaker.RecordFailure();

                Console.WriteLine(
                    $"{localTime:HH:mm:ss} 這一輪失敗（第 {failedRounds} 次）：{exception.Message}");

                if (shouldStop)
                {
                    throw SessionFailure(
                        $"連續 {failureCircuitBreaker.ConsecutiveFailures} 輪盤中收集失敗，立即結束讓下一個 runner 接手："
                        + exception.Message,
                        $"連續 {failureCircuitBreaker.ConsecutiveFailures} 輪盤中收集失敗（{exception.GetType().Name}），已交給下一棒接手。",
                        exception);
                }
            }
        }
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。已寫入的快照都保留在資料庫。");
        return;
    }
    finally
    {
        await marketStructureWorker.StopAsync();
        await topicWorker.StopAsync();
    }

    Console.WriteLine();
    Console.WriteLine(
        $"收工：寫入 {writtenRounds} 輪、日期對不上 {staleRounds} 輪、"
        + $"失敗 {failedRounds} 輪、金額倒退丟掉 {rejectedRounds} 輪、"
        + $"CDN 發佈失敗 {cdnPublishFailures} 輪、ETF 缺漏 {etfGaps.DegradedRounds} 輪。");
    if (withheldCoverageRounds > 0)
    {
        Console.WriteLine($"盤中報價不足以產生全市場排行 {withheldCoverageRounds} 輪，網站沿用有效排行。");
    }

    if (!loop && cdnPublishFailures > 0)
    {
        throw new InvalidOperationException(
            $"有 {cdnPublishFailures} 輪資料已寫入資料庫但無法發佈到盤中 CDN。"
            + "請檢查 Storage bucket 與上傳權杖。");
    }

    if (!loop)
    {
        return;
    }

    // 有寫進去，但中間一直被擋，代表 MIS 給的東西時好時壞，數字不能全信。
    // 這種半殘狀態最危險，因為畫面照樣顯示得出來，所以要讓這一場紅掉去看日誌。
    if (writtenRounds > 0)
    {
        if (cdnPublishFailures > 0)
        {
            throw new InvalidOperationException(
                $"有 {cdnPublishFailures} 輪資料已寫入資料庫但無法發佈到盤中 CDN。"
                + "網站會停在前一個完整快照，請檢查 Storage bucket 與上傳權杖。");
        }

        if (rejectedRounds > 0)
        {
            throw SessionFailure(
                $"有 {rejectedRounds} 輪的全市場累計成交金額比上一輪還少而被丟掉。"
                + "累計金額不可能倒退，代表這些輪的報價有問題，要去看收集器的日誌。");
        }

        // ETF 缺漏在收集途中就由獨立的黃色警報通知（IntradayEtfGapMonitor），不讓整場紅燈：
        // 個股與收盤價是完整的。

        return;
    }

    // 一輪都沒寫進去。整場都問得到 MIS、只是日期一直停在上一個交易日，那是休市；
    // 只要中間有任何一輪連不上或寫不進去，就不能拿休市當藉口，得讓這一場紅掉。
    if (failedRounds > 0 || rejectedRounds > 0)
    {
        throw SessionFailure(
            $"整場沒有寫進任何一輪，而且有 {failedRounds} 輪失敗、{rejectedRounds} 輪金額倒退"
            + "——這不是休市，是收集失敗。");
    }

    if (withheldCoverageRounds == 0)
    {
        Console.WriteLine("整場 MIS 都正常回應、但日期一直不是今天，判定為休市。");
    }
}

/// <summary>
/// 只補算已寫入資料庫、但尚未有族群熱度的盤中 raw run。
///
/// 這個維運命令不呼叫 MIS、不建立新的 intraday_runs，也不會以新的空快照覆蓋既有
/// topic-latest；它只讓收盤後或 worker 暫停期間留下的 durable backlog 重新進入同一個
/// IntradayTopicHeatWorker。執行前要求 057 migration 已套用，避免 recovery 成功但前端
/// 仍被舊 view 隱藏。
/// </summary>
static async Task RunIntradayTopicBackfillAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var migrations = scope.ServiceProvider.GetRequiredService<SchemaMigrations>();
    var migrationStatus = await migrations.CheckAsync();
    var topicMigrationApplied = migrationStatus.TableExists
        && !migrationStatus.Unapplied.Any(file =>
            string.Equals(file, "057_intraday_topic_async.sql", StringComparison.OrdinalIgnoreCase));

    if (!topicMigrationApplied)
    {
        Console.Error.WriteLine(
            "盤中族群 recovery 尚未執行：正式資料庫缺少 057_intraday_topic_async.sql。"
            + "請先依獨立 migration 流程套用並驗證，再重試。 ");
        Environment.ExitCode = 1;
        return;
    }

    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
    if (!await HasIntradayTopicRunIdColumnAsync(cts.Token))
    {
        Console.Error.WriteLine(
            "盤中族群 recovery 未執行：intraday_topic_heat_latest 尚未提供 run_id。"
            + "請重新套用 057 並等待 PostgREST schema cache 更新。 ");
        Environment.ExitCode = 1;
        return;
    }

    var worker = scope.ServiceProvider.GetRequiredService<IntradayTopicHeatWorker>();

    Console.WriteLine("開始補算盤中族群 backlog（只讀既有 raw，不重抓 MIS）。");
    var complete = await worker.RunOnceAsync(cts.Token);

    if (complete is null)
    {
        // 接力的下一棒已經在收集並處理同一批資料，這不是故障，不必讓整輪變紅。
        Console.WriteLine("盤中收集正在處理族群資料，這次補算略過。");
        if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
        {
            await File.AppendAllTextAsync(output, "skipped=true\n");
        }

        return;
    }

    if (complete is false)
    {
        Console.Error.WriteLine(
            "盤中族群 recovery 未完成：仍有 pending run。"
            + "保留待辦，下一次 recovery 會重試。 ");
        Environment.ExitCode = 1;
        return;
    }

    Console.WriteLine("盤中族群 backlog 已全部完成，topic-latest 只會指向最新成功 run。 ");
}

static async Task<bool> HasIntradayTopicRunIdColumnAsync(CancellationToken cancellationToken)
{
    await using var connection = await SupabaseConnection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand(
        """
        select exists (
            select 1
            from information_schema.columns
            where table_schema = 'public'
              and table_name = 'intraday_topic_heat_latest'
              and column_name = 'run_id')
        """,
        connection);

    return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
}

/// <summary>
/// 以已保存的最新盤中快照補回市場熱絡欄位。
///
/// migration 晚於快照套用時，不能等下個交易日才讓畫面恢復；此命令只更新分數欄位，
/// 不會重抓行情或重寫任何盤中明細。計算仍完全走 <see cref="MarketHeatCalculator"/>。
/// </summary>
static async Task RunIntradayHeatBackfillAsync(IServiceProvider services, string[] args)
{
    var dailyQuoteStore = services.GetRequiredService<DailyQuoteStore>();
    var viaManagementApi = args.Any(argument =>
        string.Equals(argument, "--via-management-api", StringComparison.OrdinalIgnoreCase));
    var store = viaManagementApi
        ? null
        : services.GetRequiredService<IntradayQuoteStore>();
    var stored = store is null
        ? null
        : await store.LoadLatestSnapshotAsync();
    var publicSnapshot = viaManagementApi
        ? await LoadLatestIntradaySnapshotFromPublicApiAsync()
        : null;
    var snapshot = stored?.Snapshot ?? publicSnapshot?.Snapshot;

    if (snapshot is null)
    {
        Console.WriteLine("沒有可回填的盤中快照。");
        return;
    }

    var historicalDataSet = await LoadMarketHeatHistoryAsync(dailyQuoteStore);
    var capturedAt = stored?.CapturedAt ?? publicSnapshot?.CapturedAt
        ?? throw new InvalidOperationException("盤中快照缺少收集時間，無法回填預估成交額。");
    var curveStore = services.GetRequiredService<IntradayCurveStore>();
    var turnoverCalibration = await LoadTurnoverCalibrationAsync(
        curveStore, OfficialTurnover.ByDate(historicalDataSet.DailyTrading));
    var heat = CalculateIntradayMarketHeat(historicalDataSet, snapshot, capturedAt, turnoverCalibration);

    if (heat?.Score is null)
    {
        throw new InvalidOperationException(
            $"盤中快照 {snapshot.TradeDate:yyyy-MM-dd} 沒有足夠資料計算市場熱絡程度。");
    }

    if (publicSnapshot is { } remote)
    {
        await UpdateMarketHeatViaManagementApiAsync(remote, heat);
    }
    else
    {
        await store!.UpdateMarketHeatAsync(stored!.RunId, heat);
    }

    Console.WriteLine(
        $"已回填 {snapshot.TradeDate:yyyy-MM-dd} 盤中熱絡：{heat.Score:0.##}/10，"
        + $"上漲 {heat.UpCount} 檔、下跌 {heat.DownCount} 檔。");
}

/// <summary>
/// 盤中市場熱絡的歷史只需要盤後快取的原始前收、成交值與指數。
/// 除權息還原只影響排行／日 K 的價格基準，不能讓其外部來源失敗時阻斷即時快照。
/// </summary>
static async Task<MarketDataSet> LoadMarketHeatHistoryAsync(
    DailyQuoteStore store,
    CancellationToken cancellationToken = default)
    => ToMarketHeatHistory(await store.LoadAllAsync(cancellationToken), null);

/// <summary>
/// 市場熱絡用的歷史：普通股的逐日行情與指數。給了還原權息表就把每天的基準價一併帶上，
/// 歷史各天的漲跌家數才和盤後匯出算出來的一樣。
/// </summary>
static MarketDataSet ToMarketHeatHistory(
    IReadOnlyList<DailyQuoteSnapshot> snapshots,
    PriceAdjustmentTable? adjustmentTable)
    => new()
    {
        Stocks = [],
        DailyTrading = snapshots
            .SelectMany(snapshot => snapshot.Quotes
                .Where(quote => quote.Kind == StockKind.CommonStock)
                .Select(quote => new DailyStockTrading
                {
                    TradingDate = snapshot.TradingDate,
                    Ticker = quote.Ticker,
                    OpenPrice = quote.OpenPrice,
                    HighPrice = quote.HighPrice,
                    LowPrice = quote.LowPrice,
                    ClosePrice = quote.ClosePrice,
                    ReferencePrice = adjustmentTable?.BaseFor(quote.Ticker, snapshot.TradingDate),
                    TradingValue = quote.TradingValue,
                    TradingVolume = quote.TradingVolume
                }))
            .ToArray(),
        MarketIndices = snapshots
            .Select(snapshot => new DailyMarketIndex
            {
                TradingDate = snapshot.TradingDate,
                Quotes = snapshot.MarketIndices
            })
            .ToArray()
    };

/// <summary>
/// 載入成交額預估用的校準曲線。Supabase 連不上或樣本天數不足時退回寫死的
/// <see cref="IntradayTurnoverCalibration.Fallback"/>，不能讓收集器因此整場中止。
/// </summary>
static async Task<IntradayTurnoverCalibration> LoadTurnoverCalibrationAsync(
    IntradayCurveStore curveStore,
    IReadOnlyDictionary<DateOnly, decimal> officialTotals,
    CancellationToken cancellationToken = default)
{
    try
    {
        var samples = await curveStore.LoadCalibrationSamplesAsync(
            officialTotals, cancellationToken: cancellationToken);
        return IntradayTurnoverCalibration.Build(samples);
    }
    catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
        Console.WriteLine($"讀取成交額校準曲線失敗，改用退回表：{exception.Message}");
        return IntradayTurnoverCalibration.Fallback;
    }
}

/// <summary>
/// 將盤中最新值接到「交易日前」的盤後歷史後再算分數。
/// 同一天的盤後收盤資料即使已經存在，也不能混入，否則回填結果會與當時的盤中快照不同。
/// </summary>
static MarketHeatMetrics? CalculateIntradayMarketHeat(
    MarketDataSet historicalDataSet,
    IntradaySnapshot snapshot,
    DateTimeOffset capturedAt,
    IntradayTurnoverCalibration turnoverCalibration)
{
    var history = historicalDataSet.DailyTrading
        .Where(row => row.TradingDate < snapshot.TradeDate);
    var commonQuotes = snapshot.Quotes
        .Where(quote => quote.Kind == StockKind.CommonStock)
        .ToArray();
    var currentTrading = commonQuotes
        .Select(quote => new DailyStockTrading
        {
            TradingDate = snapshot.TradeDate,
            Ticker = quote.Ticker,
            OpenPrice = quote.OpenPrice,
            HighPrice = quote.HighPrice,
            LowPrice = quote.LowPrice,
            ClosePrice = quote.Price,
            ReferencePrice = quote.ReferencePrice,
            TradingValue = quote.EstimatedTradingValue,
            TradingVolume = quote.TradingVolume
        });
    var heatIndices = historicalDataSet.MarketIndices
        .Where(day => day.TradingDate < snapshot.TradeDate)
        .Append(new DailyMarketIndex
        {
            TradingDate = snapshot.TradeDate,
            Quotes = snapshot.MarketIndices
        });

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var capturedAtTaipei = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(capturedAt, taipei).DateTime);
    var projectedTurnover = IntradayTurnoverProjection.Estimate(
        commonQuotes.Sum(quote => quote.EstimatedTradingValue),
        capturedAtTaipei,
        turnoverCalibration);

    return MarketHeatCalculator.Calculate(
        [.. history, .. currentTrading],
        [.. heatIndices],
        snapshot.TradeDate,
        projectedTurnover);
}

/// <summary>
/// 公司網路無法直連 PostgreSQL 時，從正式靜態站已公開的唯讀 API 取回同一輪快照。
/// 寫入仍只走 Management API，且命令列必須明確帶 <c>--via-management-api</c>。
/// </summary>
static async Task<PublicIntradaySnapshot?> LoadLatestIntradaySnapshotFromPublicApiAsync(
    CancellationToken cancellationToken = default)
{
    using var client = new HttpClient();
    var manifest = await LoadPublishedManifestAsync(client, cancellationToken);
    var rows = new List<PublicIntradayRow>();
    const int PageSize = 1_000;
    const string Select =
        "symbol,name,market,price,turnover,change_percent,trade_date,captured_at,"
        + "twse_index,twse_change_percent,tpex_index,tpex_change_percent,open_price,high_price,low_price";

    for (var offset = 0; ; offset += PageSize)
    {
        var endpoint = $"{manifest.Supabase.Url.TrimEnd('/')}/rest/v1/intraday_latest?select={Select}&order=symbol.asc";
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.TryAddWithoutValidation("apikey", manifest.Supabase.AnonKey);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", manifest.Supabase.AnonKey);
        request.Headers.TryAddWithoutValidation("Range", $"{offset}-{offset + PageSize - 1}");

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        var page = JsonSerializer.Deserialize<List<PublicIntradayRow>>(json, CreatePublicJsonOptions()) ?? [];

        rows.AddRange(page);

        if (page.Count < PageSize)
        {
            break;
        }
    }

    if (rows.Count == 0)
    {
        return null;
    }

    var first = rows[0];

    if (rows.Any(row => row.TradeDate != first.TradeDate || row.CapturedAt != first.CapturedAt))
    {
        throw new InvalidOperationException("公開盤中 API 回傳了不同輪次的資料，拒絕回填。");
    }

    var indices = new List<MarketIndexQuote>(2);
    AddMarketIndex(indices, Market.Twse, first.TwseIndex, first.TwseChangePercent);
    AddMarketIndex(indices, Market.Tpex, first.TpexIndex, first.TpexChangePercent);

    return new PublicIntradaySnapshot(
        first.TradeDate,
        first.CapturedAt,
        new IntradaySnapshot
        {
            TradeDate = first.TradeDate,
            MarketIndices = indices,
            Quotes = rows.Select(row => new IntradayQuote
            {
                Ticker = row.Symbol,
                Name = row.Name,
                Market = ParseMarket(row.Market),
                Kind = QuoteFieldParser.IsTaiwanEtfTicker(row.Symbol)
                    ? StockKind.Etf
                    : StockKind.CommonStock,
                Price = row.Price,
                OpenPrice = row.OpenPrice,
                HighPrice = row.HighPrice,
                LowPrice = row.LowPrice,
                ChangePercent = row.ChangePercent,
                EstimatedTradingValue = row.Turnover,
                PriceSource = IntradayPriceSource.None,
                TradingVolume = 0m
            }).ToArray()
        });
}

/// <summary>
/// 只更新從公開快照讀到的同一個時間戳，避免回填流程在新一輪寫入時誤覆蓋新資料。
/// </summary>
static async Task UpdateMarketHeatViaManagementApiAsync(
    PublicIntradaySnapshot snapshot,
    MarketHeatMetrics heat,
    CancellationToken cancellationToken = default)
{
    var token = Environment.GetEnvironmentVariable("SUPABASE_ACCESS_TOKEN");

    if (string.IsNullOrWhiteSpace(token))
    {
        throw new InvalidOperationException("找不到 SUPABASE_ACCESS_TOKEN，無法使用 Management API 回填。");
    }

    using var client = new HttpClient();
    var manifest = await LoadPublishedManifestAsync(client, cancellationToken);
    var projectRef = new Uri(manifest.Supabase.Url).Host.Split('.')[0];
    var timestamp = snapshot.CapturedAt.ToString("O", CultureInfo.InvariantCulture);
    var date = snapshot.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    var query = $"""
        with updated as (
            update intraday_runs
            set market_heat_score = {SqlDecimal(heat.Score)},
                market_heat_short_trend_score = {SqlDecimal(heat.ShortTrendScore)},
                market_heat_breadth_score = {SqlDecimal(heat.BreadthScore)},
                market_heat_volume_score = {SqlDecimal(heat.VolumeScore)},
                market_heat_index_daily_change_percent = {SqlDecimal(heat.IndexDailyChangePercent)},
                market_heat_index_weekly_change_percent = {SqlDecimal(heat.IndexWeeklyChangePercent)},
                market_heat_up_count = {heat.UpCount},
                market_heat_down_count = {heat.DownCount},
                market_heat_flat_count = {heat.FlatCount},
                market_heat_compared_stock_count = {heat.ComparedStockCount},
                market_heat_turnover = {SqlDecimal(heat.MarketTurnover)},
                market_heat_previous_turnover = {SqlDecimal(heat.PreviousMarketTurnover)},
                market_heat_turnover_change = {SqlDecimal(heat.MarketTurnoverChange)},
                market_heat_turnover_change_rate = {SqlDecimal(heat.MarketTurnoverChangeRate)},
                market_heat_average_turnover = {SqlDecimal(heat.AverageMarketTurnover)},
                market_heat_volume_ratio = {SqlDecimal(heat.VolumeRatio)}
            where trade_date = date '{date}'
              and captured_at = timestamptz '{timestamp}'
            returning id
        )
        select count(*)::int as updated_count from updated;
        """;

    using var request = new HttpRequestMessage(
        HttpMethod.Post,
        $"https://api.supabase.com/v1/projects/{projectRef}/database/query");
    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
    request.Content = new StringContent(
        JsonSerializer.Serialize(new { query }),
        Encoding.UTF8,
        "application/json");

    using var response = await client.SendAsync(request, cancellationToken);
    response.EnsureSuccessStatusCode();
    using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    var updatedCount = result.RootElement[0].GetProperty("updated_count").GetInt32();

    if (updatedCount != 1)
    {
        throw new InvalidOperationException($"市場熱絡回填更新了 {updatedCount} 筆，預期應為 1 筆。");
    }
}

static async Task<PublishedManifest> LoadPublishedManifestAsync(
    HttpClient client,
    CancellationToken cancellationToken)
{
    // 舊網址（qwe953751.github.io/Investment/）根目錄已刻意收掉內容；回填必須讀
    // frank-invest.github.io 這個正式網址。這裡只拿公開 anon key 與 schema，
    // 寫入仍強制走明確帶 --via-management-api 的受控路徑。
    const string ManifestUrl = "https://frank-invest.github.io/manifest.json";
    var json = await client.GetStringAsync(ManifestUrl, cancellationToken);
    return JsonSerializer.Deserialize<PublishedManifest>(json, CreatePublicJsonOptions())
        ?? throw new InvalidOperationException("讀不到正式網站的 manifest.json。");
}

static void AddMarketIndex(
    ICollection<MarketIndexQuote> indices,
    Market market,
    decimal? value,
    decimal? changePercent)
{
    if (value is { } indexValue)
    {
        indices.Add(new MarketIndexQuote
        {
            Market = market,
            Value = indexValue,
            ChangePercent = changePercent
        });
    }
}

static Market ParseMarket(string raw)
    => raw switch
    {
        "TWSE" => Market.Twse,
        "TPEX" => Market.Tpex,
        _ => throw new InvalidOperationException($"未知市場：{raw}。")
    };

static string SqlDecimal(decimal? value)
    => value is { } number
        ? number.ToString(CultureInfo.InvariantCulture)
        : "null";

static JsonSerializerOptions CreatePublicJsonOptions() => new(JsonSerializerDefaults.Web);

/// <summary>
/// 記一則異常給網站上的鈴鐺，或在流程跑成功時把它收掉。
///
/// 這支指令由 workflow 呼叫：失敗的步驟用 <c>alert</c>、整段跑完用 <c>alert-clear</c>。
/// **它自己絕對不能讓 workflow 紅掉**——通知寫不進去是小事，
/// 因為這一步失敗而蓋掉前面真正的錯誤才是大事，所以連不上資料庫只印訊息不丟例外。
/// </summary>
static async Task RunAlertAsync(IServiceProvider services, string command, string[] args)
{
    using var scope = services.CreateScope();
    var store = scope.ServiceProvider.GetRequiredService<SiteAlertStore>();

    try
    {
        if (command is "alert-clear")
        {
            if (args.Length < 2)
            {
                Console.WriteLine("用法：alert-clear <來源>");
                return;
            }

            var resolved = await store.ResolveAsync(args[1]);

            Console.WriteLine(resolved > 0
                ? $"{args[1]}：解除 {resolved} 則警報。"
                : $"{args[1]}：目前沒有未解除的警報。");

            return;
        }

        if (args.Length < 4)
        {
            Console.WriteLine("用法：alert <來源> <error|warning> <訊息> [連結]");
            return;
        }

        var severity = args[2].ToLowerInvariant();

        if (severity is not ("error" or "warning"))
        {
            Console.WriteLine($"嚴重程度只能是 error 或 warning，收到「{args[2]}」。");
            return;
        }

        await store.RaiseAsync(args[1], severity, args[3], args.Length > 4 ? args[4] : null);

        Console.WriteLine($"{args[1]}：已記錄 {severity}——{args[3]}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"警報寫不進資料庫，略過：{exception.Message}");
    }
}

/// <summary>
/// 把本機的盤後行情同步到 Supabase，維持最近 300 個交易日的滾動視窗。
/// 盤中快照由下一個有效交易日的收集輪次接手，sync 不先清空。
/// </summary>
static async Task RunSyncAsync(IServiceProvider services, string[] args)
{
    // 跟本機快取同一個數字。Supabase 只是盤後行情的查詢副本，
    // 權威在 data/imports；滾動刪掉最舊的那幾天不會掉資料。
    const int DefaultRetentionTradingDays = 300;

    var retention = args.Length > 1 && int.TryParse(args[1], out var parsed)
        ? parsed
        : DefaultRetentionTradingDays;

    using var scope = services.CreateScope();
    var localStore = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();
    var usStore = scope.ServiceProvider.GetRequiredService<UsDailyQuoteStore>();
    var syncStore = scope.ServiceProvider.GetRequiredService<DailyQuoteSyncStore>();

    Console.WriteLine($"讀取本機快取：{localStore.Directory}");

    var snapshots = await localStore.LoadAllAsync();
    var usSnapshots = await usStore.LoadAllAsync();
    snapshots = UsMarketSnapshotMerger.Combine(snapshots, usSnapshots);

    Console.WriteLine($"本機共 {snapshots.Count} 個交易日，資料庫保留最近 {retention} 個。");
    Console.WriteLine();

    var report = await syncStore.SyncAsync(snapshots, retention);

    Console.WriteLine();
    Console.WriteLine(
        $"完成。新增 {report.InsertedDates} 個交易日（{report.InsertedRows:N0} 列）、"
        + $"清除逾期 {report.PrunedRows:N0} 列。");
}

static async Task RunExchangeRateSyncAsync(IServiceProvider services, string[] args)
{
    using var scope = services.CreateScope();
    var migrations = scope.ServiceProvider.GetRequiredService<SchemaMigrations>();

    if (!SchemaMigrations.Report(await migrations.CheckAsync(), migrations.Directory))
    {
        Environment.ExitCode = 1;
        return;
    }

    var client = scope.ServiceProvider.GetRequiredService<TaifexExchangeRateClient>();
    var store = scope.ServiceProvider.GetRequiredService<ExchangeRateStore>();
    if (args.Length > 1)
    {
        if (args.Length != 3 || args[1] != "--date" || !DateOnly.TryParseExact(args[2], "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
            throw new ArgumentException("歷史匯率用法：sync-fx --date yyyy-MM-dd");
        var historical = await client.GetHistoricalUsdTwdAsync(date);
        await store.SaveMissingAsync(historical);
        Console.WriteLine($"已補齊期交所歷史 USD/TWD：{historical.RateDate:yyyy-MM-dd}，{historical.Rate}（既有日期不覆寫）。");
        return;
    }
    Environment.ExitCode = await UsdTwdExchangeRateSync.RunAsync(
        client, store.SaveAsync, store.LoadLastSavedAtAsync, DateTimeOffset.UtcNow, Console.Out, Console.Error);
}

/// <summary>
/// 寫一列心跳，然後把目前的狀態輸出成 STATUS.md。
///
/// 這份報告是拿來回答「昨天到底有沒有跑」的。流程整個沒被觸發時不會有錯誤訊息，
/// 只有這裡的「最後更新」會停住，所以它的日期比內容重要。
/// </summary>
static async Task RunStatusAsync(IServiceProvider services, string[] args)
{
    var source = args.Length > 1 ? args[1] : Environment.MachineName;
    var outputPath = Path.GetFullPath(args.Length > 2 ? args[2] : "data/STATUS.md");

    using var scope = services.CreateScope();
    var localStore = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();
    var heartbeatStore = scope.ServiceProvider.GetRequiredService<HeartbeatStore>();
    var migrations = scope.ServiceProvider.GetRequiredService<SchemaMigrations>();

    if (!SchemaMigrations.Report(await migrations.CheckAsync(), migrations.Directory))
    {
        Environment.ExitCode = 1;
        return;
    }

    var snapshots = await localStore.LoadAllAsync();
    var report = await heartbeatStore.RecordAsync(source, $"快取 {snapshots.Count} 個交易日");

    var curveStore = scope.ServiceProvider.GetRequiredService<IntradayCurveStore>();
    var curveDays = (await curveStore.LoadAsync()).Select(point => point.TradeDate).Distinct().Count();

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);

    var lines = new List<string>
    {
        "# 狀態",
        "",
        $"**最後更新：{now:yyyy-MM-dd HH:mm} （台北）　來源：{source}**",
        "",
        "這份檔案由每日流程自動覆寫。上面的日期停在幾天前，就代表流程沒跑起來——",
        $"排程被 GitHub 停用不會有任何錯誤訊息，只能從這裡看出來。心跳保留 {HeartbeatStore.RetentionDays} 天。",
        "",
        "| 項目 | 數字 |",
        "|---|---|",
        $"| 行情快取（`imports/`） | {snapshots.Count} 個交易日 |",
        $"| 資料庫交易日 | {report.TradingDays} 個 |",
        $"| 資料庫列數 | {report.QuoteRows:N0} |",
        $"| 資料庫涵蓋期間 | {Format(report.OldestTradingDate)} ~ {Format(report.LatestTradingDate)} |",
        $"| 股票檔數 | {report.Securities:N0} |",
        $"| 心跳筆數 | {report.Heartbeats:N0} |",
        $"| 盤中量能曲線 | {curveDays} 個交易日 |",
    };

    // 成交額預估已改用 IntradayTurnoverCalibration 的官方口徑校準（筆記 #42）。
    // 天數不夠門檻時該類別會自動退回寫死的 Fallback 表，這裡提醒一次避免忘記。
    if (curveDays < IntradayCurveStore.DaysForCalibration)
    {
        lines.Add("");
        lines.Add($"> 盤中量能曲線只有 {curveDays} 個交易日，還沒到校準門檻 {IntradayCurveStore.DaysForCalibration} 天，"
            + "成交額預估目前用寫死的退回表（IntradayTurnoverCalibration.Fallback），不是即時校準值。");
    }

    // 快取比資料庫多是正常的（資料庫只留最近 N 天），少了才是出事。
    if (snapshots.Count > 0 && report.LatestTradingDate is { } latest)
    {
        var latestLocal = snapshots.Max(snapshot => snapshot.TradingDate);
        if (latestLocal > latest)
        {
            lines.Add("");
            lines.Add($"> 資料庫的最新交易日（{latest:yyyy-MM-dd}）落後本機快取（{latestLocal:yyyy-MM-dd}），同步可能失敗了。");
        }
    }

    lines.Add("");

    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
    await File.WriteAllLinesAsync(outputPath, lines);

    Console.WriteLine($"已寫出 {outputPath}");
    Console.WriteLine($"心跳來源 {source}，資料庫 {report.TradingDays} 個交易日、{report.QuoteRows:N0} 列。");

    static string Format(DateOnly? date) => date?.ToString("yyyy-MM-dd") ?? "—";
}

/// <summary>
/// 對帳：資料庫裡的每個交易日，跟本機 data/imports 的同一天比檔數與成交值總和。
///
/// 正確性的順序是交易所 → imports → Supabase，所以對不起來時一律以 imports 為準，
/// 這個指令只負責找出來，不會自己去改資料庫。回傳非 0 表示有對不上的地方。
/// </summary>
static async Task<int> RunVerifyAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var localStore = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();
    var usStore = scope.ServiceProvider.GetRequiredService<UsDailyQuoteStore>();
    var syncStore = scope.ServiceProvider.GetRequiredService<DailyQuoteSyncStore>();
    var migrations = scope.ServiceProvider.GetRequiredService<SchemaMigrations>();

    // 少貼一份 SQL 的話，後面每一句查詢都會變成看不出原因的 42P01。
    if (!SchemaMigrations.Report(await migrations.CheckAsync(), migrations.Directory))
    {
        return 1;
    }

    Console.WriteLine($"本機快取：{localStore.Directory}");

    var snapshots = await localStore.LoadAllAsync();
    var usSnapshots = await usStore.LoadAllAsync();
    snapshots = UsMarketSnapshotMerger.Combine(snapshots, usSnapshots);
    var local = snapshots.ToDictionary(snapshot => snapshot.TradingDate);
    var remote = await syncStore.ReadDailyTotalsAsync();

    Console.WriteLine($"本機 {local.Count} 個交易日，資料庫 {remote.Count} 個交易日。");
    Console.WriteLine();

    var problems = new List<string>();

    foreach (var day in remote)
    {
        if (!local.TryGetValue(day.TradingDate, out var snapshot))
        {
            problems.Add($"{day.TradingDate:yyyy-MM-dd} 資料庫有、本機快取沒有（{day.Count} 檔）");
            continue;
        }

        // sync 只送得出 securities 對得上的檔，所以檔數不合通常代表有股票沒建進去。
        if (day.Count != snapshot.Quotes.Count)
        {
            problems.Add(
                $"{day.TradingDate:yyyy-MM-dd} 檔數不符：本機 {snapshot.Quotes.Count}、資料庫 {day.Count}");
        }

        var localValue = snapshot.Quotes.Sum(quote => quote.TradingValue);
        if (localValue != day.TradingValue)
        {
            problems.Add(
                $"{day.TradingDate:yyyy-MM-dd} 成交值不符：本機 {localValue:N0}、資料庫 {day.TradingValue:N0}");
        }

        var localVolume = snapshot.Quotes.Sum(quote => quote.TradingVolume);
        if (localVolume != day.TradingVolume)
        {
            problems.Add(
                $"{day.TradingDate:yyyy-MM-dd} 成交股數不符：本機 {localVolume:N0}、資料庫 {day.TradingVolume:N0}");
        }
    }

    // 本機比資料庫多是正常的：資料庫只留最近 N 個交易日。
    // 但如果落在資料庫最舊那天之後還缺，就是同步漏掉了。
    if (remote.Count > 0)
    {
        var oldestInDatabase = remote[0].TradingDate;
        var remoteDates = remote.Select(day => day.TradingDate).ToHashSet();

        foreach (var date in local.Keys.Where(date => date >= oldestInDatabase).Order())
        {
            if (!remoteDates.Contains(date))
            {
                problems.Add($"{date:yyyy-MM-dd} 本機有、資料庫沒有（保留範圍內漏同步）");
            }
        }
    }

    if (problems.Count == 0)
    {
        Console.WriteLine($"對帳完成，{remote.Count} 個交易日全部相符。");
        return 0;
    }

    Console.WriteLine($"發現 {problems.Count} 處不符：");
    foreach (var problem in problems)
    {
        Console.WriteLine($"  {problem}");
    }

    Console.WriteLine();
    Console.WriteLine("以 data/imports 為準。sync 會重送這裡列出的日期（判斷條件跟這份對帳一樣），");
    Console.WriteLine("所以先跑一次 sync 再跑 verify；若跑完還是同一批日期，才是本機快取本身有問題。");

    return 1;
}

static async Task RunBackfillAsync(IServiceProvider services, string[] args)
{
    var targetTradingDays = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 70;
    var startFrom = args.Length > 2 && DateOnly.TryParse(args[2], out var parsedDate)
        ? parsedDate
        : DateOnly.FromDateTime(DateTime.Today);

    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<MarketDataDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();

    Console.WriteLine($"開始回補 {targetTradingDays} 個交易日，從 {startFrom:yyyy-MM-dd} 往回。");
    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine("每個日期要抓上市／上櫃收盤行情、兩個市場指數，以及各自的零股與鉅額交易報表，");
    Console.WriteLine("中間有延遲避免被擋，請耐心等候。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    // Ctrl+C 時讓下載器收到取消訊號。已下載的日期都已經落地，之後重跑會從斷點繼續。
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillAsync(targetTradingDays, startFrom, progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine($"完成。交易日 {report.TradingDayCount} 天"
            + $"（新下載 {report.DownloadedCount}、補上指數 {report.IndexUpdatedCount}、略過已存在 {report.SkippedCount}）");
        Console.WriteLine($"最早日期：{report.EarliestDate:yyyy-MM-dd}");

        if (report.FailedDates.Count > 0)
        {
            Console.WriteLine($"失敗 {report.FailedDates.Count} 天："
                + string.Join(", ", report.FailedDates.Select(date => date.ToString("yyyy-MM-dd"))));
            Console.WriteLine("重跑同一個指令即可補上失敗的日期。");
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。已下載的日期都保留在快取，重跑會從斷點繼續。");
    }
}

static async Task<int> RunCloseCoverageAsync(IServiceProvider services, string[] args)
{
    var mode = args.Length > 1 ? args[1] : "check";
    using var scope = services.CreateScope();
    var store = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();

    if (mode == "date")
    {
        if (args.Length != 3 || !DateOnly.TryParse(args[2], out var date))
        {
            Console.Error.WriteLine("用法：close-coverage date yyyy-MM-dd");
            return 1;
        }

        var valid = DailyCloseCoverage.IsValid(date, await store.LoadAsync(date));
        Console.WriteLine($"{date:yyyy-MM-dd} 盤後快取：{(valid ? "完整" : "缺失或不完整")}");
        return valid ? 0 : 2;
    }

    if (mode is not ("check" or "check-before-today" or "repair" or "manifest") || (mode == "manifest" && args.Length != 3))
    {
        Console.Error.WriteLine("用法：close-coverage check|check-before-today|repair|date yyyy-MM-dd|manifest <manifest.json>");
        return 1;
    }

    try
    {
        var dueThrough = DailyCloseCoverage.DueThrough(DateTimeOffset.UtcNow);
        if (mode == "check-before-today")
        {
            dueThrough = DailyCloseCoverage.DueBeforeToday(DateTimeOffset.UtcNow);
        }

        var dates = await scope.ServiceProvider.GetRequiredService<IntradayCurveStore>()
            .LoadTradingDatesAsync(dueThrough);
        var gaps = await DailyCloseCoverage.FindGapsAsync(dates, store);

        if (mode == "repair" && gaps.Count > 0)
        {
            var progress = new Progress<string>(Console.WriteLine);
            await scope.ServiceProvider.GetRequiredService<MarketDataDownloader>()
                .BackfillKnownTradingDatesAsync(gaps, progress);
            gaps = await DailyCloseCoverage.FindGapsAsync(dates, store);
        }

        if (mode == "manifest")
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(args[2]));
            var publishedDates = document.RootElement.GetProperty("dates").EnumerateArray()
                .Select(item => item.GetString()?.Replace('/', '-'))
                .Where(value => DateOnly.TryParse(value, out _))
                .Select(value => DateOnly.Parse(value!))
                .ToHashSet();
            if (publishedDates.Count == 0)
            {
                Console.Error.WriteLine("manifest 沒有有效交易日期。");
                return 2;
            }

            var firstPublished = publishedDates.Min();
            gaps = [.. gaps.Concat(dates.Where(date => date >= firstPublished && !publishedDates.Contains(date)))
                .Distinct().Order()];
        }

        if (gaps.Count == 0)
        {
            Console.WriteLine($"盤後對帳完成：{dates.Count} 個已到期盤中交易日皆有正式資料。");
            return 0;
        }

        Console.Error.WriteLine("盤中已開盤、盤後仍缺失或不完整："
            + string.Join(", ", gaps.Select(date => date.ToString("yyyy-MM-dd"))));
        return 2;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"盤後對帳無法完成（{exception.GetType().Name}）；檢查資料庫連線與快取來源。");
        return 1;
    }
}

/// <summary>
/// 回補美股觀察清單（data/imports-us）。跟台股 backfill 不同的是這裡從第一步就要連
/// Supabase，因為觀察清單本身存在 us_watchlist 表，不是寫死在程式或參數裡。
/// </summary>
static async Task RunUsBackfillAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<UsMarketDataDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<UsDailyQuoteStore>();

    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine("讀取 Supabase 的 us_watchlist，逐檔呼叫 Yahoo Finance（禮貌性節流，無已知配額）。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillAsync(progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine(
            $"完成。處理 {report.ProcessedTickers} 檔（成功 {report.SuccessCount}）、"
            + $"寫入 {report.DatesWritten.Count} 個交易日。");

        if (report.SkippedDueToQuota > 0)
        {
            Console.WriteLine($"因額度限制略過 {report.SkippedDueToQuota} 檔，會留到下次排程繼續。");
        }

        if (report.FailedTickers.Count > 0)
        {
            Console.WriteLine($"失敗 {report.FailedTickers.Count} 檔：{string.Join(", ", report.FailedTickers)}");
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。已處理的股票資料都保留在快取。");
    }
}

/// <summary>
/// 回補市場切換總覽（data/imports-overview）。可用 <c>--markets jp,kr</c> 限縮市場，
/// 防止日韓盤後流程重抓美股／加密貨幣的兩年資料。
/// </summary>
static async Task RunMarketOverviewBackfillAsync(IServiceProvider services, string[] args)
{
    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<MarketOverviewDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<MarketOverviewStore>();

    var markets = ParseMarketOverviewMarkets(args);
    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine($"市場：{string.Join(", ", MarketOverviewCatalog.DefinitionsFor(markets).Select(definition => definition.Key))}");
    Console.WriteLine("日韓指數依來源分流：Yahoo 產業／指數、Nikkei 官方 CSV、KOSPI 20 日實現波動率代理。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillAsync(markets, progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine(
            $"完成。處理 {report.ProcessedSymbols} 檔（成功 {report.SuccessCount}）、"
            + $"寫入 {report.DatesWritten.Count} 個交易日。");

        if (report.SkippedDueToQuota > 0)
        {
            Console.WriteLine($"因額度限制略過 {report.SkippedDueToQuota} 檔，會留到下次排程繼續。");
        }

        if (report.FailedSymbols.Count > 0)
        {
            Console.WriteLine($"失敗 {report.FailedSymbols.Count} 檔：{string.Join(", ", report.FailedSymbols)}");
        }
    }
    catch (MarketOverviewDataIncompleteException exception)
    {
        Console.Error.WriteLine($"資料品質門檻未通過：{exception.Message}");
        Environment.ExitCode = 1;
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。已處理的資料都保留在快取。");
    }
}

/// <summary>
/// 抓取美／日／韓全市場成交金額前 20。來源密鑰未設定、來源回傳不足 20 列、
/// 429／404 或任何欄位不完整都以非零結束，且不保存該市場的部分快取。
/// </summary>
static async Task RunMarketTurnoverAsync(IServiceProvider services, string[] args)
{
    var markets = ParseMarketOverviewMarkets(args) ?? ["us", "jp", "kr"];
    var isIntraday = args.Contains("--intraday", StringComparer.OrdinalIgnoreCase);
    using var scope = services.CreateScope();
    var collector = scope.ServiceProvider.GetRequiredService<MarketTurnoverCollector>();

    Console.WriteLine(
        $"成交金額前 20：{string.Join(", ", markets)}；"
        + (isIntraday ? "盤中快照，不視為收盤。" : "盤後快照，視為當日最終排行。"));

    var report = await collector.CollectAsync(markets, !isIntraday);
    foreach (var warning in report.Warnings)
    {
        Console.Error.WriteLine($"成交排行警告：{warning}");
    }

    Console.WriteLine($"成功 {report.Snapshots.Count} 市場，失敗 {report.SkippedMarkets.Count} 市場。");

    // 排行來源尚未接線是目前的預期狀態，不能讓它擋掉已經上線的行情回補、data 分支
    // 提交與 Supabase 同步——2026-09-15 起這裡的例外讓美股快取落後 7 天、日韓落後
    // 4 天，卻沒有任何一項失敗跟這些既有功能本身有關。缺資料的市場已經在上面
    // 印出警告，指令本身不再視為失敗。
}

/// <summary>
/// 更新歷來上榜海外個股的日 K 到 data/imports-turnover-bars，網站匯出只讀這裡。
/// 個別標的抓不到只警告；被限流中止時回非零，讓 workflow 顯示這一步沒做完（已抓到的照常保存）。
/// </summary>
static async Task RunTurnoverLeaderBarsAsync(IServiceProvider services, string[] args)
{
    var markets = ParseMarketOverviewMarkets(args) ?? ["us", "jp", "kr"];
    using var scope = services.CreateScope();
    var report = await scope.ServiceProvider.GetRequiredService<TurnoverLeaderBarBackfiller>()
        .RunAsync(markets, new Progress<string>(Console.WriteLine));

    Console.WriteLine($"海外上榜股日 K（{string.Join(", ", markets)}）：{report.Symbols} 檔，更新 {report.Updated} 檔，其中抓整段 {report.Full} 檔，失敗 {report.Failed.Count} 檔。");
    if (report.Failed.Count > 0)
    {
        Console.WriteLine($"::warning::海外上榜股日 K 沒更新到：{string.Join(", ", report.Failed.Take(20))}");
    }

    if (report.Stopped)
    {
        Console.Error.WriteLine("Yahoo Finance 連續限流，剩下的下一次再補。");
        Environment.ExitCode = 1;
    }
}

/// <summary>
/// 檢查各市場最近一個已收盤交易日的成交排行有沒有存到。收集指令刻意不因缺市場而失敗
/// （不能擋住行情回補），所以漏收時整輪仍是綠燈；workflow 用這個指令的結果決定警報。
/// </summary>
static async Task RunMarketTurnoverCheckAsync(IServiceProvider services, string[] args)
{
    using var scope = services.CreateScope();
    var store = scope.ServiceProvider.GetRequiredService<MarketTurnoverStore>();

    foreach (var market in ParseMarketOverviewMarkets(args) ?? ["us", "jp", "kr"])
    {
        var expected = MarketTurnoverTradingDates.LatestCompleted(market, DateTimeOffset.UtcNow);
        var saved = await store.LoadAsync(market, expected) is not null;
        Console.WriteLine($"{market} {expected:yyyy-MM-dd} 成交排行：{(saved ? "已保存" : "沒有收到")}。");

        if (!saved)
        {
            Environment.ExitCode = 1;
        }
    }
}

/// <summary>
/// 回補成交排行歷史（見 <see cref="MarketTurnoverBackfiller"/>）。預設不覆蓋既有檔案，
/// 也不會動已經由即時收集寫入的真值快照；--since 沒給時預設抓最近 200 個日曆天，
/// 涵蓋台股日期選擇器 120 個交易日的窗口還留餘裕。
/// </summary>
static async Task RunMarketTurnoverBackfillAsync(IServiceProvider services, string[] args)
{
    var markets = ParseMarketOverviewMarkets(args) ?? ["us", "jp", "kr"];
    var overwrite = args.Contains("--overwrite", StringComparer.OrdinalIgnoreCase);
    var sinceArgument = args.SkipWhile(argument => !string.Equals(argument, "--since", StringComparison.OrdinalIgnoreCase))
        .Skip(1)
        .FirstOrDefault();
    var earliestDate = sinceArgument is not null && DateOnly.TryParse(sinceArgument, out var parsed)
        ? parsed
        : DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-200));

    using var scope = services.CreateScope();
    var backfiller = scope.ServiceProvider.GetRequiredService<MarketTurnoverBackfiller>();
    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    Console.WriteLine($"成交排行回補：{string.Join(", ", markets)}；起始日 {earliestDate:yyyy-MM-dd}；overwrite={overwrite}");
    Console.WriteLine();

    foreach (var market in markets)
    {
        try
        {
            var report = await backfiller.BackfillAsync(market, earliestDate, overwrite, progress, cts.Token);
            Console.WriteLine();
            Console.WriteLine(
                $"{report.Market}: 候選池 {report.CandidateCount} 檔，成功取得日線 {report.SeriesFetchedCount} 檔，"
                + $"失敗 {report.FailedSymbols.Count} 檔。寫入 {report.WrittenDates.Count} 天、"
                + $"略過既有 {report.SkippedExistingDates.Count} 天、不足 20 檔略過 {report.InsufficientDates.Count} 天。");
            if (report.WrittenDates.Count > 0)
            {
                Console.WriteLine($"  寫入範圍：{report.WrittenDates[0]:yyyy-MM-dd} ~ {report.WrittenDates[^1]:yyyy-MM-dd}");
            }
            if (report.FailedSymbols.Count > 0)
            {
                Console.WriteLine($"  失敗代號（前 20）：{string.Join(", ", report.FailedSymbols.Take(20))}");
            }
            Console.WriteLine();
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine();
            Console.WriteLine("已中斷。已寫入的資料都保留在快取。");
            return;
        }
    }
}

/// <summary>
/// 收集一次或持續收集日韓精簡盤中快照。此命令只發佈 Storage CDN，不寫入台股
/// intraday_* 資料表；每次輸出都是 index/risk/產業代表的固定小名冊。
/// </summary>
static async Task RunMarketOverviewIntradayAsync(IServiceProvider services, string[] args)
{
    var loop = args.Contains("--loop", StringComparer.OrdinalIgnoreCase);
    var markets = ParseMarketOverviewMarkets(args) ?? ["jp", "kr"];
    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var publishedRounds = 0;
    var failedRounds = 0;
    DateTimeOffset? nextTurnoverAttemptAt = null;

    using var scope = services.CreateScope();
    var collector = scope.ServiceProvider.GetRequiredService<MarketOverviewIntradayCollector>();
    var turnoverCollector = scope.ServiceProvider.GetRequiredService<MarketTurnoverCollector>();
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        Console.WriteLine(
            $"日韓盤中市場總覽：{string.Join(", ", markets)}；"
            + (loop
                ? $"總覽每 {CollectionSchedule.AsiaOverviewIntradayInterval.TotalMinutes:0} 分鐘一輪、成交排行每 {CollectionSchedule.AsiaTurnoverIntradayInterval.TotalMinutes:0} 分鐘嘗試一次，至 {CollectionSchedule.AsiaOverviewIntradayEnd:HH\\:mm}。"
                : "抓一輪後結束。"));

        while (true)
        {
            var report = await collector.CollectOnceAsync(markets, new Progress<string>(Console.WriteLine), cts.Token);
            publishedRounds += report.PublishedMarkets.Count;

            var turnoverAttemptAt = DateTimeOffset.UtcNow;
            if (CollectionSchedule.IsAsiaTurnoverAttemptDue(turnoverAttemptAt, nextTurnoverAttemptAt))
            {
                // 先消耗時槽再呼叫來源；Yahoo 429 或其他失敗也要等 20 分鐘，避免重試風暴。
                nextTurnoverAttemptAt = CollectionSchedule.NextAsiaTurnoverAttempt(turnoverAttemptAt);
                var turnoverReport = await turnoverCollector.CollectAsync(
                    markets, isFinal: false, cancellationToken: cts.Token);
                if (turnoverReport.SkippedMarkets.Count > 0)
                {
                    // 排行是可降級的獨立流；失敗只顯示警告，不計入總覽失敗輪次。
                    foreach (var warning in turnoverReport.Warnings)
                    {
                        Console.WriteLine($"成交排行本輪未發布：{warning}");
                    }
                }
            }

            if (report.IncompleteMarkets.Count > 0 || report.RateLimitedMarkets.Count > 0 || report.NotConfiguredMarkets.Count > 0)
            {
                failedRounds++;
                foreach (var incomplete in report.IncompleteMarkets)
                {
                    Console.WriteLine(
                        $"{incomplete.Market} 本輪不完整：指數缺 {string.Join(", ", incomplete.MissingIndices)}；"
                        + $"產業 {incomplete.ValidSectorCount}/{incomplete.MinimumSectorCount}。保留上一份 latest。 ");
                }
            }

            if (!loop)
            {
                break;
            }

            var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);
            var next = CollectionSchedule.NextRound(now, CollectionSchedule.AsiaOverviewIntradayInterval);
            if (TimeOnly.FromDateTime(next.DateTime) > CollectionSchedule.AsiaOverviewIntradayEnd)
            {
                break;
            }

            await Task.Delay(next - now, cts.Token);
        }
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
        Console.WriteLine("日韓盤中收集已中斷；已發佈的不可變快照保留。 ");
        return;
    }

    Console.WriteLine($"日韓盤中收工：發佈 {publishedRounds} 市場輪次，異常輪次 {failedRounds}。");
    if (failedRounds > 0)
    {
        throw new InvalidOperationException("日韓盤中有不完整、限流或 Storage 設定錯誤的輪次；請查看 workflow 日誌。 ");
    }
}

static IReadOnlyList<string>? ParseMarketOverviewMarkets(string[] args)
{
    var inline = args.FirstOrDefault(argument => argument.StartsWith("--markets=", StringComparison.OrdinalIgnoreCase));
    var value = inline is null
        ? args.SkipWhile(argument => !string.Equals(argument, "--markets", StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .FirstOrDefault()
        : inline["--markets=".Length..];

    if (value is null)
    {
        return null;
    }

    var markets = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    if (markets.Length == 0)
    {
        throw new ArgumentException("--markets 後必須帶至少一個市場 key，例如 --markets jp,kr。");
    }

    return markets;
}

/// <summary>
/// 增量更新上市櫃月營收的官方申報日期（見 <see cref="RevenueFilingCollector"/>）。
/// 失敗時以非零狀態結束，但已查完的部分都已存檔，下一輪會接著查。
/// </summary>
static async Task RunRevenueFilingSyncAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var collector = scope.ServiceProvider.GetRequiredService<RevenueFilingCollector>();
    var today = DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Asia/Taipei").DateTime);

    try
    {
        var report = await collector.CollectAsync(today, new Progress<string>(Console.WriteLine));
        Console.WriteLine($"營收申報日期已更新到 {report.Through:yyyy-MM-dd}：查詢 {report.Queries} 段，讀到 {report.Filings} 筆。");
    }
    catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
        or InvalidDataException or System.Text.Json.JsonException or IOException)
    {
        Console.Error.WriteLine($"營收申報日期更新失敗：{exception.Message}。已查完的部分都保留，下一輪接著查。");
        Environment.ExitCode = 1;
    }
}

/// <summary>
/// 檢查美股行情是不是「新鮮」——只讀本機已經回補好的 data/imports-us、
/// data/imports-overview，不呼叫 Yahoo Finance，也不需要 <c>SUPABASE_DB_URL</c>。
///
/// 這支指令回答 2026-09-11 那個事故問過的問題：<c>backfill-us</c>／
/// <c>backfill-overview</c> 都回報成功，不代表抓到的是「今天」的收盤——Yahoo Finance
/// 的日 K 陣列不是收盤就立刻更新，指數比個股／類股 ETF 快好幾個小時，兩份回補
/// 當天都吃到「成功但停在前一個交易日」，卻沒有任何步驟失敗、也沒有任何警報。
///
/// 刻意跟 <c>backfill-us</c>／<c>backfill-overview</c> 分開一支指令、獨立成敗，
/// 而不是把斷言直接寫進那兩支下載器：兩支下載器沒有 <c>if: !cancelled()</c> 銜接，
/// 讓它們回報「資料還沒新鮮」的失敗會連帶擋掉後面 backfill-overview／保存快取／
/// 同步／對帳，反而讓原本能寫進去的資料也進不去。獨立成一支帶
/// <c>continue-on-error: true</c> 的檢查步驟，才能只影響「新鮮度」這一顆燈號，
/// 不影響其他步驟正常寫入已經抓得到的資料——這是比「直接讓下載器失敗」更安全的作法。
/// </summary>
static async Task RunUsFreshnessCheckAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var usStore = scope.ServiceProvider.GetRequiredService<UsDailyQuoteStore>();
    var overviewStore = scope.ServiceProvider.GetRequiredService<MarketOverviewStore>();

    var expected = UsMarketCalendar.ExpectedLatestTradingDate(DateTimeOffset.UtcNow);
    var healthy = true;

    Console.WriteLine($"預期最新交易日（依美東時間換算，已排除美股休市日）：{expected:yyyy-MM-dd}");
    Console.WriteLine();

    // 個股觀察清單：只看「那一天的檔案在不在」，不要求每一檔都到齊。觀察清單大小、
    // Yahoo 配額略過都會讓「每一檔都有」在正常情況下也偶爾不成立；只看檔案在不在
    // 就已經對應到 2026-09-11 實際發生的失效模式——Yahoo 還沒 propagate 時，
    // 連一檔都不會有當天資料，那天的檔案根本不存在。
    var usSnapshots = await usStore.LoadAllAsync();
    var latestUs = usSnapshots.Count > 0 ? usSnapshots[^1].TradingDate : (DateOnly?)null;

    if (latestUs is null || latestUs < expected)
    {
        healthy = false;
        Console.WriteLine(
            $"美股個股（imports-us）最新交易日是 {DescribeDate(latestUs)}，還沒到 {expected:yyyy-MM-dd}。");
    }
    else
    {
        Console.WriteLine($"美股個股（imports-us）最新交易日 {latestUs:yyyy-MM-dd}，符合預期。");
    }

    // 市場總覽（指數＋VIX＋類股 ETF，共 16 檔）：要求全部到齊，不是「任一檔」——
    // 這是 2026-09-11 真正讓畫面出問題的情境：指數已經更新，類股 ETF 還沒到，
    // 兩者混在同一個面板卻沒有任何徵兆。加密貨幣 24/7 交易，不適用「平日收盤」
    // 這個假設，不列入這個斷言（見 MarketOverviewCatalog 的分類）。
    var overviewHistory = await overviewStore.LoadAllAsync();
    IReadOnlyList<MarketOverviewSymbol> equitySymbols =
        [.. MarketOverviewCatalog.UsIndices, MarketOverviewCatalog.UsVix, .. MarketOverviewCatalog.UsSectors];
    var overviewResult = MarketOverviewCalculator.DetermineAsOfDate(overviewHistory, equitySymbols);

    if (overviewResult.AsOfDate is null || overviewResult.AsOfDate < expected)
    {
        healthy = false;
        Console.WriteLine(
            $"市場總覽（imports-overview 指數／VIX／類股 ETF）整批到齊的最新交易日是 "
            + $"{DescribeDate(overviewResult.AsOfDate)}，還沒到 {expected:yyyy-MM-dd}。");

        if (overviewResult.AheadSymbols.Count > 0)
        {
            Console.WriteLine(
                $"已經有更新資料、但其餘標的還沒到齊的 symbol：{string.Join(", ", overviewResult.AheadSymbols)}");
        }
    }
    else
    {
        Console.WriteLine($"市場總覽（imports-overview）整批到齊的最新交易日 {overviewResult.AsOfDate:yyyy-MM-dd}，符合預期。");
    }

    if (healthy)
    {
        return;
    }

    Console.WriteLine();
    Console.WriteLine("資料還沒新鮮：可能是 Yahoo Finance 還沒 propagate 完，也可能今天是美股假日——");
    Console.WriteLine("這支指令不接美股假日日曆，假日這裡一定會誤報，需要人判斷。");
    Environment.ExitCode = 1;

    static string DescribeDate(DateOnly? date) => date is { } value ? value.ToString("yyyy-MM-dd") : "（沒有任何快取）";
}

static async Task RunDailyBarBackfillAsync(IServiceProvider services, string[] args)
{
    // 靜態站可往回看 120 個基準日；日 K 還要再往前取三個月，
    // 所以預設跟行情資料窗一致保留 300 個交易日，不能只補最近 90 天。
    var targetTradingDays = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 300;
    var startFrom = args.Length > 2 && DateOnly.TryParse(args[2], out var parsedDate)
        ? parsedDate
        : DateOnly.FromDateTime(DateTime.Today);

    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<MarketDataDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();

    Console.WriteLine($"開始補抓最近 {targetTradingDays} 個交易日的日 K，截止 {startFrom:yyyy-MM-dd}。 ");
    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine("只補開盤、最高、最低，不會改寫既有成交值、成交量、成交筆數或收盤價。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillDailyBarsAsync(
            targetTradingDays, startFrom, progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine($"完成。涵蓋 {report.TradingDayCount} 天"
            + $"（更新 {report.UpdatedCount}、略過已有日 K {report.SkippedCount}）");

        if (report.FailedDates.Count > 0)
        {
            Console.WriteLine($"失敗 {report.FailedDates.Count} 天："
                + string.Join(", ", report.FailedDates.Select(date => date.ToString("yyyy-MM-dd"))));
            Console.WriteLine("重跑同一個指令即可補上失敗日期。");
            Environment.ExitCode = 1;
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。已完成的日 K 都保留在快取，重跑會從缺少的日期繼續。");
    }
}

/// <summary>
/// 以交易所官方 ETF 名冊補齊既有快取。這個指令會寫入 data/imports，
/// 應只在 data branch 與明確資料更新授權下執行。
/// </summary>
/// <summary>
/// 把六碼 TDR（舊解析器沒保存）補進既有快取。已補的日期自己略過，重跑同一個指令即可接續。
/// </summary>
static async Task RunTdrBackfillAsync(IServiceProvider services, string[] args)
{
    var targetTradingDays = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 300;
    var startFrom = args.Length > 2 && DateOnly.TryParse(args[2], out var parsedDate)
        ? parsedDate
        : DateOnly.FromDateTime(DateTime.Today);

    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<MarketDataDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();

    Console.WriteLine($"開始補抓最近 {targetTradingDays} 個交易日的 TDR 行情，截止 {startFrom:yyyy-MM-dd}。");
    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine("只新增快取裡還沒有的 TDR，既有的列（含四碼 TDR）完全不動。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillTdrAsync(targetTradingDays, startFrom, progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine($"完成。涵蓋 {report.TradingDayCount} 天"
            + $"（處理 {report.UpdatedCount} 天、新增 {report.AddedQuoteCount} 列、略過已補 {report.SkippedCount}）。");

        if (report.FailedDates.Count > 0)
        {
            Console.WriteLine($"失敗 {report.FailedDates.Count} 天："
                + string.Join(", ", report.FailedDates.Select(date => date.ToString("yyyy-MM-dd"))));
            Console.WriteLine("重跑同一個指令即可補上失敗日期。");
            Environment.ExitCode = 1;
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。完成的 TDR 快取已保留，重跑會從尚未補齊的日期繼續。");
    }
}

/// <summary>
/// 把興櫃日統計補進既有快取。每天的完整流程都會呼叫（已補的日期自己略過，只有剛公布的今天會真的下載），
/// 也是一次性補三百個交易日歷史的指令。
/// </summary>
static async Task RunEmergingBackfillAsync(IServiceProvider services, string[] args)
{
    var targetTradingDays = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 300;
    var today = DateOnly.FromDateTime(DateTime.Today);
    var startFrom = args.Length > 2 && DateOnly.TryParse(args[2], out var parsedDate)
        ? parsedDate
        : today;

    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<MarketDataDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();

    Console.WriteLine($"開始補抓最近 {targetTradingDays} 個交易日的興櫃行情，截止 {startFrom:yyyy-MM-dd}。");
    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine("只新增興櫃的列，不會改動上市、上櫃、ETF 與指數的既有行情。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillEmergingAsync(
            targetTradingDays, startFrom, progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine($"完成。涵蓋 {report.TradingDayCount} 天"
            + $"（補入興櫃 {report.UpdatedCount}、略過已補快取 {report.SkippedCount}）。");

        // 興櫃日統計要到下午四點半才公布；今天還沒公布是預期內，不算失敗，
        // 否則每天下午的完整流程都會在這一步亮紅燈。更早的日期補不到才是真的有問題。
        var pendingToday = report.FailedDates.Where(date => date >= today).ToArray();
        var failed = report.FailedDates.Where(date => date < today).ToArray();

        if (pendingToday.Length > 0)
        {
            Console.WriteLine("今天的興櫃日統計尚未公布（約 16:30 後才有），之後的流程會自動補上。");
        }

        if (failed.Length > 0)
        {
            Console.WriteLine($"失敗 {failed.Length} 天："
                + string.Join(", ", failed.Select(date => date.ToString("yyyy-MM-dd"))));
            Console.WriteLine("重跑同一個指令即可補上失敗日期。");
            Environment.ExitCode = 1;
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。完成的興櫃快取已保留，重跑會從尚未補齊的日期繼續。");
    }
}

static async Task RunReferenceBackfillAsync(IServiceProvider services, string[] args)
{
    var targetTradingDays = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 300;
    var startFrom = args.Length > 2 && DateOnly.TryParse(args[2], out var parsedDate)
        ? parsedDate
        : DateOnly.FromDateTime(DateTime.Today);

    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<ReferenceDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<DailyReferenceStore>();

    Console.WriteLine($"開始補抓最近 {targetTradingDays} 個交易日的官方參考價，截止 {startFrom:yyyy-MM-dd}。");
    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine("只新增官方參考價快取（還原權息的依據），不會改動既有行情快取。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillAsync(targetTradingDays, startFrom, progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine($"完成。涵蓋 {report.TradingDayCount} 天"
            + $"（新增 {report.UpdatedCount}、略過已補快取 {report.SkippedCount}）。");

        if (report.FailedDates.Count > 0)
        {
            Console.WriteLine($"失敗 {report.FailedDates.Count} 天："
                + string.Join(", ", report.FailedDates.Select(date => date.ToString("yyyy-MM-dd"))));
            Console.WriteLine("重跑同一個指令即可補上失敗日期。");
            Environment.ExitCode = 1;
        }

        if (!report.ActionsUpdated && !report.Aborted)
        {
            Console.WriteLine("官方除權息事件簿有月份沒查到，重跑同一個指令即可補上。");
            Environment.ExitCode = 1;
        }

        if (report.Aborted)
        {
            Console.WriteLine("因連續失敗而提早停止，請稍後（等官方解除限流）再重跑。");
            Environment.ExitCode = 1;
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。完成的參考價快取已保留，重跑會從尚未補齊的日期繼續。");
    }
}

static async Task RunEtfBackfillAsync(IServiceProvider services, string[] args)
{
    var targetTradingDays = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 300;
    var startFrom = args.Length > 2 && DateOnly.TryParse(args[2], out var parsedDate)
        ? parsedDate
        : DateOnly.FromDateTime(DateTime.Today);

    using var scope = services.CreateScope();
    var downloader = scope.ServiceProvider.GetRequiredService<MarketDataDownloader>();
    var store = scope.ServiceProvider.GetRequiredService<DailyQuoteStore>();

    Console.WriteLine($"開始補抓最近 {targetTradingDays} 個交易日的 ETF 行情與日 K，截止 {startFrom:yyyy-MM-dd}。");
    Console.WriteLine($"快取位置：{store.Directory}");
    Console.WriteLine("只新增或更新官方名冊確認的 ETF，不會重算一般股票的成交值排行。");
    Console.WriteLine();

    var progress = new Progress<string>(Console.WriteLine);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var report = await downloader.BackfillEtfsAsync(
            targetTradingDays, startFrom, progress, cts.Token);

        Console.WriteLine();
        Console.WriteLine($"完成。涵蓋 {report.TradingDayCount} 天"
            + $"（補入 ETF {report.UpdatedCount}、略過已補快取 {report.SkippedCount}）。");

        if (report.FailedDates.Count > 0)
        {
            Console.WriteLine($"失敗 {report.FailedDates.Count} 天："
                + string.Join(", ", report.FailedDates.Select(date => date.ToString("yyyy-MM-dd"))));
            Console.WriteLine("重跑同一個指令即可補上失敗日期。");
            Environment.ExitCode = 1;
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。完成的 ETF 快取已保留，重跑會從尚未補齊的日期繼續。");
    }
}

/// <summary>
/// <c>publish-only</c> 不寫入 data 分支，故只能在日 K 快取已與目前格式一致時使用。
/// 這個檢查刻意只看 schema 版本；個別官方回應暫缺的情況仍由完整流程與圖表資料不足提示處理。
/// </summary>
static async Task RunDailyBarCacheVerificationAsync(IServiceProvider services, string[] args)
{
    var targetTradingDays = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 300;
    var startFrom = args.Length > 2 && DateOnly.TryParse(args[2], out var parsedDate)
        ? parsedDate
        : DateOnly.FromDateTime(DateTime.Today);
    var store = services.GetRequiredService<DailyQuoteStore>();
    var snapshots = await store.LoadAllAsync();
    var outdated = DailyBarCacheVersionChecker.FindOutdatedSnapshots(
        snapshots,
        targetTradingDays,
        startFrom);

    if (outdated.Count == 0)
    {
        Console.WriteLine($"日 K 快取版本已是 v{DailyQuoteSnapshot.CurrentDailyBarSchemaVersion}，可安全純發布。");
        return;
    }

    Console.Error.WriteLine(
        $"日 K 快取有 {outdated.Count} 天仍是舊格式（{outdated[0]:yyyy-MM-dd} ～ {outdated[^1]:yyyy-MM-dd}）。");
    Console.Error.WriteLine(
        "不可使用 publish-only；請在收盤後以 publish-only=false 執行完整流程，"
        + "讓 backfill-bars 回補完成後再發布。");
    Environment.ExitCode = 1;
}

/// <summary>
/// 更新月營收，然後重算「上個月」那一格給網頁看的 YOY／MOM／創幾個月新高。
///
/// 不帶參數時只打兩支 OpenAPI（上市＋上櫃各一支，一次給完全部公司的最新一期），
/// 幾十秒就跑完，所以排程可以在公告期每兩小時打一次。
/// --backfill 是一次性的歷史回補，逐月去公開資訊觀測站抓，會慢很多。
/// </summary>
static async Task RunRevenueAsync(IServiceProvider services, string[] args)
{
    // 已經有資料的月份直接略過，但最近兩個月一律重抓：
    // 公告期內每天都有新的幾十家補進來，更正也多半發生在剛公告完那陣子。
    const int AlwaysRefreshMonths = 2;

    var backfillIndex = Array.IndexOf(args, "--backfill");
    var backfillMonths = backfillIndex >= 0 && args.Length > backfillIndex + 1
        && int.TryParse(args[backfillIndex + 1], out var parsed)
        ? parsed
        : 0;

    // 只補興櫃的歷史營收。既有月份已經有上市櫃資料，--backfill 會把它們當成「已定案」略過，
    // 補不進興櫃，所以這是獨立的旗標；重複執行只是無害的覆蓋寫入。
    var emergingBackfillIndex = Array.IndexOf(args, "--backfill-emerging");
    var emergingBackfillMonths = emergingBackfillIndex >= 0 && args.Length > emergingBackfillIndex + 1
        && int.TryParse(args[emergingBackfillIndex + 1], out var parsedEmerging)
        ? parsedEmerging
        : 0;

    using var scope = services.CreateScope();
    var client = scope.ServiceProvider.GetRequiredService<RevenueClient>();
    var store = scope.ServiceProvider.GetRequiredService<RevenueStore>();
    var migrations = scope.ServiceProvider.GetRequiredService<SchemaMigrations>();
    var options = scope.ServiceProvider.GetRequiredService<IOptions<MarketDataOptions>>().Value;

    if (!SchemaMigrations.Report(await migrations.CheckAsync(), migrations.Directory))
    {
        Environment.ExitCode = 1;
        return;
    }

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei).DateTime);
    var eligible = RevenueSummaryCalculator.EligibleMonth(today);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        if (emergingBackfillMonths > 0)
        {
            Console.WriteLine($"只補興櫃的歷史營收：{emergingBackfillMonths} 個月，從 {eligible:yyyy-MM} 往回。");
            Console.WriteLine("每個月兩個檔案（國內／外國企業），中間有延遲避免被擋。");
            Console.WriteLine();

            var emergingMonth = eligible;
            var skippedMonths = new List<string>();

            for (var index = 0; index < emergingBackfillMonths; index++, emergingMonth = emergingMonth.AddMonths(-1))
            {
                try
                {
                    var rows = await client.GetEmergingMonthAsync(emergingMonth, cts.Token);

                    if (rows.Count == 0)
                    {
                        Console.WriteLine($"{emergingMonth:yyyy-MM} 沒有興櫃營收（還沒公告或報表不存在）。");
                    }
                    else
                    {
                        await store.SaveMonthlyAsync(rows, cts.Token);
                        Console.WriteLine($"{emergingMonth:yyyy-MM} 興櫃寫入 {rows.Count} 檔。");
                    }
                }
                catch (InvalidDataException exception)
                {
                    // 很舊的月份版面可能不同。這是一次性的歷史回補，單一月份解不出來就略過，
                    // 不讓它中止其餘月份；創高月數只需要夠長的連續歷史，缺幾個很舊的月份不影響近期。
                    skippedMonths.Add($"{emergingMonth:yyyy-MM}");
                    Console.WriteLine($"{emergingMonth:yyyy-MM} 解析失敗，略過：{exception.Message}");
                }

                await Task.Delay(options.RequestDelayMilliseconds, cts.Token);
            }

            Console.WriteLine();

            if (skippedMonths.Count > 0)
            {
                Console.WriteLine($"略過 {skippedMonths.Count} 個月：{string.Join("、", skippedMonths)}");
            }
        }

        if (backfillMonths > 0)
        {
            var existing = await store.LoadMonthCountsAsync(cts.Token);

            Console.WriteLine($"回補 {backfillMonths} 個月，從 {eligible:yyyy-MM} 往回。");
            Console.WriteLine("每個月要抓四個檔案（上市／上櫃 × 國內／外國企業），中間有延遲避免被擋。");
            Console.WriteLine();

            var month = eligible;

            for (var index = 0; index < backfillMonths; index++, month = month.AddMonths(-1))
            {
                var settled = index >= AlwaysRefreshMonths;

                if (settled && existing.TryGetValue(month, out var count) && count > 0)
                {
                    Console.WriteLine($"{month:yyyy-MM} 已有 {count} 檔，略過。");
                    continue;
                }

                var rows = await client.GetMonthAsync(month, cts.Token);

                if (rows.Count == 0)
                {
                    // 還沒到公告期的月份，觀測站給的是一頁空表。這不是錯誤。
                    Console.WriteLine($"{month:yyyy-MM} 沒有資料（還沒公告或報表不存在）。");
                }
                else
                {
                    await store.SaveMonthlyAsync(rows, cts.Token);
                    Console.WriteLine($"{month:yyyy-MM} 寫入 {rows.Count} 檔。");
                }

                await Task.Delay(options.RequestDelayMilliseconds, cts.Token);
            }

            Console.WriteLine();
        }

        var latest = await client.GetLatestAsync(cts.Token);

        if (latest.Count > 0)
        {
            await store.SaveMonthlyAsync(latest, cts.Token);
            Console.WriteLine($"最新一期寫入 {latest.Count} 檔。");
        }
        else
        {
            // 抓取或解析失敗現在會直接丟出來，走到這裡代表對方真的回了一份空的。
            Console.WriteLine("最新一期是空的，只用資料庫裡已有的歷史重算。");
        }

        // 上面那兩支 OpenAPI 是**整批出表**的，出表日期擺在回應裡：2026-09-02 當天問到的
        // 還是「出表日期 1150817、資料年月 11507」，也就是 8/17 那份七月的完整名單。
        // 換句話說公告期內先報的那幾十家，OpenAPI 根本還沒收進去。
        //
        // 觀測站的逐月報表則是即時的：同一天問 115 年 8 月，sii 26 KB、otc 22 KB，
        // 解出 49 檔已公告。只靠 OpenAPI 的話這 49 檔要等到 9/17 前後才會出現，
        // 使用者在 9/02 看到的就是「明明已經公布了卻沒抓到」（筆記 #47）。
        //
        // 所以上個月一律再走一次觀測站。四個檔案、幾十 KB，比漏掉資料便宜太多。
        // 月份已經定案之後這一趟會抓到跟資料庫一樣的內容，寫進去是無害的覆蓋，
        // 而且公司事後更正營收時也會跟著更新。
        //
        // backfillMonths > 0 時上面的迴圈第一圈就是 eligible，而且 index 0 一定小於
        // AlwaysRefreshMonths，不會被「已有資料就略過」擋掉，這裡再抓一次是白跑四個檔案。
        if (backfillMonths == 0)
        {
            var eligibleRows = await client.GetMonthAsync(eligible, cts.Token);

            if (eligibleRows.Count > 0)
            {
                await store.SaveMonthlyAsync(eligibleRows, cts.Token);
                Console.WriteLine($"{eligible:yyyy-MM} 觀測站寫入 {eligibleRows.Count} 檔。");
            }
            else
            {
                Console.WriteLine($"{eligible:yyyy-MM} 觀測站還是空表，這個月還沒有人公告。");
            }
        }

        // 整張原始表一次約 6 MB，排程一個月跑幾十次，而多數時候根本沒有新資料。
        // 手動回補與 --full（例如計算規則改了）一律全部重算。
        var refresh = await store.LoadRefreshStateAsync(cts.Token);
        var fullRefresh = args.Contains("--full")
            || backfillMonths > 0
            || emergingBackfillMonths > 0
            || RevenueSummaryCalculator.NeedsFullRefresh(eligible, refresh.LatestMonth, refresh.LastHistoryWrite);

        if (!fullRefresh && refresh.DirtyTickers.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine($"完成。上個月是 {eligible:yyyy-MM}，營收沒有變動，不重算。");
            return;
        }

        var history = fullRefresh
            ? await store.LoadHistoryAsync(cts.Token)
            : await store.LoadHistoryAsync(refresh.DirtyTickers, cts.Token);
        var (summaries, historySummaries) = RevenueSummaryCalculator.SummarizeAll(eligible, history);

        await store.SaveSummariesAsync(
            summaries,
            historySummaries,
            fullRefresh ? null : refresh.DirtyTickers,
            cts.Token);

        var highs = summaries.Count(item => item.Summary.HighStreak is not null);

        Console.WriteLine();
        Console.WriteLine(
            $"完成（{(fullRefresh ? "全部重算" : $"只重算有變動的 {refresh.DirtyTickers.Count} 家")}）。"
            + $"上個月是 {eligible:yyyy-MM}，{summaries.Length} 檔有營收"
            + $"（這次算了 {history.Count} 檔、彈窗摘要 {historySummaries.Length:N0} 列），"
            + $"其中 {highs} 檔創高。");

        if (fullRefresh && summaries.Length == 0)
        {
            Console.WriteLine($"{eligible:yyyy-MM} 目前一檔都還沒公告，網頁上的營收欄會全部顯示 —。");
        }
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。已寫入的月份都保留在資料庫，重跑會略過。");
    }
}

/// <summary>
/// 重大訊息。不帶參數就是抓當日那一份，這是每日排程要跑的；
/// <c>--backfill 天數</c> 會再往回一天一天補，只在需要歷史的時候手動跑。
///
/// 兩件事的先後是有意義的：當日那一份的欄位最齊（有符合條款、有說明全文），
/// 而且明天就沒了，所以先抓它，回補失敗也不影響今天的收成。
/// </summary>
static async Task RunMaterialEventAsync(IServiceProvider services, string[] args)
{
    // 最近幾天一律重抓。觀測站當天還會陸續補進來，而且早期抓到的那幾天可能是
    // 只有主旨的回補版本，重抓一次才有機會把條款與說明補齊。
    const int AlwaysRefreshDays = 3;

    var backfillIndex = Array.IndexOf(args, "--backfill");
    var backfillDays = backfillIndex >= 0 && args.Length > backfillIndex + 1
        && int.TryParse(args[backfillIndex + 1], out var parsed)
        ? parsed
        : 0;

    using var scope = services.CreateScope();
    var client = scope.ServiceProvider.GetRequiredService<MaterialEventClient>();
    var store = scope.ServiceProvider.GetRequiredService<MaterialEventStore>();
    var migrations = scope.ServiceProvider.GetRequiredService<SchemaMigrations>();
    var options = scope.ServiceProvider.GetRequiredService<IOptions<MarketDataOptions>>().Value;

    if (!SchemaMigrations.Report(await migrations.CheckAsync(), migrations.Directory))
    {
        Environment.ExitCode = 1;
        return;
    }

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei).DateTime);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cts.Cancel();
    };

    try
    {
        var latest = await client.GetLatestAsync(cts.Token);

        if (latest.Count > 0)
        {
            Console.WriteLine($"當日重大訊息寫入 {await store.SaveAsync(latest, cts.Token)} 則。");
        }
        else
        {
            // 抓取或解析失敗會直接丟出來，走到這裡代表對方真的回了一份空的（例如連假）。
            Console.WriteLine("當日重大訊息是空的。");
        }

        if (backfillDays > 0)
        {
            var existing = await store.LoadDayCountsAsync(cts.Token);

            Console.WriteLine();
            Console.WriteLine($"回補 {backfillDays} 天，從 {today:yyyy-MM-dd} 往回。觀測站一天一個請求。");
            Console.WriteLine();

            var day = today;

            for (var index = 0; index < backfillDays; index++, day = day.AddDays(-1))
            {
                if (index >= AlwaysRefreshDays && existing.TryGetValue(day, out var count) && count > 0)
                {
                    Console.WriteLine($"{day:yyyy-MM-dd} 已有 {count} 則，略過。");
                    continue;
                }

                var rows = await client.GetDayAsync(day, cts.Token);

                if (rows.Count == 0)
                {
                    // 假日沒有人發言。這不是錯誤。
                    Console.WriteLine($"{day:yyyy-MM-dd} 沒有公告。");
                }
                else
                {
                    Console.WriteLine($"{day:yyyy-MM-dd} 寫入 {await store.SaveAsync(rows, cts.Token)} 則。");
                }

                await Task.Delay(options.RequestDelayMilliseconds, cts.Token);
            }
        }

        var total = (await store.LoadDayCountsAsync(cts.Token)).ToArray();

        Console.WriteLine();
        Console.WriteLine(total.Length == 0
            ? "資料庫裡還沒有任何重大訊息。"
            : $"完成。資料庫裡共 {total.Sum(entry => entry.Value):N0} 則，"
                + $"涵蓋 {total[0].Key:yyyy-MM-dd} 到 {total[^1].Key:yyyy-MM-dd}。");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine();
        Console.WriteLine("已中斷。已寫入的日子都保留在資料庫，重跑會略過。");
    }
}

/// <summary>
/// 統一的「今天是不是開盤日」入口，供 GitHub Actions 用 exit code 判斷，不必解析文字輸出。
/// 0＝開盤、10＝確定休市、20＝不確定（呼叫端要維持原本重試行為，不能當成休市處理）。
/// </summary>
static async Task<int> RunMarketDayAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var resolver = scope.ServiceProvider.GetRequiredService<TradingDayResolver>();

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, taipei);
    var today = DateOnly.FromDateTime(localNow.DateTime);

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var status = await resolver.ResolveAsync(
        today, TimeOnly.FromDateTime(localNow.DateTime), CollectionSchedule.IntradayGiveUp, cts.Token);

    Console.WriteLine($"{today:yyyy-MM-dd} {status}");

    return status switch
    {
        MarketDayStatus.Open => 0,
        MarketDayStatus.Closed => 10,
        _ => 20
    };
}

/// <summary>
/// 匯出證交所休市日曆給不方便跑 .NET 的呼叫端（intraday.yml 開盤前的純 bash 等待迴圈）
/// 用 curl 離線比對，不必每個空轉的 hop 都冷啟動 dotnet run。
/// </summary>
static async Task RunExportMarketCalendarAsync(IServiceProvider services, string[] args)
{
    if (args is not [_, var outputPath])
    {
        throw new ArgumentException("用法：export-market-calendar <輸出檔路徑>");
    }

    using var scope = services.CreateScope();
    var holidayCalendar = scope.ServiceProvider.GetRequiredService<TwseHolidayCalendar>();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

    var closedDates = await holidayCalendar.GetClosedDatesAsync(cts.Token);

    var document = new
    {
        generatedAt = DateTimeOffset.UtcNow,
        closedDates = closedDates.Select(date => date.ToString("yyyy-MM-dd")).ToArray()
    };

    var fullPath = Path.GetFullPath(outputPath);
    var directory = Path.GetDirectoryName(fullPath);
    if (!string.IsNullOrEmpty(directory))
    {
        Directory.CreateDirectory(directory);
    }

    await File.WriteAllTextAsync(fullPath, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }), cts.Token);

    Console.WriteLine($"已寫入 {closedDates.Count} 個休市日到 {outputPath}。");
}

/// <summary>
/// 印出台股的日內量能曲線 f(t)：走到某個時刻時，全日成交額平均已經跑掉幾成。
///
/// 這是「當日成交額預估」要用的分母。現在網頁上用的是時間比例（線性），
/// 已知早盤高估、中午低估；要換成這條曲線之前得先看它穩不穩定，所以先做成報表。
/// </summary>
static async Task RunCurveAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var migrations = scope.ServiceProvider.GetRequiredService<SchemaMigrations>();

    if (!SchemaMigrations.Report(await migrations.CheckAsync(), migrations.Directory))
    {
        Environment.ExitCode = 1;
        return;
    }

    var points = await scope.ServiceProvider.GetRequiredService<IntradayCurveStore>().LoadAsync();

    if (points.Count == 0)
    {
        Console.WriteLine("還沒有任何盤中量能曲線。收集器每跑一輪就會寫一列。");
        return;
    }

    var taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");
    var days = points.Select(point => point.TradeDate).Distinct().Count();

    // 同一個時刻在不同天的比例平均起來就是 f(t)。格子寬度跟著收集間隔走，
    // 因為間隔就是資料的解析度：格子開得比間隔窄，多出來的格子只會是空的。
    // 每一輪本來就對齊時鐘，但舊資料是「跑完再睡」留下的，時刻會飄，先歸格再平均。
    var slotMinutes = Math.Max(1, (int)CollectionSchedule.IntradayInterval.TotalMinutes);

    var slots = points
        .Select(point =>
        {
            var local = TimeZoneInfo.ConvertTime(point.CapturedAt, taipei);
            var minute = local.Hour * 60 + local.Minute;

            return (Slot: minute / slotMinutes * slotMinutes, point.Ratio);
        })
        .GroupBy(item => item.Slot)
        .OrderBy(group => group.Key)
        .ToList();

    Console.WriteLine($"盤中量能曲線：{days} 個交易日、{points.Count} 個資料點。");
    Console.WriteLine();
    Console.WriteLine("時刻    量能比例 f(t)   時間比例   差距     天數");

    foreach (var slot in slots)
    {
        var volumeRatio = slot.Average(item => item.Ratio);
        var elapsed = Math.Clamp((slot.Key - (9 * 60)) / 270.0, 0, 1);

        Console.WriteLine($"{slot.Key / 60:00}:{slot.Key % 60:00}   {volumeRatio,10:P1}"
            + $"   {elapsed,8:P1}   {volumeRatio - elapsed,+7:P1}   {slot.Count(),4}");
    }

    Console.WriteLine();
    Console.WriteLine(
        "這份報表用「自算 ÷ 當天自己最後一輪」的比例畫形狀，只供診斷用。"
        + "成交額預估實際用的分母改用官方口徑校準，見 IntradayTurnoverCalibration"
        + "（分母是當天官方 daily_quotes 總額，不是自己的最後一輪）。");
}

internal sealed record PublishedManifest
{
    [JsonPropertyName("supabase")]
    public required PublishedSupabase Supabase { get; init; }
}

internal sealed record PublishedSupabase
{
    [JsonPropertyName("url")]
    public required string Url { get; init; }

    [JsonPropertyName("anonKey")]
    public required string AnonKey { get; init; }
}

internal sealed record PublicIntradayRow
{
    [JsonPropertyName("symbol")]
    public required string Symbol { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("market")]
    public required string Market { get; init; }

    [JsonPropertyName("price")]
    public decimal? Price { get; init; }

    [JsonPropertyName("turnover")]
    public long Turnover { get; init; }

    [JsonPropertyName("change_percent")]
    public decimal? ChangePercent { get; init; }

    [JsonPropertyName("trade_date")]
    public required DateOnly TradeDate { get; init; }

    [JsonPropertyName("captured_at")]
    public required DateTimeOffset CapturedAt { get; init; }

    [JsonPropertyName("twse_index")]
    public decimal? TwseIndex { get; init; }

    [JsonPropertyName("twse_change_percent")]
    public decimal? TwseChangePercent { get; init; }

    [JsonPropertyName("tpex_index")]
    public decimal? TpexIndex { get; init; }

    [JsonPropertyName("tpex_change_percent")]
    public decimal? TpexChangePercent { get; init; }

    [JsonPropertyName("open_price")]
    public decimal? OpenPrice { get; init; }

    [JsonPropertyName("high_price")]
    public decimal? HighPrice { get; init; }

    [JsonPropertyName("low_price")]
    public decimal? LowPrice { get; init; }
}

internal sealed record PublicIntradaySnapshot(
    DateOnly TradeDate,
    DateTimeOffset CapturedAt,
    IntradaySnapshot Snapshot);
