namespace Invest.Web.Infrastructure.MarketData;

/// <summary>
/// 自動收集的時間表，一律台北時間。**這裡是唯一的定義處。**
///
/// 前端也要知道這些時間（例如選項要記到什麼時候作廢），但不能自己寫一份：
/// 改了排程卻忘了改前端，畫面就會在錯的時間點換行為。
/// 所以這些值會寫進 manifest.json，`site.js` 讀它。
///
/// GitHub Actions 的 cron 沒辦法讀這裡，只能靠 workflow 的註解指回來。
/// cron 本身也不等於這些時間：排程是盡力而為、實測誤點過 88 分鐘，
/// 所以 workflow 一律提早卡住 runner，再由程式自己等到這裡寫的時間。
/// </summary>
public static class CollectionSchedule
{
    /// <summary>盤中收集開跑。開盤前就開始問，MIS 給的還是上一個交易日，收集器認得出來。</summary>
    public static readonly TimeOnly IntradayStart = new(7, 0);

    /// <summary>盤中最後一輪的截止時間。收盤是 13:30，多留五分鐘等最後一筆進來。</summary>
    public static readonly TimeOnly IntradayEnd = new(13, 35);

    /// <summary>
    /// 興櫃最後一輪的截止時間。興櫃交易到 15:00（比上市櫃晚一個半小時收盤），
    /// 13:35 到這個時間之間只有興櫃還在動，由尾段收集（<c>intraday --tail</c>）接手：
    /// 上市櫃、ETF、TDR 凍結成最後一輪的樣子，只更新興櫃。多留五分鐘等最後一筆進來。
    /// </summary>
    public static readonly TimeOnly EmergingIntradayEnd = new(15, 5);

    /// <summary>
    /// 盤中每一輪的間隔。
    ///
    /// 下限由一輪要跑多久決定：全市場約 2000 檔、MIS 一次最多 150 檔，
    /// 所以一輪是十四次請求，實測 12～75 秒（中位數 36 秒）。
    /// 2 分鐘留得住餘裕，1 分鐘就會常常來不及。
    /// </summary>
    public static readonly TimeSpan IntradayInterval = TimeSpan.FromMinutes(2);

    /// <summary>日韓精簡盤中收集的第一輪前置時間（台北）。</summary>
    public static readonly TimeOnly AsiaOverviewIntradayStart = new(7, 50);

    /// <summary>日韓最晚 14:30 收盤，額外留五分鐘收最後一根 5 分鐘列（台北）。</summary>
    public static readonly TimeOnly AsiaOverviewIntradayEnd = new(14, 35);

    /// <summary>
    /// 日韓只收指數、風險與產業代表，5 分鐘已足以涵蓋約 30 次逐檔 Yahoo 請求與退避餘裕。
    /// 不得縮成台股的 2 分鐘，因來源不是可批次查詢的 MIS。
    /// </summary>
    public static readonly TimeSpan AsiaOverviewIntradayInterval = TimeSpan.FromMinutes(5);

    /// <summary>日韓成交排行最多每 20 分鐘嘗試一次；失敗也會消耗本次時槽。</summary>
    public static readonly TimeSpan AsiaTurnoverIntradayInterval = TimeSpan.FromMinutes(20);

    public static bool IsAsiaTurnoverAttemptDue(DateTimeOffset now, DateTimeOffset? nextAttemptAt)
        => nextAttemptAt is null || now >= nextAttemptAt.Value;

    public static DateTimeOffset NextAsiaTurnoverAttempt(DateTimeOffset attemptedAt)
        => attemptedAt + AsiaTurnoverIntradayInterval;

    /// <summary>
    /// 判定休市、提早收工的時刻。
    ///
    /// 台北市宣布停班就不開盤，颱風假是臨時宣布的，排程不可能事先知道。
    /// 但不必去讀停班公告：真的休市時 MIS 照樣回應，只是日期停在上一個交易日，
    /// 收集器本來就認得出來。開盤是 09:00，撐到這個時間還一輪都沒收到當日資料，
    /// 就可以收工了，不必空轉到 13:35。
    ///
    /// 留一小時而不是開盤就判，是因為公告可能出錯、也可能開盤延後；
    /// 而且只在「完全沒有失敗的輪次」時才敢這樣判（見 RunIntradayAsync）——
    /// 有失敗就分不出休市與故障，寧可繼續跑。
    /// </summary>
    public static readonly TimeOnly IntradayGiveUp = new(10, 0);

