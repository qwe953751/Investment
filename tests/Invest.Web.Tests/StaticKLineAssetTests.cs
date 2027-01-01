using Invest.Web.Infrastructure.StaticSite;

namespace Invest.Web.Tests;

public sealed class StaticKLineAssetTests
{
    [Fact]
    public void 日K使用浮動彈窗且不插入排行表格列()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("id=\"kline-popover\"", html, StringComparison.Ordinal);
        Assert.Contains("role=\"dialog\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("renderKLineRow", script, StringComparison.Ordinal);
        Assert.DoesNotContain("className = 'kline-row'", script, StringComparison.Ordinal);
        Assert.Contains(".kline-popover", styles, StringComparison.Ordinal);
        Assert.Contains("position: fixed", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 日K圖包含五條均線()
    {
        var script = ReadAsset("site.js");

        foreach (var period in new[] { 5, 10, 20, 60, 240 })
        {
            Assert.Contains($"ma{period}", script, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void K線標題連到MoneyDJ財經百科的公司條目()
    {
        // 使用者要的是有「公司簡介／產品與競爭條件／市場銷售及競爭」的百科條目，
        // 不是個股行情頁 ZCX_xxxx.djhtm——那頁只有新聞，一個章節都沒有。
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("function moneyDjStockUrl(ticker, name)", script, StringComparison.Ordinal);
        Assert.Contains("https://www.moneydj.com/kmdj/wiki/wikisubjectlist.aspx?op=3&b=", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ZCX/ZCX_", script, StringComparison.Ordinal);
        Assert.Contains("moneyDjStockUrl(ticker, name)", script, StringComparison.Ordinal);

        // 「立凱-KY」「國巨*」這種尾綴百科查不到，送出去前要先削掉。
        Assert.Contains("function moneyDjSearchKeyword(name)", script, StringComparison.Ordinal);
        Assert.Contains("/\\s*[-－](KY|DR)$/i", script, StringComparison.Ordinal);

        // Blazor 端是同一條連結的第二份實作，忘了一起改就會兩邊連到不同地方。
        var razor = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Invest.Web",
            "Features",
            "TradingValueRanking",
            "Components",
            "DailyKLineChart.razor"));

        Assert.Contains("https://www.moneydj.com/kmdj/wiki/wikisubjectlist.aspx?op=3&b=", razor, StringComparison.Ordinal);
        Assert.DoesNotContain("ZCX/ZCX_", razor, StringComparison.Ordinal);
        Assert.Contains("MoneyDjKeyword", razor, StringComparison.Ordinal);
        Assert.Contains("className = 'kline-title-link'", script, StringComparison.Ordinal);
        Assert.Contains("target = '_blank'", script, StringComparison.Ordinal);
        Assert.Contains("rel = 'noopener noreferrer'", script, StringComparison.Ordinal);
        Assert.Contains(".kline-title-link", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void K棒顏色比同一根的開盤價而不是比昨收()
    {
        // 這條規則的正本是 DailyKLineTrendCalculator（close 比 Open）。
        // 筆記 #46：3037 欣興 09/01 開 921、收 971，比昨收是跌（昨收較高）、
        // 比自己的開盤是漲——使用者要看的是這根棒子今天走出來的方向，不是跟昨天比。
        // 之前改成「已收盤棒比昨收、盤中即時棒比開盤」兩套規則，使用者驗收時指出
        // 已收盤的棒子（09/01 早已收盤）也該比開盤，才改成兩種棒子一視同仁都比開盤，
        // 不再區分 live／historical。bar.previousClose 之後被查價線的漲跌幅顯示
        // 另外用掉了（純顯示用途，跟顏色規則無關），所以「不用 previousClose」
        // 只鎖定 klineTrendClass 這個函式本身，不是鎖整支 script。
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");
        var trendStart = script.IndexOf("function klineTrendClass(bar)", StringComparison.Ordinal);
        var trendEnd = script.IndexOf("function renderKLineSvg", trendStart, StringComparison.Ordinal);

        Assert.True(trendStart >= 0 && trendEnd > trendStart, "找不到 klineTrendClass。");

        var trendFunction = script[trendStart..trendEnd];

        Assert.Contains("function klineTrendClass(bar)", script, StringComparison.Ordinal);
        Assert.Contains("return close > open", script, StringComparison.Ordinal);
        Assert.DoesNotContain("bar.previousClose", trendFunction, StringComparison.Ordinal);
        Assert.DoesNotContain("bar.live", trendFunction, StringComparison.Ordinal);

        Assert.Contains(".kline-backdrop", styles, StringComparison.Ordinal);
        var normalizedStyles = styles.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.DoesNotContain(".kline-backdrop {\n    pointer-events: none", normalizedStyles, StringComparison.Ordinal);
        Assert.Contains("el('kline-backdrop').addEventListener('click', () => closeKLine(false));", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 外觀切換只留淺色與深色兩個獨立選項()
    {
        // 2026-09-02 迴歸：有人以「多餘」為由把 data-theme-value="light" 那顆按鈕拿掉，
        // 只留系統／深色。但「系統」在深色模式的 OS 上解出來就是深色，於是深色
        // 使用者按遍所有按鈕都還是深色，完全沒有回到淺色的路徑。
        //
        // 這一輪是另一種改法，不是走回頭路：把「系統」整個拿掉，只留淺色／深色
        // 兩顆互相獨立、直接指定的按鈕。兩顆都不經過系統解讀，所以不會重現上面
        // 那條死路——沒有「系統」這個中間狀態，就沒有「系統剛好解成同一種顏色」
        // 這回事；淺色永遠一鍵回得去，深色也是。
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("data-theme-value=\"light\"", html, StringComparison.Ordinal);
        Assert.Contains("data-theme-value=\"dark\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-theme-value=\"system\"", html, StringComparison.Ordinal);

        // 沒有按鈕會再讓畫面停在「沒設 [data-theme]」這個中間狀態，
        // 舊的系統跟隨媒體查詢分支已經是死碼，確認一併拿掉了。
        Assert.DoesNotContain("@media (prefers-color-scheme: dark)", styles, StringComparison.Ordinal);
        Assert.Contains(":root[data-theme=\"dark\"]", styles, StringComparison.Ordinal);

        Assert.Contains("function applyTheme(preference)", script, StringComparison.Ordinal);
        Assert.Contains("document.documentElement.dataset.theme = preference;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("delete document.documentElement.dataset.theme", script, StringComparison.Ordinal);
        Assert.DoesNotContain("matchMedia('(prefers-color-scheme: dark)')", script, StringComparison.Ordinal);
    }

    [Fact]
    public void K線切換頁籤或交易日會關閉彈窗但盤中更新會重畫內容()
    {
        var script = ReadAsset("site.js");
        var updateStart = script.IndexOf("function update(changes)", StringComparison.Ordinal);
        var updateEnd = script.IndexOf("let snapshotNote", updateStart, StringComparison.Ordinal);
        var update = script[updateStart..updateEnd];

        Assert.DoesNotContain("expandedKLineView", script, StringComparison.Ordinal);
        Assert.Contains("closeKLine(false)", update, StringComparison.Ordinal);
        Assert.Contains("refreshKLinePopover", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 年線不主導K棒價格尺度且超出時標示圖外()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("KLINE_PRICE_SCALE_AVERAGES", script, StringComparison.Ordinal);
        Assert.Contains("line.key !== 'ma240'", script, StringComparison.Ordinal);
        Assert.Contains("（圖外）", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 漲跌幅依原欄位週期排序且不顯示掛牌簡寫()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("toPriceChangeCell", script, StringComparison.Ordinal);
        Assert.Contains("label: '日'", script, StringComparison.Ordinal);
        Assert.Contains("label: '週'", script, StringComparison.Ordinal);
        Assert.Contains("label: '年'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("label: flags.weeklyFromListing", script, StringComparison.Ordinal);
        Assert.DoesNotContain("label: flags.yearFromListing", script, StringComparison.Ordinal);
        Assert.Contains("value: priceSortValue", script, StringComparison.Ordinal);
        Assert.Contains("availablePriceSortPeriods(current?.rows ?? [])", script, StringComparison.Ordinal);
        Assert.Contains("row.weeklyPriceChange", script, StringComparison.Ordinal);
        Assert.Contains("row.yearToDatePriceChange", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 漲跌幅與營收增減共用放大的上下層排版()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("metric-stack price-change", script, StringComparison.Ordinal);
        Assert.Contains("metric-stack revenue-growth", script, StringComparison.Ordinal);
        Assert.Contains("metric-line metric-primary", script, StringComparison.Ordinal);
        Assert.Contains("metric-line metric-secondary", script, StringComparison.Ordinal);
        var normalizedStyles = styles.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(".metric-primary {\n    font-size: 16px", normalizedStyles, StringComparison.Ordinal);
        Assert.Contains(".metric-secondary {\n    font-size: 14px", normalizedStyles, StringComparison.Ordinal);
    }

    [Fact]
    public void 市場改為代號旁標記且不再佔獨立欄位()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        // 興櫃的標記是「興」；TDR 是種類而不是市場，標記為「DR」（見 tw-securities-search.test.mjs）。
        Assert.Contains("const MARKET_MARK = { twse: '市', tpex: '櫃', emerging: '興' }", script, StringComparison.Ordinal);
        Assert.Contains("marketMark: row.kind === 'tdr' ? 'DR' : MARKET_MARK[row.market]", script, StringComparison.Ordinal);
        Assert.Contains("mark.className = 'market-mark'", script, StringComparison.Ordinal);
        Assert.Contains(".market-mark", styles, StringComparison.Ordinal);
        Assert.DoesNotContain("key: 'market', title: '市場'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 個股列表名稱依日漲跌顯示淡底色且交易限制移到代號右側()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("const stockNameChangeClass", script, StringComparison.Ordinal);
        Assert.Contains("tickerBadges: toBadges(row.ticker, row)", script, StringComparison.Ordinal);
        Assert.Contains("className = 'badges ticker-badges'", script, StringComparison.Ordinal);

        // 停止交易（筆記 #84）：「停」是實心反白的單字徽章，排在「處／全」前面；
        // 排行、自訂頁、族群成員與資產持倉共用同一個畫法。
        Assert.Contains("badges.push(suspended)", script, StringComparison.Ordinal);
        Assert.Contains("function appendTickerBadges(parent, badges)", script, StringComparison.Ordinal);
        Assert.Contains(".badge.suspended", styles, StringComparison.Ordinal);
        Assert.Contains(":root[data-theme=\"dark\"] .badge.suspended", styles, StringComparison.Ordinal);
        Assert.Contains("stockNameChangeClass(member.priceRow.priceChange)", script, StringComparison.Ordinal);
        Assert.Contains("td.stock-name.stock-name-change-up", styles, StringComparison.Ordinal);
        Assert.Contains("td.stock-name.stock-name-change-down", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 行動版名稱欄縮窄可換兩行且橫向捲動時固定()
    {
        var styles = ReadAsset("site.css");

        Assert.Contains(".ranking-table td.stock-name {", styles, StringComparison.Ordinal);
        Assert.Contains("min-width: 80px;", styles, StringComparison.Ordinal);
        Assert.Contains("max-width: 80px;", styles, StringComparison.Ordinal);
        Assert.Contains("left: 80px;", styles, StringComparison.Ordinal);
        Assert.Contains("box-sizing: border-box;", styles, StringComparison.Ordinal);
        Assert.Contains("min-width: 104px;", styles, StringComparison.Ordinal);
        Assert.Contains("max-width: 104px;", styles, StringComparison.Ordinal);
        Assert.Contains("max-width: 88px;", styles, StringComparison.Ordinal);
        Assert.Contains("-webkit-line-clamp: 2;", styles, StringComparison.Ordinal);
        Assert.Contains("z-index: 2;", styles, StringComparison.Ordinal);
        Assert.DoesNotContain(
            ".ranking-table td.stock-name:not(.stock-name-change-up):not(.stock-name-change-down)",
            styles,
            StringComparison.Ordinal);
        Assert.Contains("td.stock-name.stock-name-change-up", styles, StringComparison.Ordinal);
        Assert.Contains("td.stock-name.stock-name-change-down", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤後可切換單日與區間比較並使用單日對此前區間平均()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var exporter = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Invest.Web",
            "Infrastructure",
            "StaticSite",
            "StaticSiteExporter.cs"));

        Assert.Contains("id=\"comparison-mode-options\"", html, StringComparison.Ordinal);
        Assert.Contains("const COMPARISON_MODES", script, StringComparison.Ordinal);
        Assert.Contains("comparisonMode: 'range'", script, StringComparison.Ordinal);
        // 單日比較每個期間一份檔，前端與匯出器的檔名要一致；只有切到「單日」才下載。
        // 檔案是事先 gzip 的 .json.gz，前端組檔名一律經過 rankingFilePath()（見 StaticRankingGzipTests）。
        Assert.Contains("`single-${selection.period}-${selection.date}`", script, StringComparison.Ordinal);
        Assert.Contains("$\"single-{comparison.PeriodDays}-{date:yyyy-MM-dd}.json.gz\"", exporter, StringComparison.Ordinal);
        Assert.Contains("ComparisonMode.SingleDay", exporter, StringComparison.Ordinal);
    }

    [Fact]
    public void 筆記編輯器使用較大的輸入字體()
    {
        var styles = ReadAsset("site.css");

        Assert.Contains(".notes-editor-card .notes-form-grid input", styles, StringComparison.Ordinal);
        Assert.Contains("font-size: 17px", styles, StringComparison.Ordinal);
        Assert.Contains(".notes-editor-card .notes-content-field textarea", styles, StringComparison.Ordinal);
        Assert.Contains("font-size: 18px", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 筆記類型與狀態篩選上下排列()
    {
        var styles = ReadAsset("site.css").Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains(".notes-filter-groups {\n    flex-direction: column;\n    align-items: flex-start;", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 資產Dashboard保留上方頁籤且帳戶名稱切換明細()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("assetDashboardScreen = 'account'", script, StringComparison.Ordinal);
        Assert.Contains("← 返回 Dashboard", script, StringComparison.Ordinal);
        Assert.DoesNotContain("el('page-header').hidden = assetsView", script, StringComparison.Ordinal);
        Assert.Contains("asset-account-link", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ASSET_DASHBOARD_VARIANTS", script, StringComparison.Ordinal);
        Assert.Contains("id=\"assets-page\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"view-options\"", html, StringComparison.Ordinal);
        Assert.Contains(".asset-dashboard-overview", styles, StringComparison.Ordinal);
        Assert.Contains(".asset-account-content", styles, StringComparison.Ordinal);
        Assert.Contains("background: var(--surface)", styles, StringComparison.Ordinal);
        Assert.Contains(".asset-dashboard-donut-inside", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 日K只接受已標記為向前還原權息的每檔資料()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("data/kline", script, StringComparison.Ordinal);
        Assert.Contains("forward-rights-dividends", script, StringComparison.Ordinal);
        Assert.Contains("還原權息日 K", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 日K顯示檢視日前三個月而不是只取三根()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const KLINE_MONTHS = 3", script, StringComparison.Ordinal);
        Assert.Contains("date.setMonth(date.getMonth() - KLINE_MONTHS)", script, StringComparison.Ordinal);
        Assert.Contains(
            ".filter(bar => bar.date >= startDate && bar.date <= endDate)",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain(".slice(-3)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 日K資料不足時標題顯示實際起日並明確提示()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("function hasIncompleteKLineHistory", script, StringComparison.Ordinal);
        Assert.Contains("const actualStartDate = bars[0]?.date ?? requestedStartDate;", script, StringComparison.Ordinal);
        Assert.Contains("此檔日 K 資料目前從", script, StringComparison.Ordinal);
        Assert.Contains("圖表只顯示可用區間", script, StringComparison.Ordinal);
        Assert.Contains(".daily-kline-coverage", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 個股K線標題下顯示可點擊的族群連結()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("const topicRow = document.createElement('div');", script, StringComparison.Ordinal);
        Assert.Contains("topicRow.className = 'daily-kline-topic-row';", script, StringComparison.Ordinal);
        Assert.Contains("topicRow.append(topicLabel, makeTopicCell(ticker, attributionOf(ticker)))", script, StringComparison.Ordinal);
        Assert.Contains("button.addEventListener('click', () => focusTopic(topicId));", script, StringComparison.Ordinal);
        Assert.Contains(".daily-kline-topic-row .topic-links", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 指數K線保留標題而個股才顯示族群列()
    {
        var script = ReadAsset("site.js");
        var indexStart = script.IndexOf("function renderIndexKLinePopover", StringComparison.Ordinal);
        var stockStart = script.IndexOf("function renderKLinePopover", StringComparison.Ordinal);

        Assert.True(indexStart >= 0 && stockStart > indexStart, "找不到指數／個股 K 線彈窗函式。");

        var indexFunction = script[indexStart..stockStart];

        Assert.Contains("header.append(title, close);", indexFunction, StringComparison.Ordinal);
        Assert.Contains("card.append(header);", indexFunction, StringComparison.Ordinal);
        Assert.DoesNotContain("daily-kline-topic-row", indexFunction, StringComparison.Ordinal);
    }

    [Fact]
    public void Blazor排行榜手機版表頭與內容固定代號名稱欄()
    {
        var root = FindRepositoryRoot();
        var razor = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Invest.Web",
            "Features",
            "TradingValueRanking",
            "Pages",
            "TradingValueRanking.razor"));
        var styles = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Invest.Web",
            "Features",
            "TradingValueRanking",
            "Pages",
            "TradingValueRanking.razor.css"));

        Assert.Contains("\"ticker\" => \" col-ticker\"", razor, StringComparison.Ordinal);
        Assert.Contains("\"name\" => \" col-name\"", razor, StringComparison.Ordinal);
        Assert.Contains(".ranking-table th.col-ticker", styles, StringComparison.Ordinal);
        Assert.Contains(".ranking-table th.col-name", styles, StringComparison.Ordinal);
        Assert.Contains("-webkit-line-clamp: 2;", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 指數K線包含上下圖與本機樣板入口()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");
        var exporter = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Invest.Web",
            "Infrastructure",
            "StaticSite",
            "StaticSiteExporter.cs"));
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "021_market_index_kline.sql"));

        Assert.Contains("market-indexes.json", script, StringComparison.Ordinal);
        Assert.Contains("function toggleIndexKLine", script, StringComparison.Ordinal);
        Assert.Contains("function renderIndexKLineSvg", script, StringComparison.Ordinal);
        Assert.Contains("INDEX_KLINE_LOCAL_PREVIEW", script, StringComparison.Ordinal);
        Assert.Contains("const INDEX_KLINE_MOVING_AVERAGES = KLINE_MOVING_AVERAGES;", script, StringComparison.Ordinal);
        Assert.Contains("const INDEX_KLINE_PRICE_SCALE_AVERAGES = KLINE_PRICE_SCALE_AVERAGES;", script, StringComparison.Ordinal);
        Assert.Contains("for (const period of [5, 10, 20, 60, 240])", script, StringComparison.Ordinal);
        Assert.Contains("renderIndexKLineLegend(bars)", script, StringComparison.Ordinal);
        Assert.Contains("...INDEX_KLINE_PRICE_SCALE_AVERAGES.map", script, StringComparison.Ordinal);
        Assert.Contains("包含 MA5、MA10、MA20、MA60、MA240", script, StringComparison.Ordinal);
        Assert.Contains("var marketIndexStartDate = dataSet.MarketIndices.Count > 0", exporter, StringComparison.Ordinal);
        Assert.Contains("dataSet.MarketIndices.Min(day => day.TradingDate)", exporter, StringComparison.Ordinal);
        Assert.Contains("RoundKLine(point.Ma240)", exporter, StringComparison.Ordinal);
        Assert.Contains("twse_index_open", script, StringComparison.Ordinal);
        Assert.Contains("data-index-market", script, StringComparison.Ordinal);
        Assert.Contains("上層：指數 K 棒", script, StringComparison.Ordinal);
        Assert.Contains("下層：", script, StringComparison.Ordinal);
        Assert.Contains("index-kline-section-title", styles, StringComparison.Ordinal);
        Assert.Contains("index-kline-turnover-bar", styles, StringComparison.Ordinal);
        Assert.Contains("twse_index_open", migration, StringComparison.Ordinal);
        Assert.Contains("tpex_index_low", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中指數K線缺少OHLC時不應把空值轉成零()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function intradayIndexKLineBar", StringComparison.Ordinal);
        var end = script.IndexOf("function selectedIndexKLineBars", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到盤中指數 K 線資料轉換函式。");

        var function = script[start..end];

        // 缺少 db/021 欄位時值會是 null；Number(null) 會變成 0，不能只檢查 finite。
        Assert.Contains("values.every(value => Number.isFinite(value) && value > 0)", function, StringComparison.Ordinal);
    }

    [Fact]
    public void 指數均線必須裁切在上層K線區()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function renderIndexKLineSvg", StringComparison.Ordinal);
        var end = script.IndexOf("function renderIndexKLinePopover", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到指數 K 線 SVG 繪圖函式。");

        var function = script[start..end];

        Assert.Contains("const priceClipId = `index-kline-price-clip-${market}`", function, StringComparison.Ordinal);
        Assert.Contains("svgElement('clipPath'", function, StringComparison.Ordinal);
        Assert.Contains("height: priceBottom - top", function, StringComparison.Ordinal);
        Assert.Contains("'clip-path': `url(#${priceClipId})`", function, StringComparison.Ordinal);
    }

    [Fact]
    public void 個股K線縮短底部空白並帶入下層成交量與成本線()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");
        var exporter = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Invest.Web",
            "Infrastructure",
            "StaticSite",
            "StaticSiteExporter.cs"));
        var start = script.IndexOf("function renderKLineSvg", StringComparison.Ordinal);
        var end = script.IndexOf("function renderKLineLegend", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到個股 K 線 SVG 繪圖函式。");

        var function = script[start..end];

        Assert.Contains("const height = 360;", function, StringComparison.Ordinal);
        Assert.Contains("const priceBottom = 232;", function, StringComparison.Ordinal);
        Assert.Contains("const volumeTop = 260;", function, StringComparison.Ordinal);
        Assert.Contains("const volumeBottom = 320;", function, StringComparison.Ordinal);
        Assert.Contains("const dateLabelY = 350;", function, StringComparison.Ordinal);
        Assert.Contains("下層：成交量", function, StringComparison.Ordinal);
        Assert.Contains("bar.tradingVolume", function, StringComparison.Ordinal);
        Assert.Contains("class: `daily-kline-volume-bar ${klineTrendClass(bar)}`", function, StringComparison.Ordinal);
        Assert.Contains("const scale = niceKLineScale(prices);", function, StringComparison.Ordinal);
        Assert.Contains("kLineAxisText(price, scale.step)", function, StringComparison.Ordinal);
        Assert.Contains("class: 'daily-kline-holding-cost'", function, StringComparison.Ordinal);
        Assert.Contains("klineHoldingCostPriceText", function, StringComparison.Ordinal);
        Assert.Contains("RoundKLine(point.TradingVolume)", exporter, StringComparison.Ordinal);
        Assert.Contains(".daily-kline-volume-bar.daily-kline-up", styles, StringComparison.Ordinal);
        Assert.Contains(".daily-kline-volume-bar.daily-kline-down", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void K線可用查價線檢視游標所在日的數值()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("function renderKLineReferenceControls", script, StringComparison.Ordinal);
        Assert.Contains("let klineReferenceLines = { price: true, volume: true, turnover: true, cost: true };", script, StringComparison.Ordinal);
        Assert.Contains("function klineHoldingCost(ticker, market)", script, StringComparison.Ordinal);
        Assert.Contains("if (SITE_ACCESS !== 'admin' || !klineReferenceLines.cost)", script, StringComparison.Ordinal);
        Assert.Contains("referenceOptions.push({ key: 'cost', label: '成本' });", script, StringComparison.Ordinal);
        Assert.Contains("defaultAssetOwnerName: 'Frank'", script, StringComparison.Ordinal);
        Assert.Contains("defaultAssetOwnerName: '財神'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("KLINE_LAYOUT_LOCAL_PREVIEW", script, StringComparison.Ordinal);
        Assert.Contains("查價線", script, StringComparison.Ordinal);
        Assert.Contains("function attachKLineInteractions", script, StringComparison.Ordinal);
        Assert.Contains("daily-kline-reference-line", script, StringComparison.Ordinal);
        Assert.Contains(".daily-kline-reference-line", styles, StringComparison.Ordinal);
        Assert.DoesNotContain("daily-kline-tooltip", script, StringComparison.Ordinal);
        Assert.DoesNotContain(".daily-kline-tooltip", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 查價線標籤顯示交易日與數值()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function attachKLineInteractions", StringComparison.Ordinal);
        var end = script.IndexOf("// 紅漲綠跌比", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到 K 線互動函式。");

        var function = script[start..end];

        // 日 K 的日期是 MM/DD；週 K、月 K 由 layout.dateLabel 換成週期起訖（10/19~10/22、2026/10）。
        Assert.Contains("const referenceDate = layout.dateLabel", function, StringComparison.Ordinal);
        Assert.Contains(": String(bar.date ?? '').replaceAll('-', '/').slice(-5);", function, StringComparison.Ordinal);
        Assert.Contains("referenceValues.push(`${bar.isLive ? '現價' : '收盤'} ${toFixedText(priceValue, 2)}${changeText}`);", function, StringComparison.Ordinal);
        Assert.Contains("assetChangePercent(priceValue, Number(bar.previousClose))", function, StringComparison.Ordinal);
        Assert.Contains("assetHoldingPriceChangeText(changePercent)", function, StringComparison.Ordinal);
        Assert.Contains("referenceValues.push(`${layout.lowerLabel}", function, StringComparison.Ordinal);
        Assert.Contains("referenceSummary.replaceChildren();", function, StringComparison.Ordinal);
        Assert.Contains("`${referenceDate} ${priceReference.label} ${priceReference.value}`", function, StringComparison.Ordinal);
        Assert.Contains("kline-price-change ${klinePriceChangeClass(priceReference.changePercent)}", function, StringComparison.Ordinal);
    }

    [Fact]
    public void 台股週K與月K接上真實資料_不再顯示尚未串接的佔位()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        // 佔位說明與它的樣式都拿掉了；週期列本身（日／週／月）保留。
        Assert.DoesNotContain("資料尚未串接", script, StringComparison.Ordinal);
        Assert.DoesNotContain("daily-kline-period-empty", script, StringComparison.Ordinal);
        Assert.DoesNotContain("daily-kline-period-empty", styles, StringComparison.Ordinal);
        Assert.Contains("[['day', '日 K'], ['week', '週 K'], ['month', '月 K']]", script, StringComparison.Ordinal);

        // 圖表吃 selectedKLinePeriodBars 的結果；沒有週／月資料的舊格式檔案才顯示說明。
        Assert.Contains("selectedKLinePeriodBars(ticker, activePeriod)", script, StringComparison.Ordinal);
        Assert.Contains("renderKLineSvg(ticker, name, bars, referenceControls.status, holdingCost, activePeriod, crosshair)", script, StringComparison.Ordinal);
        Assert.Contains("資料尚未發布，請重新整理頁面後再試。", script, StringComparison.Ordinal);

        // 日 K 與週 K／月 K 一樣是 60 根的量級；不是三個月（週 K 只有 14 根、月 K 只有 4 根）。
        Assert.Contains("const KLINE_PERIOD_BARS = 60;", script, StringComparison.Ordinal);
        Assert.Contains("slice(-KLINE_PERIOD_BARS)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 台股K線檔依schemaVersion解碼_舊格式照舊_日週月共用同一個盤中即時棒()
    {
        var script = ReadAsset("site.js");

        // 解碼層：schemaVersion 2 依檔頭欄位名稱還原成物件，其他市場的物件陣列原樣通過。
        Assert.Contains("function decodeKLinePayload(raw)", script, StringComparison.Ordinal);
        Assert.Contains("raw?.schemaVersion !== 2", script, StringComparison.Ordinal);
        Assert.Contains("decodeKLinePayload(await response.json())", script, StringComparison.Ordinal);

        // 盤中即時棒與還原倍數只有一份判斷：日 K 與週／月 K 都從 klineLiveBar 取。
        Assert.Contains("function klineLiveBar(ticker)", script, StringComparison.Ordinal);
        Assert.Contains("const liveBar = klineLiveBar(ticker);", script, StringComparison.Ordinal);
        Assert.Contains("const liveBar = klineLiveBar(ticker);\n    const factor = liveBar === null ? 1 : Number(liveBar.adjustmentFactor);", script.Replace("\r\n", "\n"), StringComparison.Ordinal);

        // 公式的正本在 C#；前端的最後一根只在這裡組，且 C# 說畫不出來的週期不畫。
        Assert.Contains("function buildKLinePeriodBars(periodBars, dailyBars, period, endDate, factor = 1)", script, StringComparison.Ordinal);
        Assert.Contains("klinePeriodBarHasPrices(cSharpBar)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 查價線數值移到控制區且虛線本身不顯示文字()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");
        var start = script.IndexOf("function attachKLineInteractions", StringComparison.Ordinal);
        var end = script.IndexOf("// 紅漲綠跌比", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到 K 線互動函式。");

        var function = script[start..end];

        Assert.Contains("referenceSummary", function, StringComparison.Ordinal);
        Assert.Contains("referenceSummary.textContent", function, StringComparison.Ordinal);
        Assert.DoesNotContain("daily-kline-reference-label", function, StringComparison.Ordinal);
        Assert.DoesNotContain("svgElement('text'", function, StringComparison.Ordinal);
        Assert.Contains("className = 'kline-reference-status'", script, StringComparison.Ordinal);
        Assert.Contains("referenceControls.status", script, StringComparison.Ordinal);
        Assert.Contains(".kline-reference-status", styles, StringComparison.Ordinal);
        Assert.DoesNotContain(".daily-kline-reference-label", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 查價線切換後立即以最新K棒為基準且可同時顯示上下圖層()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function attachKLineInteractions", StringComparison.Ordinal);
        var end = script.IndexOf("// 紅漲綠跌比", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到 K 線互動函式。");

        var function = script[start..end];

        Assert.Contains("const referenceIndex = bars.length - 1;", function, StringComparison.Ordinal);
        Assert.Contains("const renderReferenceLines =", function, StringComparison.Ordinal);
        Assert.Contains("klineReferenceLines.price", function, StringComparison.Ordinal);
        Assert.Contains("klineReferenceLines[layout.lowerReferenceKey]", function, StringComparison.Ordinal);
        Assert.Contains("renderReferenceLines(referenceIndex)", function, StringComparison.Ordinal);
        Assert.Contains("hitArea.addEventListener('pointerleave', () => renderReferenceLines(referenceIndex))", function, StringComparison.Ordinal);
    }

    [Fact]
    public void 人工編輯單一標的以樹狀族群圖勾選()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");
        var start = script.IndexOf("function makeTopicMemberEditor", StringComparison.Ordinal);
        var end = script.IndexOf("// ── 已經存下的編輯 ──", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到單一標的族群編輯函式。");

        var function = script[start..end];

        Assert.Contains("function topicEditPathText", script, StringComparison.Ordinal);
        Assert.Contains("function makeTopicMemberEditTree", script, StringComparison.Ordinal);
        Assert.Contains("topic-edit-tree", function, StringComparison.Ordinal);
        Assert.Contains("topic-edit-tree-branch", script, StringComparison.Ordinal);
        Assert.Contains("topic-edit-tree-leaf", script, StringComparison.Ordinal);
        Assert.Contains("topicEditPathText(topic)", script, StringComparison.Ordinal);
        Assert.Contains("action: checked ? '加入' : '退出'", function, StringComparison.Ordinal);
        Assert.Contains("加進哪一個族群", function, StringComparison.Ordinal);
        Assert.Contains("submit.textContent = '加進這個族群'", function, StringComparison.Ordinal);
        Assert.Contains("makeTopicMemberEditTree(tree, treeNodes, effectiveNames, saveTreeChange)", function, StringComparison.Ordinal);
        Assert.DoesNotContain("topic-edit-chip-remove", function, StringComparison.Ordinal);
        Assert.DoesNotContain("topic-edit-topic-list", function, StringComparison.Ordinal);
        Assert.DoesNotContain(".topic-edit-topic-list", styles, StringComparison.Ordinal);
        Assert.Contains(".topic-edit-tree", styles, StringComparison.Ordinal);
        Assert.Contains(".topic-edit-tree-branch", styles, StringComparison.Ordinal);
        Assert.Contains(".topic-edit-tree-leaf", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 自訂頁使用單日全量資料並以一百檔分頁()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");

        Assert.Contains("{ key: 'custom', text: '自訂'", script, StringComparison.Ordinal);
        Assert.Contains("const CUSTOM_PAGE_SIZE = 100", script, StringComparison.Ordinal);
        Assert.Contains("const CUSTOM_COLUMNS", script, StringComparison.Ordinal);
        Assert.Contains("fetchPeriod(`1-${state.date}`)", script, StringComparison.Ordinal);
        Assert.Contains("sorted.slice(start, start + CUSTOM_PAGE_SIZE)", script, StringComparison.Ordinal);
        Assert.Contains("restoreViewPreferences(changes.view, changes)", script, StringComparison.Ordinal);
        Assert.Contains("'revenue_latest', 'ticker,month,yoy,mom", script, StringComparison.Ordinal);
        Assert.Contains("id=\"pagination\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void 自訂頁可切換盤後與盤中且盤中停用交易日()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");

        Assert.Contains("資料時間", html, StringComparison.Ordinal);
        Assert.Contains("id=\"custom-source-options\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"custom-time-row\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"filter-group custom-date-group\" data-view=\"custom\" data-custom-source=\"daily\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"custom-date-picker\"", html, StringComparison.Ordinal);
        Assert.Contains("? 'custom-date-picker'", script, StringComparison.Ordinal);
        Assert.Contains("data-custom-source=\"daily\"", html, StringComparison.Ordinal);
        Assert.Contains("data-custom-source=\"intraday\"", html, StringComparison.Ordinal);
        Assert.Contains("const CUSTOM_DATA_SOURCES", script, StringComparison.Ordinal);
        var sourceStart = script.IndexOf("const CUSTOM_DATA_SOURCES", StringComparison.Ordinal);
        var sourceEnd = script.IndexOf("];", sourceStart, StringComparison.Ordinal);
        var sources = script[sourceStart..sourceEnd];
        Assert.True(
            sources.IndexOf("key: 'intraday'", StringComparison.Ordinal)
                < sources.IndexOf("key: 'daily'", StringComparison.Ordinal),
            "自訂頁的資料時間選項應先顯示盤中，再顯示盤後。");
        Assert.Contains("customSource: 'daily'", script, StringComparison.Ordinal);
        Assert.Contains("function isCustomIntradayView()", script, StringComparison.Ordinal);
        Assert.Contains("requiredCustomSource === state.customSource", script, StringComparison.Ordinal);
        Assert.Contains("交易日選擇已停用", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 自訂盤中使用全市場資料而不是排行榜前一百檔()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("async function loadCustomIntraday", StringComparison.Ordinal);
        var end = script.IndexOf("async function loadCustom(", start, StringComparison.Ordinal);
        var customIntraday = script[start..end];

        Assert.Contains("ensureIntradaySnapshot(silent, force, true, context)", customIntraday, StringComparison.Ordinal);
        Assert.Contains("raw.filter(row => !isEtfIntradayRawRow(row))", customIntraday, StringComparison.Ordinal);
        Assert.Contains("totalStockCount: liveRows.length", customIntraday, StringComparison.Ordinal);
        Assert.Contains("rows,", customIntraday, StringComparison.Ordinal);
        Assert.DoesNotContain("slice(0, TOP_COUNT)", customIntraday, StringComparison.Ordinal);
    }

    [Fact]
    public void 所有盤中入口由單一旗標共用版本化快照()
    {
        var script = ReadAsset("site.js");
        var topicKLineStart = script.IndexOf("async function loadTopicIntradayKLine", StringComparison.Ordinal);
        var topicKLineEnd = script.IndexOf("function klineEndDate", topicKLineStart, StringComparison.Ordinal);
        var topicKLine = script[topicKLineStart..topicKLineEnd];

        Assert.Contains("const INTRADAY_TOPIC_TABS = new Set(['heat', 'tree']);", script, StringComparison.Ordinal);
        Assert.Contains("function usesIntradaySnapshot()", script, StringComparison.Ordinal);
        Assert.Contains("return isIntradayDataView() || isIntradayTopicDataView() || isEtfIntradayView();", script, StringComparison.Ordinal);
        Assert.Contains("function isIntradayTopicDataView()", script, StringComparison.Ordinal);
        Assert.Contains("if (isIntradayTopicDataView()) {", script, StringComparison.Ordinal);
        Assert.Contains("await loadIntradayTopicHeat();", script, StringComparison.Ordinal);
        Assert.Contains("if (!await ensureIntradaySnapshot(true))", topicKLine, StringComparison.Ordinal);
        Assert.DoesNotContain("fetchAllRows(", topicKLine, StringComparison.Ordinal);

        // CDN 設定存在時，完整盤中行情與族群熱度要走同一份版本檔；其他 Supabase 功能不因此改路徑。
        Assert.Contains("intradayCdn = manifest.intradayCdn ?? null;", script, StringComparison.Ordinal);
        Assert.Contains("async function fetchIntradayCdnSnapshot()", script, StringComparison.Ordinal);
        Assert.Contains("function initializeIntradayBroadcastChannel()", script, StringComparison.Ordinal);
        Assert.Contains("function isTaiwanIntradaySession(at = new Date())", script, StringComparison.Ordinal);
        Assert.Contains("void Promise.all([loadMarketFlags(), loadRevenue(force)])", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ETF頁籤支援雙時段交易日三層漲跌幅與成交值且不顯示資料日欄()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var start = script.IndexOf("const ETF_COLUMNS", StringComparison.Ordinal);
        var end = script.IndexOf("];", start, StringComparison.Ordinal);
        var etfColumns = script[start..end];

        Assert.Contains("{ key: 'etf', text: 'ETF'", script, StringComparison.Ordinal);
        Assert.Contains("const ETF_SESSIONS", script, StringComparison.Ordinal);
        Assert.Contains("id=\"etf-session-options\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"etf-date-picker\"", html, StringComparison.Ordinal);
        Assert.Contains("function loadEtfIntraday", script, StringComparison.Ordinal);
        Assert.Contains("data/etf/${key}.json", script, StringComparison.Ordinal);
        Assert.Contains("row.yearToDatePriceChange", etfColumns, StringComparison.Ordinal);
        Assert.Contains("title: '成交值（億）'", etfColumns, StringComparison.Ordinal);
        Assert.DoesNotContain("quoteDate", etfColumns, StringComparison.Ordinal);
    }

    [Fact]
    public void 自訂是主頁籤且個股ETF共用正式表格版面()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("id=\"custom-asset-switch\"", html, StringComparison.Ordinal);
        Assert.Contains("data-view=\"custom etf\"", html, StringComparison.Ordinal);
        Assert.Contains("function renderCustomAssetSwitch()", script, StringComparison.Ordinal);
        Assert.Contains("{ key: 'custom', label: '個股'", script, StringComparison.Ordinal);
        Assert.Contains("{ key: 'etf', label: 'ETF'", script, StringComparison.Ordinal);

        var navigationStart = script.IndexOf("const dataTabs = proto.market === 'tw'", StringComparison.Ordinal);
        var navigationEnd = script.IndexOf("const workspaceTabs", navigationStart, StringComparison.Ordinal);
        Assert.True(navigationStart >= 0 && navigationEnd > navigationStart);
        var navigation = script[navigationStart..navigationEnd];
        Assert.Contains(".filter(view => view.key !== 'etf')", navigation, StringComparison.Ordinal);
        Assert.Contains("state.view === 'etf' ? 'custom' : state.view", script, StringComparison.Ordinal);

        Assert.Contains("table-layout: fixed", styles, StringComparison.Ordinal);
        Assert.Contains(".ranking-table.custom-table .col-name", styles, StringComparison.Ordinal);
        Assert.Contains(".ranking-table.etf-table .col-name", styles, StringComparison.Ordinal);
        Assert.Contains(".ranking-table.etf-table .col-payout", styles, StringComparison.Ordinal);
        Assert.Contains("width: 15%", styles, StringComparison.Ordinal);
        Assert.Contains("width: 21%", styles, StringComparison.Ordinal);
        Assert.Contains("title: '配息資訊'", script, StringComparison.Ordinal);
        Assert.Contains("function buildEtfPayoutHistoryRow", script, StringComparison.Ordinal);
        Assert.Contains("state.etfExpandedPayoutTicker", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 自訂頁顯示營收增減而非單月營收金額()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("const CUSTOM_COLUMNS", StringComparison.Ordinal);
        var end = script.IndexOf("const columns =", start, StringComparison.Ordinal);
        var customColumns = script[start..end];

        Assert.Contains("title: '營收增減'", customColumns, StringComparison.Ordinal);
        Assert.Contains("toRevenueGrowthCell(row.ticker)", customColumns, StringComparison.Ordinal);
        Assert.Contains("?.yoy", customColumns, StringComparison.Ordinal);
        Assert.DoesNotContain("單月營收", customColumns, StringComparison.Ordinal);
        Assert.Contains("&ticker=eq.${encodeURIComponent(ticker)}&order=month.asc", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 自訂頁在營收增減旁顯示創高月數()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("const CUSTOM_COLUMNS", StringComparison.Ordinal);
        var end = script.IndexOf("const columns =", start, StringComparison.Ordinal);
        var customColumns = script[start..end];

        Assert.Contains("key: 'revenueHigh'", customColumns, StringComparison.Ordinal);
        Assert.Contains("title: '創高月數'", customColumns, StringComparison.Ordinal);
        Assert.Contains("toHighMonthsCell(row.ticker)", customColumns, StringComparison.Ordinal);
    }

    // 「沒創高」跟「還沒公告」在畫面上必須分得出來（筆記 #47）。
    // 以前兩者都是 —，掃過去只會覺得整欄都是空的，看不出哪些是真的沒創高。
    [Fact]
    public void 沒創高與還沒公告要用不同符號()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function toHighMonthsCell", StringComparison.Ordinal);
        var end = script.IndexOf("const REVENUE_CHANGE_HINT", start, StringComparison.Ordinal);
        var cell = script[start..end];

        // 還沒公告：整個 revenue 是 null。
        Assert.Contains("revenue === null", cell, StringComparison.Ordinal);
        Assert.Contains("text: '—'", cell, StringComparison.Ordinal);

        // 有這一期但沒創高：highMonths 是 null，要標成紅色的 ✕，不能跟上面同一個字。
        Assert.Contains("missing(revenue.highMonths)", cell, StringComparison.Ordinal);
        Assert.Contains("text: '✕', cls: 'numeric negative'", cell, StringComparison.Ordinal);

        // 有創高才是 N／N+。
        Assert.Contains("revenue.highMonths + (revenue.recordHigh ? '+' : '')", cell, StringComparison.Ordinal);
        Assert.Contains("'numeric positive'", cell, StringComparison.Ordinal);
    }

    // 表格只認上個月那一格，對不上就整批丟掉顯示 —。
    //
    // 2026-09-02 曾經把這裡放寬成「逐檔取自己手上最新的一期」，想解決「1 號整欄變空白」。
    // 那是修錯地方：空白的原因是抓取漏了公告期內早報的那幾十家（見 Program.cs 的
    // 「上個月一律再走一次觀測站」），放寬只會讓畫面混著兩個月份，把資料沒抓到蓋掉。
    // 這個測試就是不讓它再被放寬一次。
    [Fact]
    public void 營收儲存格只認上個月那一期()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("row.month.slice(0, 7) === eligible", script, StringComparison.Ordinal);
        Assert.DoesNotContain("revenueMonth", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 熱絡表盤後顯示正式成交額相較前一交易日比較()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function renderMarketHeat", StringComparison.Ordinal);
        var end = script.IndexOf("function showNotice", start, StringComparison.Ordinal);
        var marketHeat = script[start..end];

        Assert.Contains("全市場成交額", marketHeat, StringComparison.Ordinal);
        Assert.Contains("較前一交易日", marketHeat, StringComparison.Ordinal);
        Assert.DoesNotContain("盤後不與前一交易日比較", marketHeat, StringComparison.Ordinal);
        Assert.Contains("const turnoverDetail = turnoverChangeRate", marketHeat, StringComparison.Ordinal);
    }

    [Fact]
    public void 熱絡表盤中與盤後都顯示成交額相較前一交易日的量能比較()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function renderMarketHeat", StringComparison.Ordinal);
        var end = script.IndexOf("function showNotice", start, StringComparison.Ordinal);
        var marketHeat = script[start..end];

        Assert.Contains("view === 'intraday'", marketHeat, StringComparison.Ordinal);
        Assert.Contains("marketTurnover", marketHeat, StringComparison.Ordinal);
        Assert.Contains("marketTurnoverChangeRate", marketHeat, StringComparison.Ordinal);
        Assert.Contains("全市場預估成交額", marketHeat, StringComparison.Ordinal);
        Assert.Contains("全市場成交額是上市、上櫃與興櫃普通股一般交易的正式合計；下方比較正式成交額相較前一交易日的增減率與增減金額。", marketHeat, StringComparison.Ordinal);
        Assert.Contains("今日預估收盤成交額", marketHeat, StringComparison.Ordinal);
    }

    [Fact]
    public void 筆記可同時依類型與狀態篩選()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");

        Assert.Contains("id=\"notes-category-options\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"notes-status-options\"", html, StringComparison.Ordinal);
        Assert.Contains("let notesStatusFilter = 'all'", script, StringComparison.Ordinal);
        Assert.Contains("const statusMatches = notesStatusFilter === 'all' || note.status === notesStatusFilter;", script, StringComparison.Ordinal);
        Assert.Contains("return categoryMatches && statusMatches && textMatches;", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 私人筆記僅Frank最高權限可見且資料表由Rls保護()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "065_private_notes.sql"));
        var hardening = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "066_private_notes_access_hardening.sql"));
        var imageMigration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "067_private_note_images.sql"));
        var privateLayoutStart = html.IndexOf("id=\"private-notes-layout\"", StringComparison.Ordinal);
        var privateLayoutEnd = html.IndexOf("<section class=\"asset-excel-page\"", privateLayoutStart, StringComparison.Ordinal);

        Assert.Contains("id=\"notes-page-title\">網站維護", html, StringComparison.Ordinal);
        Assert.True(privateLayoutStart >= 0 && privateLayoutEnd > privateLayoutStart, "找不到私人筆記工作台。");
        var privateLayout = html[privateLayoutStart..privateLayoutEnd];
        Assert.Contains("id=\"private-notes-heading\"", privateLayout, StringComparison.Ordinal);
        Assert.Contains("id=\"private-notes-content\"", privateLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"private-notes-category\"", privateLayout, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"private-notes-status\"", privateLayout, StringComparison.Ordinal);
        Assert.Contains("function canAccessPrivateNotes()", script, StringComparison.Ordinal);
        Assert.Contains("SITE_ACCESS === 'admin'", script, StringComparison.Ordinal);
        Assert.Contains("loginTier === 'admin'", script, StringComparison.Ordinal);
        Assert.Contains("loginAccount?.email === FRANK_ADMIN_EMAIL", script, StringComparison.Ordinal);
        var clearStateStart = script.IndexOf("function clearPrivateNotesState()", StringComparison.Ordinal);
        var clearStateEnd = script.IndexOf("function privateNotesStorageNoteText()", clearStateStart, StringComparison.Ordinal);
        Assert.True(clearStateStart >= 0 && clearStateEnd > clearStateStart, "找不到私人筆記權限清除函式。");
        var clearState = script[clearStateStart..clearStateEnd];
        Assert.Contains("privateNotes = []", clearState, StringComparison.Ordinal);
        Assert.Contains("layout.hidden = true", clearState, StringComparison.Ordinal);
        Assert.Contains("input.value = ''", clearState, StringComparison.Ordinal);
        Assert.Contains("'private_notes'", script, StringComparison.Ordinal);
        Assert.Contains("id=\"private-notes-images\"", privateLayout, StringComparison.Ordinal);
        Assert.Contains("const PRIVATE_NOTE_IMAGES_BUCKET = 'private-note-images'", script, StringComparison.Ordinal);
        Assert.Contains("async function savePrivateNoteRemote(note, isNew = note.id === null)", script, StringComparison.Ordinal);
        Assert.Contains("attachments: normalizePrivateNoteAttachments(note.attachments)", script, StringComparison.Ordinal);
        Assert.Contains("create policy \"frank_private_notes_only\"", migration, StringComparison.Ordinal);
        Assert.Contains("alter table public.private_notes enable row level security", migration, StringComparison.Ordinal);
        Assert.Contains("grant select, insert, update, delete on table public.private_notes to authenticated", migration, StringComparison.Ordinal);
        Assert.Contains("(select auth.uid()) = user_id", migration, StringComparison.Ordinal);
        Assert.Contains("(select auth.jwt() ->> 'email') = 'admin@investment.local'", migration, StringComparison.Ordinal);
        Assert.Contains("from public, anon, authenticated, invest_writer, service_role", hardening, StringComparison.Ordinal);
        Assert.Contains("((select auth.jwt()) ->> 'email') = 'admin@investment.local'", hardening, StringComparison.Ordinal);
        Assert.Contains("public = false", imageMigration, StringComparison.Ordinal);
        Assert.Contains("create policy \"frank private note images read\"", imageMigration, StringComparison.Ordinal);
        Assert.Contains("create policy \"frank private note images upload\"", imageMigration, StringComparison.Ordinal);
        Assert.Contains("create policy \"frank private note images delete\"", imageMigration, StringComparison.Ordinal);
    }

    [Fact]
    public void 筆記清單顯示資料庫永久編號且新增不由前端配號()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("note_number", script, StringComparison.Ordinal);
        Assert.Contains("function readNoteNumber(value)", script, StringComparison.Ordinal);
        Assert.Contains("number.textContent = note.noteNumber === null ? '#—' : `#${note.noteNumber}`", script, StringComparison.Ordinal);
        Assert.Contains("Prefer: 'return=representation'", script, StringComparison.Ordinal);
        Assert.Contains("const persisted = { ...next, noteNumber: noteNumber ?? null }", script, StringComparison.Ordinal);
        Assert.Contains(".notes-list-item-number", styles, StringComparison.Ordinal);
    }

    /// <summary>
    /// 編號只認 null 當「還沒配到號」；一旦寫進 undefined，清單就會印出「#undefined」。
    /// 儲存時要把既有編號帶進 next（回應是空的就退回它），最後再把 undefined 收成 null。
    /// </summary>
    [Fact]
    public void 筆記儲存拿不到編號時退回null而不是undefined()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const existingNote = notes.find(note => note.id === id);", script, StringComparison.Ordinal);
        Assert.Contains("noteNumber: existingNote?.noteNumber ?? null,", script, StringComparison.Ordinal);
        Assert.Contains("return note.noteNumber ?? null;", script, StringComparison.Ordinal);
        Assert.Contains(
            "return readNoteNumber(saved?.note_number) ?? note.noteNumber ?? null;",
            script,
            StringComparison.Ordinal);
    }

    [Fact]
    public void 筆記儲存成功後過期讀取不得覆蓋本機清單()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("async function refreshNotes", StringComparison.Ordinal);
        var end = script.IndexOf("function notesIsStale", start, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "找不到筆記重新讀取函式。");

        var refreshNotes = script[start..end];
        Assert.Contains("let notesRevision = 0;", script, StringComparison.Ordinal);
        Assert.Contains("const revision = notesRevision;", refreshNotes, StringComparison.Ordinal);
        Assert.Contains("const loaded = await loadNotes();", refreshNotes, StringComparison.Ordinal);
        Assert.Contains("if (revision !== notesRevision)", refreshNotes, StringComparison.Ordinal);
        Assert.Contains("notes = loaded;", refreshNotes, StringComparison.Ordinal);
        Assert.Contains("notesRevision += 1;", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 筆記支援圖片附件並限制Storage範圍()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "023_notes_images.sql"));

        Assert.Contains("id=\"notes-images\"", html, StringComparison.Ordinal);
        Assert.Contains("accept=\"image/*,.heic,.heif\"", html, StringComparison.Ordinal);
        Assert.Contains("const NOTE_IMAGES_BUCKET = 'note-images';", script, StringComparison.Ordinal);
        Assert.Contains("const NOTE_IMAGE_MAX_BYTES = 5 * 1024 * 1024;", script, StringComparison.Ordinal);
        Assert.Contains("'image/heic', 'image/heif'", script, StringComparison.Ordinal);
        Assert.Contains("function noteImageSourceType(file)", script, StringComparison.Ordinal);
        Assert.Contains("async function uploadNoteImage(noteId, image)", script, StringComparison.Ordinal);
    Assert.Contains("async function removeNoteImages(paths)", script, StringComparison.Ordinal);
    Assert.Contains("attachments: note.attachments", script, StringComparison.Ordinal);
    Assert.Contains("body.attachments.length === 0", script, StringComparison.Ordinal);
    Assert.Contains("renderNoteImages(draft);", script, StringComparison.Ordinal);
        Assert.Contains(".notes-images-preview", styles, StringComparison.Ordinal);
        Assert.Contains("alter table notes", migration, StringComparison.Ordinal);
        Assert.Contains("add column if not exists attachments jsonb", migration, StringComparison.Ordinal);
        Assert.Contains("note-images", migration, StringComparison.Ordinal);
    Assert.Contains("note images anonymous upload", migration, StringComparison.Ordinal);
    Assert.Contains("storage.object.delete_many", migration, StringComparison.Ordinal);
    Assert.Contains("storage.object.delete'])", migration, StringComparison.Ordinal);
}

    [Fact]
    public void 筆記超過上限時會先在瀏覽器壓縮而不是直接拒絕()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");

        Assert.Contains("超過 5 MB 會自動壓縮", html, StringComparison.Ordinal);
        Assert.Contains("async function compressNoteImage(file)", script, StringComparison.Ordinal);
        Assert.Contains("await compressNoteImage(file)", script, StringComparison.Ordinal);
        Assert.Contains("createImageBitmap", script, StringComparison.Ordinal);
        Assert.Contains("return readNoteImageElement(file);", script, StringComparison.Ordinal);
        Assert.Contains("blob.size <= NOTE_IMAGE_TARGET_BYTES", script, StringComparison.Ordinal);
        Assert.Contains("const outputType = 'image/jpeg';", script, StringComparison.Ordinal);
        Assert.Contains("body?.message ?? body?.error", script, StringComparison.Ordinal);

        var handlerStart = script.IndexOf("el('notes-images').addEventListener('change'", StringComparison.Ordinal);
        var handlerEnd = script.IndexOf("el('notes-form').addEventListener('submit'", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerStart >= 0 && handlerEnd > handlerStart, "找不到筆記圖片選取處理函式。");
        Assert.DoesNotContain("if (file.size > NOTE_IMAGE_MAX_BYTES)", script[handlerStart..handlerEnd], StringComparison.Ordinal);
    }

    /// <summary>
    /// 日 K 的三個月起算日，兩邊要算出同一天。JS 的 setMonth 遇到 5/31 會溢位成 3/3，
    /// C# 的 AddMonths(-3) 是夾成 2/28——差三天，「資料不足」的提示就會亂。
    /// </summary>
    [Fact]
    public void 日K起算日跟著月底夾而不是讓月份溢位()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("function klineStartDate", StringComparison.Ordinal);
        var end = script.IndexOf("function hasIncompleteKLineHistory", start, StringComparison.Ordinal);
        var klineStart = script[start..end];

        Assert.Contains("date.setDate(1);", klineStart, StringComparison.Ordinal);
        Assert.Contains("date.setDate(Math.min(day, lastDayOfMonth));", klineStart, StringComparison.Ordinal);
    }

    /// <summary>
    /// 018 的 setval 在空表重跑時會退回 #1，和它自己寫的「刪除後不回收」打架；
    /// 而且沒 grant 這條 sequence，新增筆記能配到號是靠 Supabase 的預設值。
    /// </summary>
    [Fact]
    public void 筆記編號的sequence有明確授權且不會退回一號()
    {
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "020_notes_number_fix.sql"));

        Assert.Contains("grant usage, select on sequence notes_note_number_seq to anon;", migration, StringComparison.Ordinal);
        Assert.Contains("last_issued > 0", migration, StringComparison.Ordinal);
        Assert.Contains("case when is_called then last_value else last_value - 1 end", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void 族群列表也能選盤中且成員名稱會開既有K線彈窗()
    {
        var script = ReadAsset("site.js");
        var treeStart = script.IndexOf("function renderTopicTree", StringComparison.Ordinal);
        var treeEnd = script.IndexOf("function makeTopicBranchList", treeStart, StringComparison.Ordinal);
        var topicTree = script[treeStart..treeEnd];

        Assert.Contains("state.topicTab === 'tree'", script, StringComparison.Ordinal);
        Assert.Contains("loadIntradayTopicHeat", script, StringComparison.Ordinal);
        Assert.Contains("makeKLineButton(member.ticker", script, StringComparison.Ordinal);
        Assert.Contains("openAllTopicBranches", script, StringComparison.Ordinal);
        Assert.Contains("makeTopicPeriodPanel()", topicTree, StringComparison.Ordinal);
    }

    [Fact]
    public void 族群熱度排行點名稱在原表內展開成員而不自動跳頁籤()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.DoesNotContain("id=\"topic-members-popover\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("topic-members-backdrop", styles, StringComparison.Ordinal);
        Assert.Contains("rankChange", script, StringComparison.Ordinal);
        Assert.Contains("'新聞影響名次' : '名次變化'", script, StringComparison.Ordinal);
        Assert.Contains("topicHeatExpandedId", script, StringComparison.Ordinal);
        Assert.Contains("topic-heat-members-row", script, StringComparison.Ordinal);
        Assert.Contains("makeTopicMemberBlock(row)", script, StringComparison.Ordinal);
        Assert.Contains("營收增減", script, StringComparison.Ordinal);
        Assert.Contains("創高月數", script, StringComparison.Ordinal);
        Assert.Contains("toHighMonthsCell(member.ticker, revenue)", script, StringComparison.Ordinal);
        Assert.Contains("topicMemberSortKey", script, StringComparison.Ordinal);
        Assert.Contains("key === 'share'", script, StringComparison.Ordinal);
        Assert.Contains("key: 'marketShare'", script, StringComparison.Ordinal);
        Assert.Contains("依市場成交比排序", script, StringComparison.Ordinal);
        Assert.Contains("topic-member-sort-button", styles, StringComparison.Ordinal);
        Assert.Contains("topic-heat-members-row", styles, StringComparison.Ordinal);
        Assert.DoesNotContain("focusTopic(row.topicId)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("openTopicMembersPopover", script, StringComparison.Ordinal);
        Assert.DoesNotContain("topicMembersPopover", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 熱門族群可在完整列表與泡泡圖間切換且預設列表()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("topicHeatPresentation: 'list'", script, StringComparison.Ordinal);
        Assert.Contains("const TOPIC_HEAT_PRESENTATIONS", script, StringComparison.Ordinal);
        Assert.Contains("text: '列表'", script, StringComparison.Ordinal);
        Assert.Contains("text: '泡泡圖'", script, StringComparison.Ordinal);
        Assert.Contains("stored.topicHeatPresentation", script, StringComparison.Ordinal);
        Assert.Contains("makeTopicPeriodPanel(true, true)", script, StringComparison.Ordinal);
        Assert.Contains("renderTopicHeatPresentationOptions()", script, StringComparison.Ordinal);
        Assert.Contains("function makeTopicHeatBubble(rows, period)", script, StringComparison.Ordinal);
        Assert.Contains("topic-heat-bubble-svg", script, StringComparison.Ordinal);
        Assert.Contains("weightedPriceChangeRate", script, StringComparison.Ordinal);
        Assert.Contains("breadthAdjustedPriceReactionRate", script, StringComparison.Ordinal);
        Assert.Contains("價格反應 80%、族群廣度最多修正 20%", script, StringComparison.Ordinal);
        Assert.Contains("function topicBubbleBreadthClass", script, StringComparison.Ordinal);
        Assert.Contains("data-topic-id", script, StringComparison.Ordinal);
        Assert.Contains("toggleTopicHeatMembers(row.topicId)", script, StringComparison.Ordinal);
        Assert.Contains(".topic-heat-bubble-card", styles, StringComparison.Ordinal);
        Assert.Contains(".topic-heat-bubble-chart", styles, StringComparison.Ordinal);
        Assert.Contains(".topic-heat-bubble-broad", styles, StringComparison.Ordinal);
        Assert.Contains(".topic-heat-bubble-narrow", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 檢視權限只顯示簡短表頭泡泡且族群排行名次變化緊跟名次()
    {
        var hint = ReadAsset("hint.js");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("const viewerAccess", hint, StringComparison.Ordinal);
        Assert.Contains("const header = event.target.closest('th')", hint, StringComparison.Ordinal);
        Assert.Contains("return header?.matches(SELECTOR) ? header : null", hint, StringComparison.Ordinal);
        Assert.Contains("function tableHeaderHint(key, fallback)", script, StringComparison.Ordinal);
        Assert.Contains("cell.dataset.hint = tableHeaderHint(column.key, rankingColumnHint(column))", script, StringComparison.Ordinal);

        Assert.Contains("function isMonitorAccess()", hint, StringComparison.Ordinal);
        Assert.Contains("if (isMonitorAccess()) {\n            return null;\n        }", hint.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("document.addEventListener('site-access-changed'", hint, StringComparison.Ordinal);
        Assert.Contains("function restoreNativeTitles()", hint, StringComparison.Ordinal);
        Assert.Contains("document.body?.classList.toggle('monitor-access', SITE_ACCESS === 'monitor')", script, StringComparison.Ordinal);
        Assert.Contains(".monitor-access .filter-label[data-hint]", styles, StringComparison.Ordinal);

        var topicStart = script.IndexOf("function renderTopicHeat", StringComparison.Ordinal);
        var topicEnd = script.IndexOf("function makeTopicRowButton", topicStart, StringComparison.Ordinal);
        var topicHeat = script[topicStart..topicEnd];
        var rankHeader = topicHeat.IndexOf("rank.className", StringComparison.Ordinal);
        var rankChangeHeader = topicHeat.IndexOf("rankChange.className", StringComparison.Ordinal);
        var topicHeader = topicHeat.IndexOf("name.className", StringComparison.Ordinal);

        Assert.True(rankHeader >= 0 && rankHeader < rankChangeHeader && rankChangeHeader < topicHeader);
        Assert.Contains("changeCell.className = 'numeric col-rank-change '", topicHeat, StringComparison.Ordinal);
        Assert.Contains(".topic-heat-table th.col-topic-name", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 切換主頁籤會還原各頁最後使用的期間與排序()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("viewPreferences", script, StringComparison.Ordinal);
        Assert.Contains("rememberViewPreferences", script, StringComparison.Ordinal);
        Assert.Contains("restoreViewPreferences", script, StringComparison.Ordinal);
        Assert.DoesNotContain("changes.period ??= DEFAULT_PERIOD[changes.view]", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 筆記主頁籤固定排在所有工作區頁籤最後()
    {
        var script = ReadAsset("site.js");
        var assets = script.IndexOf("{ key: 'assets'", StringComparison.Ordinal);
        var notes = script.IndexOf("{ key: 'notes'", StringComparison.Ordinal);

        Assert.True(assets >= 0 && notes >= 0 && assets < notes);
    }

    [Fact]
    public void 自訂頁可複選交易限制並搜尋且不顯示外部營收年月()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");

        Assert.DoesNotContain("id=\"custom-revenue-month\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"custom-status-options\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"custom-search\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("customRevenueMonth", script, StringComparison.Ordinal);
        Assert.Contains("customStatusFilters", script, StringComparison.Ordinal);
        Assert.Contains("input.type = 'checkbox'", script, StringComparison.Ordinal);
        Assert.Contains("customStatusMatches", script, StringComparison.Ordinal);
        Assert.Contains("customSearchMatches", script, StringComparison.Ordinal);
        Assert.DoesNotContain("loadRevenueHistoryIndex", script, StringComparison.Ordinal);
        Assert.Contains("jumpToCustomSearchResult", script, StringComparison.Ordinal);
        Assert.Contains("customSearchDraft", script, StringComparison.Ordinal);
        Assert.Contains("submit.type = 'submit'", script, StringComparison.Ordinal);
        Assert.Contains("event.preventDefault()", script, StringComparison.Ordinal);
        // 2026-12-11 使用者要求改成和其他條件一致的按鈕列；三種限制仍可複選。
        Assert.Contains("處置股、全額交割與停止交易可複選", script, StringComparison.Ordinal);
        Assert.Contains("button.id = `custom-status-${key}`", script, StringComparison.Ordinal);
        Assert.DoesNotContain("status-filter-row", script, StringComparison.Ordinal);
        Assert.DoesNotContain("status-filter-guide", script, StringComparison.Ordinal);
        Assert.DoesNotContain("營收月份", script, StringComparison.Ordinal);

        var start = script.IndexOf("const CUSTOM_COLUMNS", StringComparison.Ordinal);
        var end = script.IndexOf("const ETF_COLUMNS", start, StringComparison.Ordinal);
        var customColumns = script[start..end];
        Assert.Contains("title: '漲跌幅'", customColumns, StringComparison.Ordinal);
        Assert.Contains("cell: toStockPriceChangeCell", customColumns, StringComparison.Ordinal);
        Assert.DoesNotContain("row.yearToDatePriceChange", customColumns, StringComparison.Ordinal);
    }

    // 資產管理頁只在最高權限登入後出現；持倉檢視者只能看到 Frank 的唯讀模板，
    // 不能透過 view 參數繞過權限或取得管理操作。
    // D+ AI 只做短期私有暫存，且每個結果仍要經人工差異確認。
    [Fact]
    public void 資產頁只在最高權限出現且不保存原始截圖()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("let ASSET_DASHBOARD_ENABLED = SITE_ACCESS === 'admin';", script, StringComparison.Ordinal);
        Assert.Contains("let ASSET_HOLDINGS_VIEW_ENABLED = SITE_ACCESS === 'holdings';", script, StringComparison.Ordinal);
        Assert.Contains("const ACCESS_RANK = { viewer: 0, holdings: 1, monitor: 2, admin: 3 };", script, StringComparison.Ordinal);
        Assert.Contains("holdings@investment.local", script, StringComparison.Ordinal);
        Assert.Contains("function assetHoldingsViewerRows", script, StringComparison.Ordinal);
        Assert.Contains("function renderAssetHoldingsViewer", script, StringComparison.Ordinal);
        Assert.Contains("function applyEffectiveAccess()", script, StringComparison.Ordinal);
        Assert.Contains("const workspaceViews = ASSET_DASHBOARD_ENABLED", script, StringComparison.Ordinal);
        Assert.Contains("VIEWS.filter(view => view.key !== 'assets')", script, StringComparison.Ordinal);
        Assert.Contains("＋ 新增使用者", script, StringComparison.Ordinal);
        Assert.Contains("＋ 新增帳戶", script, StringComparison.Ordinal);
        Assert.Contains("input.type = 'file'", script, StringComparison.Ordinal);
        Assert.Contains("套用到持倉", script, StringComparison.Ordinal);
        Assert.Contains("D+ 採 AI-first", script, StringComparison.Ordinal);
        Assert.Contains("Supabase 私有空間", script, StringComparison.Ordinal);
        Assert.Contains("最長保存 60 分鐘", script, StringComparison.Ordinal);
        Assert.Contains("assetAiOcrReadiness(null, signal)", script, StringComparison.Ordinal);
        Assert.Contains("preflightFallbackReason", script, StringComparison.Ordinal);
        Assert.Contains("已回退 Tesseract", script, StringComparison.Ordinal);

        var viewerStart = script.IndexOf("function assetHoldingsViewerRows", StringComparison.Ordinal);
        var viewerEnd = script.IndexOf("function renderAssetsDashboard", viewerStart, StringComparison.Ordinal);
        var viewerRenderer = script[viewerStart..viewerEnd];
        Assert.DoesNotContain("assetButton(", viewerRenderer, StringComparison.Ordinal);
        Assert.DoesNotContain("assetRemove(", viewerRenderer, StringComparison.Ordinal);
        Assert.DoesNotContain("assetUpdate(", viewerRenderer, StringComparison.Ordinal);

        // 離開資產頁一定要 revoke，否則 blob 會一路留到重新整理。
        Assert.Contains("for (const screenshot of assetScreenshotDraft?.screenshots ?? [])", script, StringComparison.Ordinal);
        Assert.Contains("URL.revokeObjectURL(screenshot.previewUrl)", script, StringComparison.Ordinal);
        Assert.Contains("if (!assetsView) {\n        discardAssetScreenshotDraft();", NormalizeNewlines(script), StringComparison.Ordinal);

        Assert.Contains("id=\"assets-page\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"資產總覽\"", html, StringComparison.Ordinal);
        Assert.Contains(".assets-page", styles, StringComparison.Ordinal);
    }

    // 資產從 localStorage 搬到 Supabase 的驗收條件：主資料與每日總值快照都要讀寫，
    // 而且不能再有任何一條路徑把使用者或帳戶留在瀏覽器裡。
    [Fact]
    public void 資產讀寫Supabase四張表而不是瀏覽器儲存()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const ASSET_OWNERS_TABLE = 'asset_owners';", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_ACCOUNTS_TABLE = 'asset_accounts';", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_HOLDINGS_TABLE = 'asset_holdings';", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_CASH_FLOWS_TABLE = 'asset_cash_flows';", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_VALUE_SNAPSHOTS_TABLE = 'asset_value_snapshots';", script, StringComparison.Ordinal);
        Assert.Contains("fetchAllRows(\n            ASSET_OWNERS_TABLE", NormalizeNewlines(script), StringComparison.Ordinal);
        Assert.Contains("assetInsert(ASSET_OWNERS_TABLE", script, StringComparison.Ordinal);
        Assert.Contains("assetInsert(ASSET_ACCOUNTS_TABLE", script, StringComparison.Ordinal);
        Assert.Contains("/rest/v1/rpc/save_asset_holdings", script, StringComparison.Ordinal);
        Assert.DoesNotContain("assetInsert(ASSET_HOLDINGS_TABLE", script, StringComparison.Ordinal);
        Assert.Contains("assetUpdate(ASSET_ACCOUNTS_TABLE", script, StringComparison.Ordinal);
        Assert.DoesNotContain("assetRemove(ASSET_HOLDINGS_TABLE", script, StringComparison.Ordinal);
        Assert.Contains("assetInsert(ASSET_CASH_FLOWS_TABLE", script, StringComparison.Ordinal);
        Assert.Contains("assetRemove(ASSET_CASH_FLOWS_TABLE", script, StringComparison.Ordinal);
        Assert.Contains("fetchAuthenticatedAllRows(\n            ASSET_VALUE_SNAPSHOTS_TABLE", NormalizeNewlines(script), StringComparison.Ordinal);
        Assert.Contains("function assetCashFlowNet", script, StringComparison.Ordinal);
        Assert.Contains("刪除全部持倉", script, StringComparison.Ordinal);

        // 瀏覽器儲存只留給鎖定股號與檢視偏好，資產一個字都不能碰。
        Assert.DoesNotContain("assetPrototypeData", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ASSET_PREVIEW_STORAGE_KEY", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ASSET_PREVIEW_ACCOUNTS", script, StringComparison.Ordinal);
    }

    // 帳戶層不存加總欄位（見 db/019_assets.sql 檔頭）：市值與未實現只能從持倉算，
    // 否則截圖更新了持倉、帳戶那份卻沒跟著改，兩個數字就對不起來。
    [Fact]
    public void 資產頁的帳戶金額一律由持倉加總而不是另存一份()
    {
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "019_assets.sql"));
        var script = ReadAsset("site.js");

        Assert.Contains("references asset_accounts (id) on delete cascade", migration, StringComparison.Ordinal);
        Assert.Contains("references asset_owners (id) on delete cascade", migration, StringComparison.Ordinal);
        var accountsStart = migration.IndexOf("create table if not exists asset_accounts", StringComparison.Ordinal);
        var accountsTable = migration[accountsStart..migration.IndexOf(");", accountsStart, StringComparison.Ordinal)];
        Assert.DoesNotContain("market_value", accountsTable, StringComparison.Ordinal);
        Assert.DoesNotContain("unrealized", accountsTable, StringComparison.Ordinal);

        Assert.Contains("const cost = assetSumComplete(holdings, holding => holding.cost);", script, StringComparison.Ordinal);
        Assert.Contains("const marketValue = assetSumComplete(holdings, holding => holding.marketValue);", script, StringComparison.Ordinal);
        Assert.Contains("const completeMarketValue = assetSumComplete(holdings, holding => holding.marketValue);", script, StringComparison.Ordinal);
        Assert.Contains("const totalValue = holdings.length === 0", script, StringComparison.Ordinal);
        Assert.Contains("marketValue === null ? null : marketValue + account.cash", script, StringComparison.Ordinal);
        Assert.Contains("const fundingCost = assetCashFlowAvailable ? assetCashFlowNet(cashFlows) : null;", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 資產出入金以明細計算入金成本且未套用migration時不阻擋頁面()
    {
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "030_asset_cash_flows.sql"));
        var unboundedAmountMigration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "032_asset_cash_flows_unbounded_amount.sql"));
        var script = ReadAsset("site.js");

        Assert.Contains("create table if not exists asset_cash_flows", migration, StringComparison.Ordinal);
        Assert.Contains("direction in ('deposit', 'withdrawal')", migration, StringComparison.Ordinal);
        Assert.Contains("references asset_accounts (id) on delete cascade", migration, StringComparison.Ordinal);
        Assert.Contains("create policy \"public read\"", migration, StringComparison.Ordinal);
        Assert.Contains("create policy \"public insert\"", migration, StringComparison.Ordinal);
        Assert.Contains("create policy \"public update\"", migration, StringComparison.Ordinal);
        Assert.Contains("create policy \"public delete\"", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("create policy \"public write\"", migration, StringComparison.Ordinal);
        Assert.Contains("cashFlows === null ? null : cashFlows.map", script, StringComparison.Ordinal);
        Assert.Contains("assetCashFlowAvailable = data.cashFlows !== null", script, StringComparison.Ordinal);
        Assert.Contains("入金成本＝入金－出金", script, StringComparison.Ordinal);
        Assert.Contains("入金成本（出入金淨額", script, StringComparison.Ordinal);
        Assert.Contains("出入金明細尚未啟用", script, StringComparison.Ordinal);
        Assert.Contains("alter column amount type numeric", unboundedAmountMigration, StringComparison.Ordinal);
        Assert.DoesNotContain("numeric(18, 2)", unboundedAmountMigration, StringComparison.Ordinal);
        Assert.Contains("function assetGroupedAmountText", script, StringComparison.Ordinal);
        Assert.Contains("function assetAmountField", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 資產持倉可批次編輯依代號或漲跌幅排序並以行情著色()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("編輯全部持倉", script, StringComparison.Ordinal);
        Assert.Contains("function makeAssetHoldingBatchEditor", script, StringComparison.Ordinal);
        Assert.Contains("function wireAssetTickerName", script, StringComparison.Ordinal);
        Assert.Contains("function assetHoldingSortHeader", script, StringComparison.Ordinal);
        Assert.Contains("assetHoldingSortHeader('代號', 'ticker')", script, StringComparison.Ordinal);
        Assert.Contains("function assetHoldingPriceChangeText", script, StringComparison.Ordinal);
        Assert.Contains("stockNameChangeClass(holding.priceChange)", script, StringComparison.Ordinal);
        Assert.Contains("const quoteSession = quote?.session ?? '盤後';", script, StringComparison.Ordinal);
        Assert.Contains("session: '盤中'", script, StringComparison.Ordinal);

        // 資產頁的台股報價和自訂頁同一份資料：盤中是 CDN 快照、盤後是 quotes-latest.json，
        // 不再自己查資料庫、也不再用「純數字代號」的篩選（00631L 這類會被濾掉）。
        Assert.Contains("function chooseAssetTwQuote", script, StringComparison.Ordinal);
        Assert.Contains("data/quotes-latest.json", script, StringComparison.Ordinal);
        Assert.DoesNotContain("fetchAssetIntradayQuotes", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/^\\d{4,6}$/.test(ticker)))];", script, StringComparison.Ordinal);
        Assert.Contains("const orderById = new Map(assetHoldingSortOrders(finalRows)", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_EDITABLE_HOLDING_FIELDS = ['ticker', 'quantity', 'cost'];", script, StringComparison.Ordinal);
        Assert.Contains("市值 = 庫存數量 × 最新盤中價／收盤價", script, StringComparison.Ordinal);
        Assert.Contains("market_value: null", script, StringComparison.Ordinal);
        Assert.Contains("unrealized: null", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// 筆記 #49：一開始只有「代號」「漲跌幅」能排序，其餘 6 欄一律 fallback 成按代號排。
    /// 這裡釘住其餘 6 個標題也換成可排序的表頭，且排序函式認得每一個 key，
    /// 不能悄悄退回只認 priceChange 的舊行為。
    /// </summary>
    [Fact]
    public void 資產持倉表頭全部六個欄位皆可排序且缺值沉底()
    {
        var script = ReadAsset("site.js");

        Assert.Contains(
            "const ASSET_HOLDING_SORT_NUMERIC_KEYS = new Set(['priceChange', 'quantity', 'cost', 'marketValue', 'unrealized']);",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "const ASSET_HOLDING_SORT_TEXT_KEYS = new Set(['name', 'source']);",
            script,
            StringComparison.Ordinal);
        Assert.Contains("if (ASSET_HOLDING_SORT_NUMERIC_KEYS.has(key)) {", script, StringComparison.Ordinal);
        Assert.Contains("} else if (ASSET_HOLDING_SORT_TEXT_KEYS.has(key)) {", script, StringComparison.Ordinal);
        Assert.Contains(
            "const ASSET_HOLDING_SORTABLE_HEADERS = [\n"
            + "    ['名稱', 'name'],\n"
            + "    ['漲跌幅', 'priceChange'],\n"
            + "    ['股數', 'quantity'],\n"
            + "    ['成本', 'cost'],\n"
            + "    ['市值', 'marketValue'],\n"
            + "    ['未實現損益', 'unrealized'],\n"
            + "    ['來源', 'source']\n"
            + "];",
            script.Replace("\r\n", "\n", StringComparison.Ordinal),
            StringComparison.Ordinal);
        Assert.Contains(
            "...ASSET_HOLDING_SORTABLE_HEADERS.map(([title, key]) => assetHoldingSortHeader(title, key)),",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain("button.title = key === 'priceChange'", script, StringComparison.Ordinal);
        Assert.Contains("assetCurrency(Math.abs(amount), currency)", script, StringComparison.Ordinal);
        Assert.Contains("`${amountText}（${assetTrendPercentText(percent)}）`", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 資產變化折線保存每日快照且舊行情View使用呼叫者權限()
    {
        var root = FindRepositoryRoot();
        var snapshots = File.ReadAllText(Path.Combine(root, "db", "035_asset_value_snapshots.sql"));
        var viewSecurity = File.ReadAllText(Path.Combine(root, "db", "034_daily_quotes_view_security.sql"));
        var script = ReadAsset("site.js");

        Assert.Contains("create table if not exists asset_value_snapshots", snapshots, StringComparison.Ordinal);
        Assert.Contains("primary key (owner_id, snapshot_date)", snapshots, StringComparison.Ordinal);
        Assert.Contains("alter table asset_value_snapshots enable row level security", snapshots, StringComparison.Ordinal);
        Assert.Contains("create policy \"public insert\"", snapshots, StringComparison.Ordinal);
        Assert.Contains("create policy \"public update\"", snapshots, StringComparison.Ordinal);
        Assert.Contains("with (security_invoker = true)", viewSecurity, StringComparison.Ordinal);
        Assert.Contains("daily_quotes_by_security_date", viewSecurity, StringComparison.Ordinal);
        Assert.Contains("function makeAssetValueTrend", script, StringComparison.Ordinal);
        var cutover = File.ReadAllText(Path.Combine(root, "db", "083_asset_snapshot_authenticated_only.sql"));
        Assert.Contains("revoke all on public.asset_account_value_snapshots, public.asset_value_snapshots from public, anon", cutover);
        Assert.Contains("fetchAuthenticatedAllRows(\n            ASSET_ACCOUNT_VALUE_SNAPSHOTS_TABLE", NormalizeNewlines(script));
        Assert.DoesNotContain("?on_conflict=owner_id,snapshot_date", script, StringComparison.Ordinal);
        Assert.Contains("makeAssetValueTrend(owner, summary)", script, StringComparison.Ordinal);
    }

    // 大標題不再叫「資產 Dashboard（瀏覽器樣板）」，整個靜態站也不該再有樣板字眼。
    [Fact]
    public void 資產頁不再自稱樣板()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("assets: '資產總覽'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("樣板", script, StringComparison.Ordinal);
        Assert.DoesNotContain("樣板", html, StringComparison.Ordinal);
        Assert.DoesNotContain("樣板", styles, StringComparison.Ordinal);
    }

    private static string NormalizeNewlines(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void 指數摘要同時顯示日與今年漲跌幅且支援舊盤中欄位()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("twseYearToDateChangePercent", script, StringComparison.Ordinal);
        Assert.Contains("tpexYearToDateChangePercent", script, StringComparison.Ordinal);
        Assert.Contains("marketIndexYearStarts", script, StringComparison.Ordinal);
        Assert.Contains("['今年', yearToDatePercent, 'metric-secondary']", script, StringComparison.Ordinal);
        Assert.DoesNotContain("['年初', yearToDatePercent, 'metric-secondary']", script, StringComparison.Ordinal);
        Assert.Contains("INTRADAY_SUMMARY_LEGACY", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 指數今年漲跌幅缺欄位時以年初基準補算()
    {
        var script = ReadAsset("site.js");

        Assert.Contains(
            "function resolveMarketIndexYearToDatePercent(index, market, date)",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "marketIndexYearStarts.get(String(year))",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "resolveMarketIndexYearToDatePercent(",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "displayView === 'intraday' ? current.tradeDate : closeDate",
            script,
            StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中休市日對照日必須嚴格早於盤中快照交易日()
    {
        var script = ReadAsset("site.js");

        Assert.Contains(
            "const referenceDate = dates.filter(date => date < summary.trade_date).at(-1)",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "`${selection.period}-${referenceDate}`",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "fetchPeriod(`${state.period}-${dates[dates.length - 1]}`)",
            script,
            StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中逐列查詢不重複拿全市場共用欄位()
    {
        // intraday_latest 把交易日、指數與市場熱絡指標複製在每一列上，程式卻只讀第一列。
        // 兩者一起抓等於把 24 個欄位複製 1,973 份：實測未壓縮 2.1 MB，其中 1.76 MB 是重複的，
        // 手機解析這份 JSON 就是盤中頁「卡很久才跳出內容」的主因之一。
        var script = ReadAsset("site.js");

        Assert.Contains(
            "const INTRADAY_ROW_SELECT = 'symbol,name,market,price,turnover,change_percent,open_price,high_price,low_price';",
            script,
            StringComparison.Ordinal);
        Assert.Contains("async function fetchIntradaySummary()", script, StringComparison.Ordinal);
        Assert.Contains("&order=turnover.desc&limit=1", script, StringComparison.Ordinal);

        // 逐列查詢不可以再帶市場層級的欄位。
        var rowSelectStart = script.IndexOf("const INTRADAY_ROW_SELECT", StringComparison.Ordinal);
        var rowSelect = script[rowSelectStart..script.IndexOf('\n', rowSelectStart)];
        Assert.DoesNotContain("market_heat", rowSelect, StringComparison.Ordinal);
        Assert.DoesNotContain("twse_index", rowSelect, StringComparison.Ordinal);
        Assert.DoesNotContain("captured_at", rowSelect, StringComparison.Ordinal);
    }

    [Fact]
    public void 切回盤中頁沿用上一輪資料不重新清空畫面()
    {
        // 以前每次切到盤中都無條件重抓，畫面先被 showNotice 藏起來再等網路來回。
        // 存的是原始資料而不是畫好的結果，市場篩選與排序模式才不會被凍住。
        var script = ReadAsset("site.js");

        Assert.Contains("let intradayRaw = null;", script, StringComparison.Ordinal);
        Assert.Contains("let intradayRawLoadedAt = 0;", script, StringComparison.Ordinal);
        Assert.Contains(
            "const fresh = !force\n        && intradayRaw !== null\n        && Date.now() - intradayRawLoadedAt < intradayRefreshMs;",
            script.Replace("\r\n", "\n", StringComparison.Ordinal),
            StringComparison.Ordinal);

        // 使用者親手按「檢查更新」時要跳過新鮮度判斷。
        Assert.Contains("await loadIntraday(true, true);", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 月營收不跟著盤中每輪重抓()
    {
        // 兩千檔月營收未壓縮將近 300 KB、要兩趟分頁，但它是每月申報的東西，
        // 沒有理由跟兩分鐘一輪的報價綁在同一條關鍵路徑上。
        var script = ReadAsset("site.js");

        Assert.Contains("const REVENUE_REFRESH_MS = 15 * 60_000;", script, StringComparison.Ordinal);
        Assert.Contains("async function loadRevenue(force = false)", script, StringComparison.Ordinal);
        Assert.Contains("await refreshRevenueForCurrentView(true);", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 檢視權限只開放族群熱度排行樣板()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const URL_ACCESS", script, StringComparison.Ordinal);
        Assert.Contains("let SITE_ACCESS = URL_ACCESS", script, StringComparison.Ordinal);
        Assert.Contains("const URL_ACCESS = ACCESS_PREVIEW_QUERY ?? 'viewer';", script, StringComparison.Ordinal);
        Assert.Contains(
            "TOPIC_TABS.filter(tab => tab.key === 'heat')",
            script,
            StringComparison.Ordinal);
        Assert.Contains("const availableTopicTabs = () =>", script, StringComparison.Ordinal);
        Assert.Contains("SITE_ACCESS === 'admin'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中排行榜在名稱後顯示族群欄()
    {
        var script = ReadAsset("site.js");
        var start = script.IndexOf("const INTRADAY_COLUMNS", StringComparison.Ordinal);
        var end = script.IndexOf("const CUSTOM_COLUMNS", start, StringComparison.Ordinal);
        var intradayColumns = script[start..end];

        Assert.Contains("{ key: 'name', title: '名稱'", intradayColumns, StringComparison.Ordinal);
        Assert.Contains("{ key: 'topic', title: '族群'", intradayColumns, StringComparison.Ordinal);
        Assert.Contains("TOPIC_COLUMN_HINT", intradayColumns, StringComparison.Ordinal);
        Assert.Contains("topic: attributionOf(row.ticker)", intradayColumns, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中盤後指數獨立放在說明列下方的第二列()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css").Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("summary-explanation-row", script, StringComparison.Ordinal);
        Assert.Contains("summary-index-row", script, StringComparison.Ordinal);
        Assert.Contains(".summary {\n    display: flex;\n    flex-direction: column;", styles, StringComparison.Ordinal);
        Assert.Contains(".summary-index-row {\n    padding-top: 8px;\n    border-top: 1px solid var(--border);", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 熱絡表比例尺三段定位且指數日與今年上下分層()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css").Replace("\r\n", "\n", StringComparison.Ordinal);

        foreach (var className in new[]
                 {
                     "market-heat-scale-cold",
                     "market-heat-scale-neutral",
                     "market-heat-scale-hot",
                     "market-heat-index-daily",
                     "market-heat-index-year"
                 })
        {
            Assert.Contains(className, script, StringComparison.Ordinal);
        }

        Assert.Contains(".market-heat-scale {\n    display: grid;", styles, StringComparison.Ordinal);
        Assert.Contains("grid-template-columns: repeat(3, minmax(0, 1fr));", styles, StringComparison.Ordinal);
        Assert.Contains(".market-heat-index-changes {\n    display: flex;\n    align-items: center;\n    flex-direction: column;", styles, StringComparison.Ordinal);
        Assert.Contains(".market-heat-index-daily {\n    font-size: 16px;", styles, StringComparison.Ordinal);
        Assert.Contains(".market-heat-index-year {\n    font-size: 14px;", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 熱絡表的指數日漲跌幅同時顯示點數()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("function calculateIndexPointChange(value, changePercent)", script, StringComparison.Ordinal);
        Assert.Contains("function toSignedIndexPointText(value)", script, StringComparison.Ordinal);
        Assert.Contains("calculateIndexPointChange(value, daily)", script, StringComparison.Ordinal);
        Assert.Contains("`（${toSignedIndexPointText(dailyPoints)}）`", script, StringComparison.Ordinal);
        Assert.Contains("calculateIndexPointChange(value, yearToDate)", script, StringComparison.Ordinal);
        Assert.Contains("`（${toSignedIndexPointText(yearToDatePoints)}）`", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 市場熱絡歷史在畫面上由最近交易日往前顯示()
    {
        var script = ReadAsset("site.js");

        // C# 與匯出檔仍保存由舊到新的時間序，避免改掉可追溯資料；只有呈現層反轉。
        Assert.Contains(
            "for (const day of [...(heat.previousDays ?? [])].reverse())",
            script,
            StringComparison.Ordinal);
    }

    [Fact]
    public void 熱絡卡片提供就地走勢分析並讀取近三個月交易日()
    {
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css").Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("marketHeatHistory = manifest.marketHeatHistory ?? [];", script, StringComparison.Ordinal);
        Assert.Contains("market-heat-analysis-toggle", script, StringComparison.Ordinal);
        Assert.Contains("renderMarketHeatAnalysis", script, StringComparison.Ordinal);
        Assert.Contains("熱絡與大盤走勢疊圖", script, StringComparison.Ordinal);
        Assert.Contains("marketHeatPercentLine(points, point => point.score, 10)", script, StringComparison.Ordinal);
        Assert.Contains("marketHeatRangePercentLine(points, point => point.volumeRatio)", script, StringComparison.Ordinal);
        Assert.Contains("marketHeatPriceLines", script, StringComparison.Ordinal);
        Assert.Contains("marketHeatTurnoverLines", script, StringComparison.Ordinal);
        Assert.Contains("renderMarketHeatAnalysis(heat, index, current?.marketTurnovers)", script, StringComparison.Ordinal);
        Assert.Contains("assetTrendPeriodStartDate(endDate, '3M')", script, StringComparison.Ordinal);
        Assert.Contains("近 3 個月交易日", script, StringComparison.Ordinal);
        Assert.Contains("function marketHeatIndexKLineBars", script, StringComparison.Ordinal);
        Assert.Contains("indexKLinePriceRange(bars)", script, StringComparison.Ordinal);
        Assert.Contains("marketHeatRangePercentLine", script, StringComparison.Ordinal);
        Assert.DoesNotContain("marketHeatPercentLine(points, point => point.twseIndex)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("marketHeatPercentLine(points, point => point.tpexIndex)", script, StringComparison.Ordinal);
        Assert.Contains("marketHeatRangePercentLine(points, point => point.twseTurnover)", script, StringComparison.Ordinal);
        Assert.Contains("marketHeatRangePercentLine(points, point => point.tpexTurnover)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("marketHeatPercentLine(points, point => point.volumeRatio)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("marketHeatPercentLine(points, point => point.twseTurnover)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("marketHeatPercentLine(points, point => point.tpexTurnover)", script, StringComparison.Ordinal);
        Assert.Contains("domain: [0, 100]", script, StringComparison.Ordinal);
        Assert.Contains("指數依三個月 K 線縱軸高低點換算", script, StringComparison.Ordinal);
        Assert.Contains("量能與成交額各自依三個月最低／最高值換算", script, StringComparison.Ordinal);
        Assert.Contains("void loadIndexKLineData().then(() =>", script, StringComparison.Ordinal);
        Assert.DoesNotContain("marketHeatBaselinePercent", script, StringComparison.Ordinal);
        Assert.DoesNotContain("marketHeatOverlayDomain", script, StringComparison.Ordinal);
        foreach (var label in new[]
                 {
                     "市場熱絡分數",
                     "加權指數",
                     "上櫃指數",
                     "市場量能",
                     "加權成交額",
                     "上櫃成交額"
                 })
        {
            Assert.Contains(label, script, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("六層市場熱絡疊圖", script, StringComparison.Ordinal);
        Assert.DoesNotContain("加權指數成交量", script, StringComparison.Ordinal);
        Assert.DoesNotContain("櫃買指數成交量", script, StringComparison.Ordinal);
        Assert.DoesNotContain("加權指數與上市成交額", script, StringComparison.Ordinal);
        Assert.DoesNotContain("櫃買指數與上櫃成交額", script, StringComparison.Ordinal);
        Assert.DoesNotContain("兩個市場指數對照圖", script, StringComparison.Ordinal);
        Assert.Contains(".market-heat-analysis {\n    grid-column: 1 / -1;", styles, StringComparison.Ordinal);
        Assert.Contains(".market-heat-analysis-grid", styles, StringComparison.Ordinal);
        Assert.Contains(".market-heat-chart-line--twse-price", styles, StringComparison.Ordinal);
        Assert.Contains(".market-heat-chart-line--twse-turnover", styles, StringComparison.Ordinal);
        Assert.Contains(".market-heat-chart-line--tpex-turnover", styles, StringComparison.Ordinal);
        Assert.Contains("background: #b45309;", styles, StringComparison.Ordinal);
        Assert.Contains("stroke-width: 1.5;", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 族群熱度提供盤中觀察期並使用同一個兩分鐘刷新時鐘()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const INTRADAY_TOPIC_PERIOD = 'intraday'", script, StringComparison.Ordinal);
        Assert.Contains("const INTRADAY_TOPIC_HEAT_VIEW = 'intraday_topic_heat_latest'", script, StringComparison.Ordinal);
        Assert.Contains("text: '盤中'", script, StringComparison.Ordinal);
        Assert.Contains("async function loadIntradayTopicHeat()", script, StringComparison.Ordinal);
        Assert.Contains("lastIntradayLoadedAt = Date.now()", script, StringComparison.Ordinal);
        Assert.Contains("void loadIntradayTopicHeat().then(() =>", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 營收增減儲存格開啟四乘四比例的浮動彈窗()
    {
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css").Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("id=\"revenue-popover\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"revenue-backdrop\"", html, StringComparison.Ordinal);
        Assert.Contains("role=\"dialog\"", html, StringComparison.Ordinal);
        Assert.Contains("const REVENUE_HISTORY_TABLE = 'revenue_history'", script, StringComparison.Ordinal);

        // 每月營收歷史一律走分頁查詢。直接打一支的話 PostgREST 超過 1000 列會安靜地截掉。
        Assert.Contains(
            "fetchAllRows(\n                REVENUE_HISTORY_TABLE,\n                'month,revenue,mom,yoy',",
            script.Replace("\r\n", "\n", StringComparison.Ordinal),
            StringComparison.Ordinal);
        Assert.Contains("toggleRevenueDetails", script, StringComparison.Ordinal);
        Assert.Contains("renderRevenueChartSvg", script, StringComparison.Ordinal);
        Assert.Contains("slice(-5)", script, StringComparison.Ordinal);
        Assert.Contains("local-revenue-preview", script, StringComparison.Ordinal);
        Assert.Contains("window.location.hostname", script, StringComparison.Ordinal);
        Assert.Contains("buildLocalRevenuePreview", script, StringComparison.Ordinal);
        Assert.Contains(".revenue-popover", styles, StringComparison.Ordinal);
        Assert.Contains("grid-template-rows: 3fr 2fr", styles, StringComparison.Ordinal);
        Assert.DoesNotContain("renderRevenueRow", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 異常鈴鐺直接讀資料庫而不是讀快照裡的欄位()
    {
        // 這件事是整個鈴鐺存在的理由：最該通知的情況就是「靜態網站沒發佈成功」，
        // 那時候線上的 manifest 還是舊的，任何寫進快照裡的訊息都送不出去。
        var html = ReadAsset("index.html");
        var script = ReadAsset("site.js");
        var styles = ReadAsset("site.css");

        Assert.Contains("id=\"alert-bell\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"alert-panel\"", html, StringComparison.Ordinal);
        Assert.Contains("/rest/v1/site_alerts", script, StringComparison.Ordinal);
        Assert.DoesNotContain("manifest.alerts", script, StringComparison.Ordinal);
        Assert.Contains(".alert-panel", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void 異常訊息裡的連結只認自家Actions網址()
    {
        // detail 來自資料庫。無條件做成 <a href> 的話，那張表的任何一列
        // 都能在頁面上放出任意連結；其餘一律當純文字塞進 textContent。
        var script = ReadAsset("site.js");

        Assert.Contains("alert.detail.startsWith('https://github.com/')", script, StringComparison.Ordinal);
        Assert.Contains("detail.textContent = alert.detail;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("panel.innerHTML =", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中刷新用牆上時鐘判斷而不是靠計時器沒被凍住()
    {
        // 手機把分頁凍住時 setInterval 整個停擺，解凍後是「接著跑」不是「補跑」，
        // 畫面可以停在好幾分鐘前的數字而完全看不出來。
        var script = ReadAsset("site.js");

        Assert.Contains("function intradayIsStale()", script, StringComparison.Ordinal);
        Assert.Contains("Date.now() - lastIntradayLoadedAt >= intradayRefreshMs", script, StringComparison.Ordinal);
        Assert.Contains("'visibilitychange', 'focus', 'pageshow', 'online'", script, StringComparison.Ordinal);
        Assert.Contains("function intradayAgeText()", script, StringComparison.Ordinal);
        Assert.DoesNotContain("setInterval(", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// 辨識程式與繁中字庫都得跟著組件內嵌出去，靜態站才自己夠用。
    /// 少了任何一個，資產頁按下上傳之後只會停在「載入辨識引擎」。
    /// </summary>
    [Fact]
    public void 截圖辨識需要的檔案都會跟著靜態站匯出()
    {
        var assembly = typeof(StaticSiteExporter).Assembly;
        var resources = assembly.GetManifestResourceNames();

        foreach (var fileName in new[]
                 {
                     "tesseract.min.js",
                     "tesseract-worker.min.js",
                     "tesseract-core-simd-lstm.wasm.js",
                     "chi_tra.traineddata",
                     "eng.traineddata"
                 })
        {
            Assert.Contains($"Invest.Web.Infrastructure.StaticSite.Assets.{fileName}", resources);
        }
    }

    /// <summary>
    /// 這一頁對使用者的承諾是「截圖只在瀏覽器裡辨識，不會上傳」。辨識程式一旦改成
    /// 從 CDN 即時拉，那句話就降級成「相信那個 CDN」——截圖正是這頁最敏感的東西。
    /// </summary>
    [Fact]
    public void 截圖辨識一律用站內自己的檔案不連外部CDN()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("assetSiteUrl('tesseract.min.js')", script, StringComparison.Ordinal);
        Assert.Contains("workerPath: assetSiteUrl('tesseract-worker.min.js')", script, StringComparison.Ordinal);
        Assert.Contains("corePath: assetSiteUrl('tesseract-core-simd-lstm.wasm.js')", script, StringComparison.Ordinal);
        Assert.Contains("langPath: assetSiteUrl('.')", script, StringComparison.Ordinal);
        Assert.DoesNotContain("cdn.jsdelivr.net", script, StringComparison.Ordinal);
        Assert.DoesNotContain("unpkg.com", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// 「成本價／均價」是每股單價，資料庫的 cost 是總投入成本。直接抄過去，
    /// 帳戶的投入成本會變成幾百塊，而且比對不出來——所以要乘上股數。
    /// </summary>
    [Fact]
    public void 截圖辨識把每股單價乘上股數才當成本與市值()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const ASSET_OCR_UNIT_PRICES = { costPrice: 'cost', marketPrice: 'marketValue' };", script, StringComparison.Ordinal);
        Assert.Contains("draft[total] = Math.round(unitPrice * quantity * 100) / 100;", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 截圖辨識會共用預熱Worker並限制每張十秒()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const ASSET_OCR_TIMEOUT_MS = 10_000;", script, StringComparison.Ordinal);
        Assert.Contains("function warmAssetOcrWorker()", script, StringComparison.Ordinal);
        Assert.Contains("function getAssetOcrWorker()", script, StringComparison.Ordinal);
        Assert.Matches(@"assetOcrDeadline\(\s*worker\.recognize\(canvas, \{\}, \{ blocks: true \}\), remainingForRecognition\)", script);
        Assert.Contains("worker.recognize(crop, {}, { blocks: true }), remaining()", script, StringComparison.Ordinal);
        Assert.Contains("await resetAssetOcrWorker();", script, StringComparison.Ordinal);
        Assert.Contains("assetOcrWorker === null", script, StringComparison.Ordinal);
        Assert.Contains("重新準備 Tesseract 備援", script, StringComparison.Ordinal);
        Assert.Contains("每張最多 10 秒", script, StringComparison.Ordinal);
    }

    [Fact]
    public void AI佇列回退只依事實性絕對時限不再用心跳新鮮度提早取消()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("async function assetAiOcrMarkFallback(jobId, fallbackReason)", script, StringComparison.Ordinal);
        Assert.Contains("async function assetAiOcrPrepareFallback(jobId, signal = null)", script, StringComparison.Ordinal);
        Assert.Contains("async function assetAiOcrFinalizeFallback(jobId)", script, StringComparison.Ordinal);
        Assert.Contains("assetAiOcrAcknowledge(jobId, 'cancel')", script, StringComparison.Ordinal);
        // 2026-09-12 修正：唯一觸發「放棄等待、改用 Tesseract」的條件是排隊工作自己的
        // ASSET_AI_OCR_TIMEOUT_MS 絕對時限（事實：真的等了 9 分鐘），不是用 Worker
        // 心跳新鮮度去猜「看起來像離線」；心跳判斷只留在上傳前的一次性 readiness 檢查。
        Assert.Contains("if (finalStatus === null) {", script, StringComparison.Ordinal);
        // 2026-10-26：時限只計前景時間、到期前再問一次（見 assetAiOcrPollUntilTerminal），原因改記 ai_timeout。
        Assert.Contains("await assetAiOcrMarkFallback(job.jobId, 'ai_timeout').catch(() => {});", script, StringComparison.Ordinal);
        Assert.Contains("assetAiOcrRequest('fallback'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("assetAiQueuedWorkerUnavailable", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ASSET_AI_OCR_QUEUE_GRACE_MS", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 強制取消辨識用世代編號避免與重整恢復流程競態()
    {
        var script = ReadAsset("site.js");

        // 2026-09-13 根因：discardAssetScreenshotDraft() 呼叫 renderAssetsDashboard()
        // 之後，畫面若剛好在帳戶頁，會在同一個呼叫堆疊裡觸發 resumeAssetAiJobs()；
        // 若這批工作的 jobId 這時還留在 localStorage（forgetAssetAiJob 原本要等
        // cancelAssetAiJobs 內部的伺服器回應才會執行），resumeAssetAiJobs 就會把剛取消
        // 的工作當成「還在排隊」，用同一個 accountId 建立一份新草稿——物件與 accountId
        // 比對兩者都完全看不出這是不同批次，導致取消後畫面又彈回「掃描中」，且下一批
        // 上傳可能被這個殘留批次的 AbortController 誤 abort（readiness 成功、之後零個
        // submit）。改用單調遞增的世代編號取代物件識別比對，且取消時同步（不等網路）
        // 把 jobId 從本機待處理清單移除。
        Assert.Contains("let assetScreenshotGeneration = 0;", script, StringComparison.Ordinal);
        Assert.Contains("assetScreenshotGeneration += 1;", script, StringComparison.Ordinal);
        Assert.Contains("const myGeneration = assetScreenshotGeneration;", script, StringComparison.Ordinal);
        Assert.Contains("const myGeneration = ++assetScreenshotGeneration;", script, StringComparison.Ordinal);
        Assert.Contains("assetScreenshotGeneration !== myGeneration", script, StringComparison.Ordinal);
        Assert.Contains("assetScreenshotGeneration === myGeneration", script, StringComparison.Ordinal);
        // 同步立刻移除，不能延後到 cancelAssetAiJobs 內部才做。
        Assert.Contains("for (const jobId of jobIds) {", script, StringComparison.Ordinal);
        // resumeAssetAiJobs 不該在已經有一份草稿時，又從 localStorage 生一份新的出來。
        Assert.Contains("loginTier !== 'admin' || supabase === null || assetScreenshotDraft !== null", script, StringComparison.Ordinal);
        Assert.DoesNotContain("assetScreenshotScanController === scanController", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 截圖辨識可選多張並支援英文券商欄位()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("const ASSET_OCR_MAX_FILES = 20;", script, StringComparison.Ordinal);
        Assert.Contains("input.multiple = true;", script, StringComparison.Ordinal);
        Assert.Contains("scanAssetScreenshots(files, view.id, view.holdings, view.market)", script, StringComparison.Ordinal);
        Assert.Contains("'SYMBOL'", script, StringComparison.Ordinal);
        Assert.Contains("'TOTAL COST'", script, StringComparison.Ordinal);
        Assert.Contains("'SHARES'", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_OCR_LANGUAGE = 'chi_tra+eng';", script, StringComparison.Ordinal);
        Assert.Contains("'昨日餘額'", script, StringComparison.Ordinal);
        Assert.Contains("const lines = data?.lines ?? (includeBlocks ? (data?.blocks ?? [])", script, StringComparison.Ordinal);
        Assert.Contains("assetOcrLines(data, true)", script, StringComparison.Ordinal);
        Assert.Contains("const nextText = words[index + 1]?.text", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrIsHoldingRow(draft)", script, StringComparison.Ordinal);
        Assert.Contains(".filter(assetOcrIsHoldingRow)", script, StringComparison.Ordinal);
        Assert.Contains("function buildAssetHoldingDiff", script, StringComparison.Ordinal);
        Assert.Contains("套用前差異", script, StringComparison.Ordinal);
        Assert.Contains("勾選要套用的項目", script, StringComparison.Ordinal);
        Assert.Contains("覆蓋、新增與移除均已自動勾選", script, StringComparison.Ordinal);
        Assert.Contains("取消更新持股", script, StringComparison.Ordinal);
        Assert.Contains("持股生效日期（${assetMarketDateLabel(view.market)}）", script, StringComparison.Ordinal);
        Assert.Contains("'市值（自動）'", script, StringComparison.Ordinal);
        Assert.Contains("'未實現損益（自動）'", script, StringComparison.Ordinal);
        Assert.Contains("function assetScreenshotConfirmedDiff", script, StringComparison.Ordinal);
        Assert.Contains("確認修改並更新差異", script, StringComparison.Ordinal);
        Assert.Contains("assetScreenshotDraft.diff = null;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("data-asset-ocr-confirmed", script, StringComparison.Ordinal);
        Assert.DoesNotContain("確定以這 ${rows.length} 列取代", script, StringComparison.Ordinal);
        Assert.DoesNotContain("?account_id=eq.${encodeURIComponent(accountId)}", script, StringComparison.Ordinal);
        Assert.Contains("mergeAssetOcrScreenshotRows", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 截圖身份補讀必須逐列對齊且美股代號需驗證股數列()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("function assetOcrIdentityCanvas(bitmap)", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_OCR_MAX_PIXELS = 4_000_000;", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_OCR_LEGACY_WHITE_MAX_PIXELS = 2_200_000;", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_OCR_WIDE_MAX_PIXELS = 1_500_000;", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_OCR_TALL_IDENTITY_MAX_PIXELS = 600_000;", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_OCR_TALL_TABLE_MAX_PIXELS = 2_500_000;", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrTallIdentityRowCanvas(bitmap, rowIndex, rowCount)", script, StringComparison.Ordinal);
        Assert.Contains("canvas.dataset.assetOcrTallTable = String(tallTable);", script, StringComparison.Ordinal);
        Assert.Contains("const tallTable = canvas.dataset.assetOcrTallTable === 'true';", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrUsefulBottom(bitmap, fallbackBottom)", script, StringComparison.Ordinal);
        Assert.Contains("canvas.dataset.assetOcrTrimmed", script, StringComparison.Ordinal);
        Assert.Contains("canvas.dataset.assetOcrLegacyWhite", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrLegacyWhiteIdentityCanvases(bitmap)", script, StringComparison.Ordinal);
        Assert.Contains("async function warmAssetOcrRecognition(worker)", script, StringComparison.Ordinal);
        Assert.Contains("await warmAssetOcrRecognition(worker);", script, StringComparison.Ordinal);
        Assert.Contains("tessedit_pageseg_mode: '6'", script, StringComparison.Ordinal);
        Assert.Contains("legacyWhite ? '7' : '11'", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrLegacyTaiwanHorizontalCandidates(data)", script, StringComparison.Ordinal);
        Assert.Contains("const previousTicker = header.allowEnglishTickers", script, StringComparison.Ordinal);
        Assert.Contains("assetOcrRowIdentityInText(lines[index - 2])", script, StringComparison.Ordinal);
        Assert.Contains("draft.ticker ||= ownTicker || nextTicker || previousTicker;", script, StringComparison.Ordinal);
        Assert.Contains("'日餘額'", script, StringComparison.Ordinal);
        Assert.Contains("let assetTickerCatalogLoaded = false;", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrRowIdentityInText(text)", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrApplyOfficialClose(draft, closeIndex)", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrResolveCloseWithIdentityHint(draft, closeIndex, identityText)", script, StringComparison.Ordinal);
        Assert.Contains("identityTickers.length !== candidates.length", script, StringComparison.Ordinal);
        Assert.Contains("candidate.ticker = identity;", script, StringComparison.Ordinal);
        Assert.Contains("quantity === available * 1000", script, StringComparison.Ordinal);
        Assert.Contains("onlyMissingInferableQuantity", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrIdentityTickers(text, allowEnglishTickers, candidates = [])", script, StringComparison.Ordinal);
        Assert.Contains("candidates.every(candidate =>", script, StringComparison.Ordinal);
        Assert.Contains("fallbackParsed.rows.length === expectedRows", script, StringComparison.Ordinal);
        Assert.Contains(".split(/[^A-Z0-9.-]+/)", script, StringComparison.Ordinal);
        Assert.Contains("/^(?:SHARES?|POSITIONS?|SYMBOL|TICKER|COST|TOTAL)$/", script, StringComparison.Ordinal);
        Assert.Contains("shares?\\b", script, StringComparison.Ordinal);
        Assert.Contains("const moneyAt = fields.includes('costPrice') && fields.includes('cost')", script, StringComparison.Ordinal);
        Assert.Contains("matchAll(/\\$\\s*[+−–—~-]?", script, StringComparison.Ordinal);
        Assert.Contains("digits = digits.replace(/[.,]+$/, '');", script, StringComparison.Ordinal);
        Assert.Contains("numericText.replace(leadingPair[1], String(repaired))", script, StringComparison.Ordinal);
        Assert.Contains("candidates[index].ticker = '';", script, StringComparison.Ordinal);
        Assert.Contains("data?.identityText !== undefined && textRows.matchedHeader", script, StringComparison.Ordinal);
        Assert.Contains("{ field: 'quantityYesterday'", script, StringComparison.Ordinal);
        Assert.Contains("{ field: 'quantityBuy'", script, StringComparison.Ordinal);
        Assert.Contains("{ field: 'quantitySell'", script, StringComparison.Ordinal);
        Assert.Contains("const quantity = yesterday + buy - sell;", script, StringComparison.Ordinal);
        Assert.Contains("onlyMissingInferableCost", script, StringComparison.Ordinal);
        Assert.Contains("Math.abs(Number(draft.marketValue)) * 0.006", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrUsPositionsCandidates(data)", script, StringComparison.Ordinal);
        Assert.Contains("function assetDraftRowsFromUsPositions(data)", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrPortraitTaiwanCandidates(data)", script, StringComparison.Ordinal);
        Assert.Contains("async function assetDraftRowsFromPortraitTaiwan(data)", script, StringComparison.Ordinal);
        Assert.Contains("const alignedIdentity = identityLines.length === candidates.length;", script, StringComparison.Ordinal);
        Assert.Contains("if (portraitRows > 0 && parsed.rows.length !== portraitRows)", script, StringComparison.Ordinal);
        Assert.Contains("const identityPageMode = legacyWhite ? '7' : '11';", script, StringComparison.Ordinal);
        Assert.Contains("tessedit_pageseg_mode: '4'", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrPortraitIdentityLines(text, candidatesOrExpectedRows)", script, StringComparison.Ordinal);
        Assert.Contains("function assetOcrPortraitFuzzyTicker(text, candidate)", script, StringComparison.Ordinal);
        Assert.Contains("const longest = Math.max(...matches.map(match => [...match.name].length));", script, StringComparison.Ordinal);
        Assert.Contains("tessedit_char_blacklist: 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'", script, StringComparison.Ordinal);
        Assert.Contains("tessedit_char_blacklist: ''", script, StringComparison.Ordinal);
        Assert.Contains("const targetTicker = assetKnownTicker(targetText)", script, StringComparison.Ordinal);
        Assert.Contains("assetOcrResolveCloseWithIdentityHint(draft, closeIndex, draft.ocrIdentityText)", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// 筆記 #38：6213 聯茂被收盤價模糊比對誤配成 1313 聯成。根因有兩個：
    /// 一是容忍門檻對兩字短名給了「至少容忍一個字」的下限，兩字只差一字就會被判定像；
    /// 二是模糊比對可以覆蓋掉一個已經是名冊合法代號的 draft.ticker。
    /// 這裡釘住兩個防線都還在，不能被後續改動悄悄拿掉。
    /// </summary>
    [Fact]
    public void 資產截圖代號模糊比對不得覆蓋已知合法代號且短名不給容忍下限()
    {
        // 這份快照在 repo 裡是 CRLF；這裡兩段斷言字串跨了好幾行，用 \n 硬寫會在
        // core.autocrlf=true 的簽出上踩到 CRLF 對不起來，先正規化再比對。
        var script = ReadAsset("site.js").Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("function assetOcrNamesLikelyMatch(left, right)", script, StringComparison.Ordinal);
        Assert.Contains("const limit = Math.floor(shorter * 0.34);", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Math.max(1, Math.floor(Math.min(normalizedHint.length", script, StringComparison.Ordinal);
        Assert.Contains(
            "if (draft.ticker !== '' && assetKnownStockName(draft.ticker) !== '') {\n        return;\n    }",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "if (draft.name === '' || assetOcrNamesLikelyMatch(draft.name, knownName)) {\n        draft.name = knownName;\n        return;\n    }\n\n    draft.ticker = '';",
            script,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// 筆記 #38：部分券商截圖直接從表格標題列開始，沒有多餘的頂部 UI 可裁
    /// （例如美股深色截圖 IMG_1603）。固定裁掉頂部 12% 會把標題本身裁掉，
    /// 導致完全認不出欄位結構。這裡釘住「沒認出標題且頂部有被裁」才會
    /// 用 skipTopCrop 重跑一次，且只有重跑也認出標題才採用重跑結果。
    /// </summary>
    [Fact]
    public void 資產截圖頂部裁切導致標題辨識失敗時會重跑一次不裁頂部的版本()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("function assetOcrCanvas(bitmap, options = {})", script, StringComparison.Ordinal);
        Assert.Contains(
            "const sourceTop = portrait && !options.skipTopCrop ? Math.floor(bitmap.height * 0.12) : 0;",
            script,
            StringComparison.Ordinal);
        Assert.Contains("canvas.dataset.assetOcrTopCropped = String(sourceTop > 0);", script, StringComparison.Ordinal);
        Assert.Contains(
            "if (!parsed.matchedHeader && canvas.dataset.assetOcrTopCropped === 'true') {",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "const retryCanvas = assetOcrCanvas(bitmap, { skipTopCrop: true });",
            script,
            StringComparison.Ordinal);
        Assert.Contains("if (retryParsed.matchedHeader) {", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 美股帳戶使用美元且總值同時顯示台幣與美元()
    {
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "033_latest_us_quotes_previous_close.sql"));
        var script = ReadAsset("site.js");

        Assert.Contains("const ASSET_EXCHANGE_RATES_TABLE = 'exchange_rates';", script, StringComparison.Ordinal);
        Assert.Contains("const ASSET_LATEST_US_QUOTES_VIEW = 'latest_us_quotes';", script, StringComparison.Ordinal);
        Assert.Contains("function assetCurrencyForMarket(value, market)", script, StringComparison.Ordinal);
        Assert.Contains("function assetAccountTotalText(view)", script, StringComparison.Ordinal);
        Assert.Contains("market: marketSelect.value", script, StringComparison.Ordinal);
        Assert.Contains("marketSelect.setAttribute('aria-label', '帳戶市場')", script, StringComparison.Ordinal);
        Assert.Contains("assetEnrichOcrRows(result.rows, market)", script, StringComparison.Ordinal);
        Assert.Contains("為避免把成本誤當市值", script, StringComparison.Ordinal);
        Assert.Contains("marketValue: null", script, StringComparison.Ordinal);
        Assert.Contains("marketValue: assetSum(holdingViews, view => view.twdMarketValue)", script, StringComparison.Ordinal);
        Assert.Contains("cash: views.length === 0 ? 0 : assetSum(views, view => view.twdCash)", script, StringComparison.Ordinal);
        Assert.Contains("totalValue: assetSum(views, view => view.twdTotalValue)", script, StringComparison.Ordinal);
        Assert.Contains("previous_close_price", migration, StringComparison.Ordinal);
        Assert.Contains("lag(d.close_price)", migration, StringComparison.Ordinal);
        Assert.Contains("previous_close_price", script, StringComparison.Ordinal);
        Assert.Contains("function assetDualCurrencyValue", script, StringComparison.Ordinal);
        Assert.Contains("function assetMarketCurrencyValue", script, StringComparison.Ordinal);
        Assert.Contains("僅加總已有行情的持倉", script, StringComparison.Ordinal);
        Assert.Contains("function assetHoldingTicker(row)", script, StringComparison.Ordinal);
        Assert.Contains("assetHoldingTicker(holding)", script, StringComparison.Ordinal);
        Assert.Contains("US$", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 資產持倉名稱會以各市場最新交易日開啟台美股K線()
    {
        var script = ReadAsset("site.js");
        var exporter = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Invest.Web",
            "Infrastructure",
            "StaticSite",
            "StaticSiteExporter.cs"));

        Assert.Contains("{ latest: true, market: view.market }", script, StringComparison.Ordinal);
        Assert.Contains("klineUseLatestDate", script, StringComparison.Ordinal);
        Assert.Contains("bars?.at(-1)?.date", script, StringComparison.Ordinal);
        Assert.Contains("payload?.market === 'US'", script, StringComparison.Ordinal);
        Assert.Contains("payload?.adjustmentMethod === 'raw-us-daily'", script, StringComparison.Ordinal);
        Assert.Contains("payload?.adjustmentMethod === 'forward-official-reference-tw-etf-daily'", script, StringComparison.Ordinal);
        Assert.Contains("const activePeriod = expandedKLinePeriod;", script, StringComparison.Ordinal);
        Assert.Contains("await usDailyQuotes.LoadAllAsync(cancellationToken)", exporter, StringComparison.Ordinal);
        Assert.Contains("quote.Market == Market.Us", exporter, StringComparison.Ordinal);
        Assert.Contains("\"raw-us-daily\"", exporter, StringComparison.Ordinal);
        Assert.Contains("\"forward-official-reference-tw-etf-daily\"", exporter, StringComparison.Ordinal);
        Assert.Contains("asset-catalog.json", exporter, StringComparison.Ordinal);
    }

    /// <summary>
    /// 認不出欄位標題就只填代號與名稱。照數字出現順序硬猜哪個是成本、哪個是市值，
    /// 會把一個看起來很正常卻是錯的金額寫進資料庫——那比空白難發現得多。
    /// </summary>
    [Fact]
    public void 截圖辨識認不出欄位標題時不硬猜金額()
    {
        var script = ReadAsset("site.js");

        Assert.Contains("matchedHeader", script, StringComparison.Ordinal);
        Assert.Contains("沒認出欄位標題", script, StringComparison.Ordinal);

        // 沒有欄位時 field 是 null，最後那個「填進 draft」的判斷就進不去。
        Assert.Contains(
            "if (field !== null && field !== 'ticker' && field !== 'name' && draft[field] === '') {",
            script,
            StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Invest.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("找不到 Invest.sln，無法比對 Blazor 端的 K 線元件。");
    }

    private static string ReadAsset(string fileName)
    {
        var assembly = typeof(StaticSiteExporter).Assembly;
        var resourceName = $"Invest.Web.Infrastructure.StaticSite.Assets.{fileName}";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"找不到內嵌資源 {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
