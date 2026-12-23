import { execFileSync } from 'node:child_process';
import { realpathSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

// 回答「台北今天這個時刻之後，這條市場流程要不要由盤中接力鏈叫起來」。
//
// GitHub 的 schedule 常晚 3～23 小時才送到，美股、日韓流程因此漏收（2026-12：美股 14 個交易日缺 10 天、
// 日韓盤後 13 次排程被取消 10 次）。接力鏈（intraday.yml）從來沒斷過，所以由它準時派工；
// 各流程自己的 cron 留著當備援，兩邊撞上時靠這裡去重。

/** 失敗後最多再叫幾次：暫時性錯誤值得重試一次，持續性的錯誤交給警報，不要整天重跑。 */
export const MAX_DISPATCHES = 2;

export const RUN_PROJECTION = '[.workflow_runs[] | {id, event, status, conclusion, created_at, display_title}]';

/** 台灣沒有日光節約，固定 +08:00。 */
export function sinceMs(businessDate, from) {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(businessDate ?? '') || !/^\d{2}:\d{2}$/.test(from ?? '')) {
        throw new TypeError('需要 --business-date YYYY-MM-DD 與 --since HH:MM。');
    }
    const milliseconds = Date.parse(`${businessDate}T${from}:00+08:00`);
    if (Number.isNaN(milliseconds)) throw new TypeError(`無效的時間：${businessDate} ${from}`);
    return milliseconds;
}

export function decide(runs, since) {
    if (!Array.isArray(runs)) throw new TypeError('run 清單格式不符。');
    const today = runs.filter(run => Date.parse(run.created_at) >= since);
    const active = today.find(run => run.status !== 'completed');
    if (active) return { dispatch: false, reason: `run ${active.id} 已在排隊或執行` };
    const done = today.find(run => run.conclusion === 'success');
    if (done) return { dispatch: false, reason: `run ${done.id} 已成功` };
    if (today.filter(run => run.event === 'workflow_dispatch').length >= MAX_DISPATCHES) {
        return { dispatch: false, reason: `今天已派工 ${MAX_DISPATCHES} 次仍未成功，等警報處理` };
    }
    return { dispatch: true, reason: today.length ? '前一次沒有成功，再試一次' : '今天還沒有執行' };
}

function main(args) {
    const option = name => args[args.indexOf(`--${name}`) + 1];
    const workflow = option('workflow');
    if (!/^[a-z0-9-]+\.yml$/.test(workflow ?? '')) throw new TypeError('--workflow 格式不符。');
    const since = sinceMs(option('business-date'), option('since'));
    const all = JSON.parse(execFileSync('gh', ['api',
        `repos/${option('repository')}/actions/workflows/${workflow}/runs?per_page=30`, '--jq', RUN_PROJECTION],
    { encoding: 'utf8', maxBuffer: 16 * 1024 * 1024 }));
    // 同一條流程有不同用途時（持倉復盤的 tw／us／pending），只看標題相同的那種，
    // 否則上傳截圖觸發的 pending 會被當成今天的快照已經拍過。
    const title = args.includes('--title') ? option('title') : null;
    const runs = title === null ? all : all.filter(run => run.display_title === title);
    console.log(JSON.stringify(decide(runs, since)));
}

// 用實際路徑比對：經由符號連結執行時兩者字串不同，直接比會默默什麼都不做。
if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) main(process.argv.slice(2));