    /// <summary>盤後回補開跑。收盤行情大約下午三點公布，留三小時緩衝。</summary>
    public static readonly TimeOnly DailyRefresh = new(18, 0);

    /// <summary>ETF 配息公告每日檢查時間；由盤中自走鏈派工，休市日也執行。</summary>
    public static readonly TimeOnly EtfDividendRefresh = new(7, 30);

    /// <summary>
    /// 下一輪該在幾點開跑：把時間切成 <see cref="IntradayInterval"/> 的格子，回傳下一格。
    ///
    /// 不能用「跑完再睡固定時間」——那樣每一輪的工作時間會一路疊上去，
    /// 說好的 5 分鐘實測走成 5 分 12 秒到 5 分 36 秒，而且每天飄的量都不一樣。
    /// 對齊時鐘之後，輪距就真的是間隔本身，時刻也固定落在 09:00、09:02、09:04……
    ///
    /// 某一輪跑太久超過了下一格，回傳的自然是再下一格：慢的那輪只會少收一次，
    /// 不會補跑，也不會兩輪擠在一起。
    /// </summary>
    public static DateTimeOffset NextRound(DateTimeOffset now)
        => NextRound(now, IntradayInterval);

    /// <inheritdoc cref="NextRound(DateTimeOffset)"/>
    /// <param name="interval">格子的大小。成交金額對照那支跑得比收集器稀疏，用的不是同一個間隔。</param>
    public static DateTimeOffset NextRound(DateTimeOffset now, TimeSpan interval)
    {
        var ticks = interval.Ticks;

        return new DateTimeOffset((now.Ticks / ticks + 1) * ticks, now.Offset);
    }

    /// <summary>
    /// 分層抓取時的下一輪：來得及就照 2 分鐘的格子；<b>超時</b>才改等下一個整分鐘，不再等到下一格。
    /// MIS 慢的時候一輪常是 4～6 分鐘多一點，等到下一格會白白空掉最多 2 分鐘（2026-12-18）。
    /// </summary>
    /// <param name="startedAt">這一輪開始的時間。</param>
    /// <param name="now">這一輪做完的時間。</param>
    public static DateTimeOffset NextTieredRound(DateTimeOffset startedAt, DateTimeOffset now)
    {
        var planned = NextRound(NearestMinute(startedAt));

        return now < planned ? planned : NextRound(now, TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// 熱門股問滿這麼久就不再開始新的一批，先發布已經收到的（2026-12-24 使用者定案）。
    /// 當天 MIS 單批常卡滿 60 秒才逾時，09:15 那輪問了 361 秒，畫面停了 11.6 分鐘。
    /// </summary>
    public static readonly TimeSpan HotPhaseLastStart = TimeSpan.FromSeconds(150);

    /// <summary>
    /// 熱門股最晚問到這麼久，還在等的那一批也取消、發布後最先補問。
    /// 連續兩輪各 200 秒，加上冷門階段不到 120 秒與兩次發布約 20 秒，畫面資料最舊約 9 分鐘。
    /// </summary>
    public static readonly TimeSpan HotPhaseLimit = TimeSpan.FromSeconds(200);

    /// <summary>冷門股每輪至少分到的時間（2026-12-22 使用者定案）：太短會一直輪不到，太長會拖慢下一輪熱門股。</summary>
    public static readonly TimeSpan MinimumColdPhase = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 發布之後問冷門股問到幾點，也就是下一輪熱門股開始的時間：趕得上就用到這一輪原訂的 2 分鐘格子；
    /// 剩不到 <see cref="MinimumColdPhase"/>（或已經超時）就給滿它，再對齊下一個整分鐘。
    /// </summary>
    public static DateTimeOffset ColdPhaseEnd(DateTimeOffset startedAt, DateTimeOffset now)
    {
        var planned = NextRound(NearestMinute(startedAt));
        var earliest = now + MinimumColdPhase;

        return earliest <= planned ? planned : NextRound(earliest.AddTicks(-1), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// 取最近的整分鐘。<c>Task.Delay</c> 常提早幾十毫秒醒來，09:00 那輪記到的是 08:59:59.98；
    /// 不取整的話，會被當成盤前，下一格也會算成同一分鐘。
    /// </summary>
    public static DateTimeOffset NearestMinute(DateTimeOffset at)
    {
        var ticks = TimeSpan.TicksPerMinute;

        return new DateTimeOffset((at.Ticks + ticks / 2) / ticks * ticks, at.Offset);
    }
}
