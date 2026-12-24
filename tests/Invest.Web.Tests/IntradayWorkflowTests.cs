namespace Invest.Web.Tests;

public sealed class IntradayWorkflowTests
{
    [Fact]
    public void 盤中收集流程載入data分支供市場熱絡使用()
    {
        // 熱絡的廣度與量能需要前收及 20 日成交值；只取 main 時 data/imports 不存在，
        // 收集器仍會寫入指數，卻只能算出短期趨勢，造成盤中卡片顯示 0 檔與「—」。
        var workflow = File.ReadAllText(Path.Combine(FindRepositoryRoot(), ".github", "workflows", "intraday.yml"));

        Assert.Contains("ref: data", workflow, StringComparison.Ordinal);
        Assert.Contains("path: data", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void 正式收集用同一輪檢查覆蓋率_前置探測不得擋住正式收集()
    {
        var workflow = ReadIntradayWorkflow();
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));

        Assert.DoesNotContain("intraday --probe", workflow, StringComparison.Ordinal);
        Assert.Contains("intraday --loop", workflow, StringComparison.Ordinal);
        Assert.Contains("if (snapshot.TradeDate == today && coverage.NeedsNotice)", program, StringComparison.Ordinal);
        Assert.Contains("await UpdateCoverageAlertAsync(warning)", program, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中收集連續失敗要在收盤前釋放runner()
    {
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));
        var start = program.IndexOf("static async Task RunIntradayAsync", StringComparison.Ordinal);
        var end = program.IndexOf("static async Task RunIntradayHeatBackfillAsync", start, StringComparison.Ordinal);
        var intraday = program[start..end];

        Assert.Contains("IntradayFailureCircuitBreaker", intraday, StringComparison.Ordinal);
        Assert.Contains("RecordFailure()", intraday, StringComparison.Ordinal);
        Assert.Contains("立即結束讓下一個 runner 接手", intraday, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-08-27、08-28 連兩天 GitHub 的 schedule 事件晚到 6～13 小時或整天沒送達，
    /// 開盤了網站還停在昨天，只能靠人手動補跑。加更多 cron 沒有用——那天三個 cron 全都晚到。
    ///
    /// 改用自走鏈：每一棒開跑就先用 GITHUB_TOKEN 把下一棒 dispatch 起來排隊。
    /// 這幾個約定少一個，鏈子就會斷在某個環節，而且要等到某天早上沒更新才會發現。
    /// </summary>
    [Fact]
    public void 盤中收集靠自走鏈啟動而不是靠GitHub的排程準時()
    {
        var workflow = ReadIntradayWorkflow();

        // 沒有 actions: write 就叫不動下一棒，整條鏈第一棒就斷。
        Assert.Contains("actions: write", workflow, StringComparison.Ordinal);

        // 自我接力靠 workflow_dispatch：文件把它列為遞迴保護的例外，
        // GITHUB_TOKEN 觸發得動（實測 run 33177347324 → 33177357163 → 33177365236）。
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "\"repos/$GITHUB_REPOSITORY/actions/workflows/intraday.yml/dispatches\"",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("-f \"inputs[hop]=$next\"", workflow, StringComparison.Ordinal);

        // 排程與手動必須共用同一組併發鎖。分開就等於允許兩個收集器並行寫入同一輪。
        Assert.Contains("group: intraday-daemon", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("group: intraday-${{ github.event_name }}", workflow, StringComparison.Ordinal);

        // preflight 會把晚到的排程事件丟掉——正是 8/28 沒收到資料的原因之一。
        // 自走鏈的每一棒都自己重算下一次開盤，晚到多久都能接回來，不該再有這個 job。
        Assert.DoesNotContain("needs: preflight", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("should_collect", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// 「叫下一棒」必須是第一個步驟。這一棒可能被 6 小時硬上限砍掉、可能 runner 掛掉、
    /// 可能被 cancel，那些情況都輪不到最後一步執行——放到後面就等於鏈子隨時會斷。
    /// </summary>
    [Fact]
    public void 先叫下一棒再做事否則這一棒被砍掉就沒有下一棒()
    {
        var workflow = ReadIntradayWorkflow();

        var dispatch = workflow.IndexOf("actions/workflows/intraday.yml/dispatches", StringComparison.Ordinal);
        var checkout = workflow.IndexOf("uses: actions/checkout@v4", StringComparison.Ordinal);
        var wait = workflow.IndexOf("id: wait", StringComparison.Ordinal);
        var collect = workflow.IndexOf("dotnet run -c Release --project src/Invest.Web -- intraday --loop", StringComparison.Ordinal);

        Assert.True(dispatch >= 0, "找不到自我接力的 dispatch。");
        Assert.True(dispatch < checkout, "叫下一棒必須排在 checkout 之前。");
        Assert.True(dispatch < wait, "叫下一棒必須排在等待開盤之前，否則睡到一半被砍就沒有下一棒。");
        Assert.True(dispatch < collect, "叫下一棒必須排在收集之前。");
    }

    /// <summary>
    /// 自走鏈最危險的失敗模式是「每一棒都在幾秒內失敗」，那會變成一天上千個 run。
    /// 另一個是「這一棒撐不到收盤還硬收」，會留下半場資料。這兩道防線都要在。
    /// </summary>
    [Fact]
    public void 自走鏈有防暴衝下限也不會讓撐不完整場的那一棒硬收()
    {
        var workflow = ReadIntradayWorkflow();

        // 一棒 5h30m，離 6 小時硬上限留 30 分鐘收尾。
        Assert.Contains("HOP_BUDGET_SECONDS: '19800'", workflow, StringComparison.Ordinal);
        // 08:40 開跑到 13:35 收工是 4 小時 55 分；剩餘不到這個數就交棒，不收半場。
        Assert.Contains("COLLECT_NEEDS_SECONDS: '17700'", workflow, StringComparison.Ordinal);
        // 撐不完的那一棒提早 10 分鐘退場，把 checkout 與 setup-dotnet 的暖機時間讓給下一棒。
        Assert.Contains("HANDOFF_LEAD_SECONDS: '600'", workflow, StringComparison.Ordinal);

        // 每一棒至少活 3 分鐘，最壞情況一小時 20 棒，留得下時間讓人看到並停掉。
        Assert.Contains("floor=180", workflow, StringComparison.Ordinal);
        Assert.Contains("hop-started-at", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// Actions 的預設 shell 是 `bash -e`，errexit 是命令列給的，寫 `set -uo pipefail`
    /// 關不掉它。等待迴圈裡大量用「條件不成立就 return」的寫法，那種 return 會帶著
    /// 狀態 1 回來——第一次上線就是這樣掛的：maybe_kick_snapshot 在非 18:00～22:00
    /// 時段 return 1，整個步驟被 errexit 打掉，每一棒都在 20 秒內失敗。
    /// </summary>
    [Fact]
    public void 等待迴圈要明確關掉errexit否則條件不成立的return會打掉整步()
    {
        var workflow = ReadIntradayWorkflow();

        Assert.Contains("set +e", workflow, StringComparison.Ordinal);

        // 裸 return（不帶狀態）在 errexit 下會把上一個判斷的失敗狀態傳出去。
        // 全部釘成 return 0，讓「現在不必做這件事」跟「出錯了」分得開。
        var wait = Slice(workflow, "maybe_kick_snapshot() {", "if in_session; then");
        Assert.DoesNotContain("|| return\n", wait, StringComparison.Ordinal);
        Assert.Contains("|| return 0", wait, StringComparison.Ordinal);
    }

    /// <summary>
    /// 鏈子唯一會斷的情況是連 dispatch 的 API 都打不到。cron 因此保留，
    /// 但角色從「主要啟動方式」降級成復原火種——晚到多久都沒關係，
    /// 新的一棒會自己算出下一次開盤再睡過去。週末也要有，否則週五盤後斷鏈就撐到週一沒人接。
    /// </summary>
    [Fact]
    public void 保留cron當復原火種且週末也有一發()
    {
        var workflow = ReadIntradayWorkflow();

        Assert.Contains("- cron: '33 23 * * 0-4'", workflow, StringComparison.Ordinal);
        Assert.Contains("- cron: '17 0 * * 1-5'", workflow, StringComparison.Ordinal);
        Assert.Contains("- cron: '1 1 * * 1-5'", workflow, StringComparison.Ordinal);
        Assert.Contains("- cron: '23 14 * * *'", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// 每日快照原本也只靠 cron，8/28 同樣整天沒送達。既然自走鏈本來就 24 小時醒著，
    /// 就讓它兼任整個 repo 的鬧鐘：過了 18:00 而今天還沒有成功的快照就把它叫起來。
    /// </summary>
    [Fact]
    public void 自走鏈順便當每日快照的鬧鐘()
    {
        var workflow = ReadIntradayWorkflow();

        Assert.Contains(
            "\"repos/$GITHUB_REPOSITORY/actions/workflows/daily-snapshot.yml/dispatches\"",
            workflow,
            StringComparison.Ordinal);
        // 只在今天還沒收過盤後時才叫，而且一棒最多叫一次。
        Assert.Contains("snapshot_kicked=1", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-10-05：鬧鐘叫每日快照時沒帶 inputs，套用 publish-only 的預設值 true，
    /// 叫起來的只是一次純發布，「回補行情」被跳過；同一天 GitHub 的 cron 晚了九小時才送到、
    /// 被判定晚到隔日而略過，整天的盤後資料因此沒人收。鬧鐘必須明確要求完整流程。
    /// </summary>
    [Fact]
    public void 鬧鐘叫每日快照必須明確要求完整流程而不是套預設的純發布()
    {
        var workflow = ReadIntradayWorkflow();
        var alarm = Slice(workflow, "maybe_kick_snapshot() {", "if in_session; then");
        var dispatch = Slice(alarm, "daily-snapshot.yml/dispatches", "then");

        Assert.Contains("-f \"inputs[publish-only]=false\"", dispatch, StringComparison.Ordinal);
        Assert.Contains("-f \"inputs[trading-days]=300\"", dispatch, StringComparison.Ordinal);

        // 預設值若又被改回 false，這裡仍然明確帶 false；反過來，只要預設是 true，
        // 沒帶 inputs 的呼叫就會變成純發布。兩邊要一起看。
        var daily = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), ".github", "workflows", "daily-snapshot.yml"));
        var inputs = Slice(daily, "publish-only:", "etf-backfill-days:");
        Assert.Contains("default: true", inputs, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-08-31：當天 GitHub 的 cron 一發都沒送到，全靠這個鬧鐘補位，結果它在
    /// 18:00:30 回報「今天已經有成功的每日快照，不重複叫」，整天的盤後資料沒人收。
    /// 原因是白天有人用 publish-only 重發過網站——publish-only 會跳過「回補行情」，
    /// 只重跑輸出與發布，run 的 conclusion 一樣是 success，舊寫法只看 conclusion 就被騙了。
    ///
    /// 2026-09-03、10-14、10-20（TODO #33）：前一晚的 run 拖過午夜才結束，舊寫法用
    /// 「run 在今天 00:00 之後結束」當成今天的 run，18:00 的鬧鐘就以為今天已經跑過而不叫，
    /// 當天行情拖到 21:3x 才由晚到的排程補回來（延遲約 3.5 小時，資料沒掉）。
    ///
    /// 所以判斷依據是「步驟」而不是 run 的結論或結束時間，而且鬧鐘與每日快照的 preflight
    /// 共用同一支 scripts/daily-snapshot-done.mjs，不能各寫一份。
    /// </summary>
    [Fact]
    public void 鬧鐘看今天18點後有沒有真的驗證並發布而不是run的結論或結束時間()
    {
        var workflow = ReadIntradayWorkflow();
        var alarm = Slice(workflow, "maybe_kick_snapshot() {", "if in_session; then");

        // 判斷交給共用腳本，且問的是台北的今天。
        Assert.Contains("node scripts/daily-snapshot-done.mjs", alarm, StringComparison.Ordinal);
        Assert.Contains("--repository \"$GITHUB_REPOSITORY\" --business-date \"$today\"", alarm, StringComparison.Ordinal);
        Assert.Contains("today=$(date +%F)", alarm, StringComparison.Ordinal);

        // 只有明確回報 done=true 才不叫；腳本出錯（非 0）一律當成不確定，照常叫。
        Assert.Contains("jq -r '.done')\" = 'true'", alarm, StringComparison.Ordinal);

        // 舊寫法的三個特徵都不能回來：以 updated_at 當作「今天」、只認對帳步驟、只看最近 30 筆。
        Assert.DoesNotContain("select(.updated_at >", alarm, StringComparison.Ordinal);
        Assert.DoesNotContain("select(.name == \"盤後資料對帳\"", alarm, StringComparison.Ordinal);
        Assert.DoesNotContain("runs?per_page=30", alarm, StringComparison.Ordinal);
        Assert.DoesNotContain("select(.conclusion == \\\"success\\\")", alarm, StringComparison.Ordinal);

        // 腳本在 checkout 之後才存在；鬧鐘跑在「等到開盤」步驟，必須排在 checkout 後面。
        Assert.True(
            workflow.IndexOf("uses: actions/checkout@v4", StringComparison.Ordinal)
                < workflow.IndexOf("node scripts/daily-snapshot-done.mjs", StringComparison.Ordinal));

        // 叫起來的仍然必須是完整流程（見上一條測試）。
        Assert.Contains("-f \"inputs[publish-only]=false\"", alarm, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-10-23 颱風假：收集器 10:00 判定沒開盤、提早收工，但收工的只是「這一棒」。
    /// 下一棒的「等到開盤」只看 market-calendar.json（證交所年度休市日曆，臨時停班不在裡面），
    /// 於是又開始收集，過了 10:00 只跑 1 輪就收工，再換下一棒——10:01 到 15:07 重複了 101 棒
    /// （平常 9～12 棒），每棒都白打約 40 個請求、寫一次 Supabase、開兩個 job（TODO #33）。
    ///
    /// 修法：收集正常結束、還沒過收集時段結束時，用 market-day 問今天開不開盤，確定休市就留在這一棒。
    /// 不改收集器：興櫃尾段讀不到 CDN 與「今天沒有快照」回的是同一個結果，分不出休市與故障。
    /// </summary>
    [Fact]
    public void 確定休市就留在本棒而不是交給只會重開收集的下一棒()
    {
        var workflow = ReadIntradayWorkflow().Replace("\r\n", "\n", StringComparison.Ordinal);
        var schedule = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "Invest.Web", "Infrastructure", "MarketData", "CollectionSchedule.cs"));

        // 兩個收集步驟要有 id，留棒那一步才認得出「收集正常結束」。
        Assert.Contains("      - name: 收集盤中報價\n        id: collect\n", workflow, StringComparison.Ordinal);
        Assert.Contains("      - name: 收集興櫃尾段\n        id: tail\n", workflow, StringComparison.Ordinal);

        var holdStart = workflow.IndexOf("      - name: 確定休市就留在本棒到今天收集時段結束\n", StringComparison.Ordinal);
        Assert.True(holdStart >= 0, "找不到休市留棒的步驟。");
        var holdEnd = workflow.IndexOf("\n      # ── 防暴衝", holdStart, StringComparison.Ordinal);
        Assert.True(holdEnd > holdStart);
        var hold = workflow[holdStart..holdEnd];

        // 位置：先結算網站警報，再多留；「保底停留」排最後，留過之後不會再補睡。
        Assert.True(
            workflow.IndexOf("      - name: 更新網站上的警報", StringComparison.Ordinal) < holdStart,
            "休市留棒必須排在「更新網站上的警報」之後。");
        Assert.True(
            holdStart < workflow.IndexOf("      - name: 保底停留", StringComparison.Ordinal),
            "休市留棒必須排在「保底停留」之前。");

        // 只在收集「正常結束」才留：失敗的那一棒照舊交給下一棒；用 always() 就會在失敗後也多留，是錯的。
        Assert.Contains(
            "if: steps.wait.outputs.collect == 'true' && (steps.collect.outcome == 'success' || steps.tail.outcome == 'success')",
            hold,
            StringComparison.Ordinal);
        Assert.DoesNotContain("always()", hold, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error", hold, StringComparison.Ordinal);

        // 上限：今天收集時段結束（SESSION_TAIL_CLOSE）與本棒預算到期，取早的那個。
        Assert.Contains("$RUNNER_TEMP/hop-started-at", hold, StringComparison.Ordinal);
        Assert.Contains("started + HOP_BUDGET_SECONDS", hold, StringComparison.Ordinal);
        Assert.Contains("${SESSION_TAIL_CLOSE:0:2}:${SESSION_TAIL_CLOSE:2:2}", hold, StringComparison.Ordinal);
        Assert.Contains("bash scripts/intraday-closed-hold.sh \"$hold_until\"", hold, StringComparison.Ordinal);

        // market-day 只打證交所日曆與 MIS，不需要任何 secret；也不能碰資料庫。
        Assert.DoesNotContain("secrets.", hold, StringComparison.Ordinal);
        Assert.DoesNotContain("SUPABASE", hold, StringComparison.Ordinal);

        // 收集時段結束的時間要和排程定義是同一個值（興櫃交易到 15:00，多留五分鐘）。
        Assert.Contains("SESSION_TAIL_CLOSE: '1505'", workflow, StringComparison.Ordinal);
        Assert.Contains("EmergingIntradayEnd = new(15, 5)", schedule, StringComparison.Ordinal);

        // 刻意不動「等到開盤」的休市判斷：它只讀休市日曆，臨時停班由 market-day 負責。
        Assert.Contains("market-calendar.json", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// 留棒腳本只在 market-day 回「確定休市」（10）時才留；開盤、不確定、程式出錯都照常交棒，
    /// 而且永遠不讓這一棒轉紅——它只是「要不要多留一會兒」，任何環節出錯都退回改之前的行為。
    /// exit code 的對應和 Program.cs、daily-snapshot.yml 的 case 是同一份約定。
    /// </summary>
    [Fact]
    public void 休市留棒腳本只在確定休市時留_其餘照常交棒且不讓這一棒轉紅()
    {
        var root = FindRepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "intraday-closed-hold.sh"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var program = File.ReadAllText(Path.Combine(root, "src", "Invest.Web", "Program.cs"));
        var daily = File.ReadAllText(Path.Combine(root, ".github", "workflows", "daily-snapshot.yml"));

        // exit code 約定：0 開盤、10 確定休市、其餘不確定。
        Assert.Contains("MarketDayStatus.Open => 0", program, StringComparison.Ordinal);
        Assert.Contains("MarketDayStatus.Closed => 10", program, StringComparison.Ordinal);
        Assert.Contains("10) status=closed ;;", daily, StringComparison.Ordinal);

        Assert.Contains("-- market-day", script, StringComparison.Ordinal);
        Assert.Contains("if [ \"$code\" -ne 10 ]; then", script, StringComparison.Ordinal);
        Assert.Contains("if [ \"$code\" -eq 0 ]; then", script, StringComparison.Ordinal);

        // 沒有 errexit（出錯要退回照常交棒，不能中止腳本），而且只有用法錯誤才非 0。
        Assert.DoesNotContain("set -e", script, StringComparison.Ordinal);
        Assert.DoesNotContain("set -euo", script, StringComparison.Ordinal);
        Assert.EndsWith("exit 0\n", script, StringComparison.Ordinal);
        Assert.DoesNotContain("SUPABASE", script, StringComparison.Ordinal);

        // macOS 的 bash 在 UTF-8 語系下，會把 $變數 後面緊接的全形字元當成變數名稱（set -u 就報 unbound variable）。
        // 這支腳本要能在本機跑測試，變數緊接中文時一律加大括號。
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"\$[A-Za-z_][A-Za-z0-9_]*[^\x00-\x7F]"), script);
    }

    private static string ReadIntradayProgramSection()
    {
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));
        var start = program.IndexOf("static async Task RunIntradayAsync", StringComparison.Ordinal);
        var end = program.IndexOf("static async Task RunIntradayHeatBackfillAsync", start, StringComparison.Ordinal);

        return program[start..end];
    }

    /// <summary>
    /// 2026-10-05：十四批請求裡任何一批在重試三次後仍失敗，整輪 2,400 檔就全部丟掉，
    /// 125 輪裡丟了 30 輪、最長畫面停 12 分鐘。個股那一路改成沿用上一輪剛收到的報價補洞，
    /// 補不齊時保留網站的有效排行，收集器繼續執行下一輪。
    /// </summary>
    [Fact]
    public void 單批失敗沿用上一輪報價補洞而不是整輪丟掉()
    {
        var intraday = ReadIntradayProgramSection();

        Assert.Contains("carryForward.Complete(", intraday, StringComparison.Ordinal);
        Assert.Contains("if (!coverage.CanPublish)", intraday, StringComparison.Ordinal);
        Assert.Contains("carryForward.CompleteIndices(", intraday, StringComparison.Ordinal);
        // ETF、TDR 是額外資料源，補不齊只是少那幾檔。
        Assert.Contains("required: false", intraday, StringComparison.Ordinal);
    }

    /// <summary>
    /// 舊寫法在 ETF 名冊讀失敗時直接設成空清單，之後整棒（最長五個多小時）都不再嘗試，
    /// ETF 盤中整場沒有資料，日誌只有一行。
    /// </summary>
    [Fact]
    public void ETF名冊讀失敗會用備援清單並定期重試而不是整棒都沒有ETF()
    {
        var intraday = ReadIntradayProgramSection();

        Assert.Contains("etfRoster.ShouldRead(capturedAt)", intraday, StringComparison.Ordinal);
        Assert.Contains("etfRoster.UseBackup(", intraday, StringComparison.Ordinal);
        // 收集只讀單一市場的入口；要求兩邊都成功的 GetAsync 留給盤後回補與配息。
        Assert.Contains("etfCatalogClient.GetMarketAsync", intraday, StringComparison.Ordinal);
        Assert.DoesNotContain("etfCatalogClient.GetAsync", intraday, StringComparison.Ordinal);
        Assert.DoesNotContain("etfUniverse = [];", intraday, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-09-15 起 ETF 盤中只收到 58/355 檔卻沒有人發現——這種半殘狀態畫面照樣顯示得出來。
    /// 超過兩成輪次缺漏就讓鈴鐺亮；2026-12-23 起是獨立的黃色警報，不讓整場收集紅燈（判斷見 IntradayEtfRosterTests）。
    /// </summary>
    [Fact]
    public void ETF缺漏由獨立的黃色警報通知_興櫃尾段不能把它消掉()
    {
        var intraday = ReadIntradayProgramSection();
        var record = intraday.IndexOf("etfGaps.Record(etfGap", StringComparison.Ordinal);

        Assert.Contains("NewWarningAlert(\"ETF 盤中報價\")", intraday, StringComparison.Ordinal);
        Assert.True(record > 0);
        Assert.Contains("if (!tail)", intraday[(record - 200)..record], StringComparison.Ordinal);
    }

    /// <summary>12/23 的警報只寫「未取得詳細診斷」：整場紅燈前一定要先把原因寫進診斷檔。</summary>
    [Fact]
    public void 整場紅燈前會寫下原因()
    {
        var intraday = ReadIntradayProgramSection();

        Assert.Equal(3, intraday.Split("throw SessionFailure(").Length - 1);
        Assert.Contains("SaveCdnDiagnostic(publicMessage ?? message)", intraday, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-10-06 曾試過「MIS 連線閒置 20 秒就丟掉」（想對付每輪第一個請求卡 15 秒逾時），
    /// 結果每輪第一批請求有八成逾時（原本的連線池約兩到三成），整輪中位數從 88 秒拉長到 123 秒，
    /// 四成多的輪次超過兩分鐘輪距，已還原。重用中的連線比每輪重新建立可靠，不要再改回去。
    /// </summary>
    [Fact]
    public void MIS連線池維持預設不要每輪重新建立連線()
    {
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));
        var registration = Slice(program, "AddHttpClient<MisIntradayClient>", "AddHttpClient<EmergingIntradayClient>");

        Assert.DoesNotContain("PooledConnectionIdleTimeout", registration, StringComparison.Ordinal);
        Assert.DoesNotContain("SocketsHttpHandler", registration, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-10-06 公開清單暫時失敗、改用資料庫備援的 2,373 檔，其中 392 檔是存成 TPEX 的興櫃，
    /// MIS 沒有興櫃、查了只回空殼：白占三批請求，還把 80% 的健康門檻墊高到 1,899 檔，
    /// MIS 只答得出 1,976 檔，有五輪因此被判定殘缺而丟掉。正式收集與探測都要剔除已知的興櫃。
    /// </summary>
    [Fact]
    public void 備援個股清單要剔除已知的興櫃代號()
    {
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));
        var intraday = ReadIntradayProgramSection();
        var probe = Slice(program, "static async Task RunIntradayProbeAsync", "static async Task RunIntradayAsync");

        foreach (var section in new[] { intraday, probe })
        {
            Assert.Contains("Market.Emerging", section, StringComparison.Ordinal);
            Assert.Contains("GetTickersAsync(knownEmerging", section, StringComparison.Ordinal);
            Assert.DoesNotContain("GetTickersAsync(cts.Token)", section, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void 盤中收集的市場熱絡歷史不依賴除權息來源()
    {
        // TPEx 的除權息端點暫時回 403 時，盤後排行／日 K 應維持嚴格失敗，
        // 但盤中熱絡只需要前收、成交值與指數，不能因此整場沒有即時快照。
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));
        var start = program.IndexOf("static async Task RunIntradayAsync", StringComparison.Ordinal);
        var end = program.IndexOf("static async Task RunIntradayHeatBackfillAsync", start, StringComparison.Ordinal);
        var intraday = program[start..end];

        Assert.Contains("ToMarketHeatHistory(historySnapshots, null)", intraday, StringComparison.Ordinal);
        Assert.DoesNotContain("rankingService.GetDataSetAsync", intraday, StringComparison.Ordinal);

        // 還原權息（基準價、週與今年以來漲跌）是加值資訊：載入失敗只能降級，不能讓整場收集開不了工。
        Assert.Contains("還原權息資料載入失敗，這一場盤中只用 MIS 的昨收", intraday, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中收集不等待外部族群分類才寫入下一輪()
    {
        // 族群分類是附加資料。Google Sheet、產業分類或人工編輯來源慢下來時，
        // 原始盤中快照仍必須維持兩分鐘一輪，不能卡在第一次載入分類。
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));
        var start = program.IndexOf("static async Task RunIntradayAsync", StringComparison.Ordinal);
        var end = program.IndexOf("static async Task RunIntradayHeatBackfillAsync", start, StringComparison.Ordinal);
        var intraday = program[start..end];
        var worker = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Invest.Web",
            "Infrastructure",
            "StockTopics",
            "IntradayTopicHeatWorker.cs"));

        Assert.Contains("topicWorker.Start(cts.Token)", intraday, StringComparison.Ordinal);
        Assert.Contains("topicWorker.Signal()", intraday, StringComparison.Ordinal);
        Assert.Contains("LoadNewestSnapshotMissingTopicHeatAsync", worker, StringComparison.Ordinal);
        Assert.Contains("Channel.CreateBounded<bool>", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("await topicClient.GetCatalogAsync(cts.Token)", intraday, StringComparison.Ordinal);
        Assert.Contains("PublishTopicAsync", worker, StringComparison.Ordinal);
    }

    [Fact]
    public void 尚未套用指數K線migration時仍可寫入盤中基本資料()
    {
        var store = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Invest.Web",
            "Infrastructure",
            "MarketData",
            "Intraday",
            "IntradayQuoteStore.cs"));

        Assert.Contains("HasIndexKlineColumnsAsync", store, StringComparison.Ordinal);
        Assert.Contains("information_schema.columns", store, StringComparison.Ordinal);
        Assert.Contains("先寫入盤中基本資料，指數當日 OHLC 暫不保存", store, StringComparison.Ordinal);
        Assert.Contains("UpdateIndexKlineAsync", store, StringComparison.Ordinal);
        Assert.Contains("indexKlineRunColumns", store, StringComparison.Ordinal);
        Assert.Contains("as twse_index_open", store, StringComparison.Ordinal);

        var insertStart = store.IndexOf("private static async Task<long> InsertRunAsync", StringComparison.Ordinal);
        var insertEnd = store.IndexOf("private static void AddNullableDecimal", insertStart, StringComparison.Ordinal);
        Assert.True(insertStart >= 0 && insertEnd > insertStart, "找不到盤中快照寫入區段。");

        var insert = store[insertStart..insertEnd];
        Assert.DoesNotContain("twse_index_open", insert, StringComparison.Ordinal);
        Assert.DoesNotContain("tpex_index_open", insert, StringComparison.Ordinal);
    }

    [Fact]
    public void 盤中族群熱度有可追溯快照且會隨原始盤中輪次刪除()
    {
        var migration = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "db", "013_intraday_topic_heat.sql"));

        Assert.Contains("references intraday_runs(id) on delete cascade", migration, StringComparison.Ordinal);
        Assert.Contains("create view intraday_topic_heat_latest", migration, StringComparison.Ordinal);
        Assert.Contains("order by trade_date desc, captured_at desc, id desc", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void 收盤後族群補算流程只消費既有raw不重抓MIS()
    {
        var root = FindRepositoryRoot();
        var workflow = File.ReadAllText(Path.Combine(
            root, ".github", "workflows", "intraday-topic-recovery.yml"));
        var program = File.ReadAllText(Path.Combine(root, "src", "Invest.Web", "Program.cs"));
        var worker = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Invest.Web",
            "Infrastructure",
            "StockTopics",
            "IntradayTopicHeatWorker.cs"));

        Assert.Contains("workflow_run:", workflow, StringComparison.Ordinal);
        Assert.Contains("workflows: [\"盤中報價收集\"]", workflow, StringComparison.Ordinal);
        Assert.Contains("backfill-intraday-topic", workflow, StringComparison.Ordinal);
        Assert.Contains("SUPABASE_STORAGE_SECRET_KEY", workflow, StringComparison.Ordinal);
        Assert.Contains("RAW_LATEST_URL", workflow, StringComparison.Ordinal);
        Assert.Contains("topic-latest runId=", workflow, StringComparison.Ordinal);
        Assert.Contains("intraday-topic-[0-9]{8}", workflow, StringComparison.Ordinal);
        Assert.Contains("backfill-intraday-topic", program, StringComparison.Ordinal);
        Assert.Contains("RunOnceAsync", worker, StringComparison.Ordinal);
        Assert.Contains("if (!await DrainPendingAsync(cancellationToken))", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("intraday --loop", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void 動態Razor市場熱絡歷史也以最近交易日開頭()
    {
        var razor = ReadRankingRazor();

        Assert.Contains(
            "heat.PreviousDays.OrderByDescending(day => day.TradingDate)",
            razor,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// 「較前一交易日」的成交額增減，資料一直都在 MarketHeatMetrics 裡，
    /// 靜態站的 site.js 也早就在畫。動態頁卻停在「盤後不與前一交易日比較」，
    /// 同一份資料在兩個畫面講不一樣的話。這裡釘住，別再漂回去。
    /// </summary>
    [Fact]
    public void 動態Razor盤後也顯示成交額相較前一交易日的增減()
    {
        var razor = ReadRankingRazor();

        Assert.Contains("HeatTurnoverChangeText(heat)", razor, StringComparison.Ordinal);
        Assert.Contains("heat.MarketTurnoverChangeRate", razor, StringComparison.Ordinal);
        Assert.Contains("heat.MarketTurnoverChange", razor, StringComparison.Ordinal);
        Assert.DoesNotContain("盤後不與前一交易日比較", razor, StringComparison.Ordinal);
    }

    private static string Slice(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到 {from}");
        var end = text.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(end >= 0, $"找不到 {to}");
        return text[start..end];
    }

    /// <summary>
    /// 興櫃交易到 15:00，但一棒撐不過 08:40～15:05，所以 13:35 之後由接手的下一棒做尾段。
    /// 尾段不能再問 MIS（收盤後只剩掛單中價）、也不能跑 MIS 探測；它的收工時間要和 CollectionSchedule 同一個值。
    /// </summary>
    [Fact]
    public void 興櫃尾段由接手的下一棒收集_不探測MIS_收工時間和排程定義一致()
    {
        var workflow = ReadIntradayWorkflow();

        Assert.Contains("SESSION_TAIL_CLOSE: '1505'", workflow, StringComparison.Ordinal);
        Assert.Equal(new TimeOnly(15, 5), Invest.Web.Infrastructure.MarketData.CollectionSchedule.EmergingIntradayEnd);
        Assert.Contains("in_tail()", workflow, StringComparison.Ordinal);
        Assert.Contains("echo \"mode=tail\" >> \"$GITHUB_OUTPUT\"", workflow, StringComparison.Ordinal);

        var regular = Slice(workflow, "- name: 收集盤中報價", "- name: 收集興櫃尾段");
        Assert.Contains("steps.wait.outputs.mode != 'tail'", regular, StringComparison.Ordinal);
        Assert.Contains("intraday --loop", regular, StringComparison.Ordinal);

        var tail = workflow[workflow.IndexOf("- name: 收集興櫃尾段", StringComparison.Ordinal)..];
        Assert.Contains("steps.wait.outputs.mode == 'tail'", tail[..tail.IndexOf("run:", StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.Contains("intraday --tail", tail, StringComparison.Ordinal);

        // 尾段判斷必須排在「算下一次開盤」之前，否則 13:36 接手的一棒會當成已收盤而睡到明天。
        Assert.True(
            workflow.IndexOf("if in_tail; then", StringComparison.Ordinal)
                < workflow.IndexOf("target=$(next_open)", StringComparison.Ordinal));
    }

    [Fact]
    public void 尾段收集不累加成交金額_不寫量能曲線_今天沒有快照時正常結束()
    {
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));
        var start = program.IndexOf("static async Task RunIntradayAsync", StringComparison.Ordinal);
        var end = program.IndexOf("static async Task RunIntradayHeatBackfillAsync", start, StringComparison.Ordinal);
        var intraday = program[start..end];

        Assert.Contains("args.Contains(\"--tail\"", intraday, StringComparison.Ordinal);
        Assert.Contains("CollectionSchedule.EmergingIntradayEnd", intraday, StringComparison.Ordinal);
        Assert.Contains("recordCurve: !tail", intraday, StringComparison.Ordinal);
        Assert.Contains("if (!tail)", intraday, StringComparison.Ordinal);
        Assert.Contains("TryLoadLatestSnapshotAsync", intraday, StringComparison.Ordinal);
    }

    /// <summary>
    /// 分層抓取預設開啟（2026-12-18 使用者定案），只有 repo 變數 INTRADAY_TIERED 明確設成 false 才關；
    /// 而且收集器要真的照計畫只問一部分、沒問的交給補洞沿用、停牌判斷只看問過的代號。
    /// 冷門股一定要在發布之後才問（2026-12-22 使用者定案：冷門股不能卡住熱門股）。
    /// </summary>
    [Fact]
    public void 盤中收集預設分層抓取而且可用repo變數關閉()
    {
        var workflow = ReadIntradayWorkflow();
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Invest.Web", "Program.cs"));

        Assert.Contains("IntradayTiering__Enabled: ${{ vars.INTRADAY_TIERED || 'true' }}", workflow, StringComparison.Ordinal);
        Assert.Contains("quoteClient.GetQuotesAsync(plan.Stocks", program, StringComparison.Ordinal);
        Assert.Contains("plan.Hot, CollectionSchedule.HotPhaseLastStart, CollectionSchedule.HotPhaseLimit", program, StringComparison.Ordinal);
        // 時間到沒問到的不能當成問過（會被當成停牌或悄悄消失），發布後要最先補問。
        Assert.Contains("plan.Requested(plan.Stocks, hotUnasked)", program, StringComparison.Ordinal);
        Assert.Contains("roundFailed.UnionWith(hotUnasked)", program, StringComparison.Ordinal);
        Assert.Contains("AfterPublish(roundFailed, hotUnasked)", program, StringComparison.Ordinal);
        Assert.InRange(
            program.IndexOf("await CollectColdPhaseAsync(", StringComparison.Ordinal),
            program.IndexOf("snapshotPublisher.PublishRawAsync(", StringComparison.Ordinal),
            int.MaxValue);
        Assert.Contains("roundPlan?.Stocks ?? universe", program, StringComparison.Ordinal);
        Assert.Contains("IntradayHoldingTickers.LoadAsync", program, StringComparison.Ordinal);
    }

    private static string ReadIntradayWorkflow() => File.ReadAllText(Path.Combine(
        FindRepositoryRoot(),
        ".github",
        "workflows",
        "intraday.yml"));

    private static string ReadRankingRazor() => File.ReadAllText(Path.Combine(
        FindRepositoryRoot(),
        "src",
        "Invest.Web",
        "Features",
        "TradingValueRanking",
        "Pages",
        "TradingValueRanking.razor"));

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Invest.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("找不到 Invest.sln，無法驗證盤中收集流程。");
    }
}
