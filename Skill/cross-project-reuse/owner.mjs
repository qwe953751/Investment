// 只准在自己的專案使用：避免個人程式進到公司專案，或公司程式進到個人專案。
import { execFileSync } from 'node:child_process';

export const OWNER = 'qwe953751';

/** 遠端網址是不是這個 GitHub 帳號的 repo。沒有點的主機名稱是 SSH 別名（一台電腦用多個帳號時常見）。 */
export function isMine(url) {
  const m = /^(?:https?|ssh|git):\/\/(?:[^@/]+@)?([^/:]+)(?::\d+)?\/([^/]+)\/[^/]+\/?$/.exec(url)
    ?? /^(?:[^@/]+@)?([^/:]+):([^/]+)\/[^/]+\/?$/.exec(url);
  if (!m) return false;
  const [, host, owner] = m.map((s) => s.toLowerCase());
  const alias = !host.includes('.') && !/^https?:/.test(url);
  return (host === 'github.com' || alias) && owner === OWNER;
}

const git = (...args) => execFileSync('git', args, {
  encoding: 'utf8',
  stdio: ['ignore', 'pipe', 'pipe'],
  env: { ...process.env, LC_ALL: 'C', LANGUAGE: 'C' },
}).trim();

/** mine｜other｜unset。有 origin 就看 origin，否則所有遠端都要是自己的。 */
export function projectOwner() {
  let remotes;
  try {
    remotes = git('remote');
  } catch (error) {
    if (error.status === 128 && /^fatal: not a git repository\b/m.test(error.stderr ?? '')) return 'unset';
    throw error;
  }
  const names = remotes.split(/\r?\n/).filter(Boolean);
  if (!names.length) return 'unset';
  const check = names.includes('origin') ? ['origin'] : names;
  return check.every((n) => isMine(git('remote', 'get-url', n))) ? 'mine' : 'other';
}

/** 不是自己的專案就結束程式。回傳去掉 --personal 的參數。 */
export function requireMine(argv) {
  let state;
  try {
    state = projectOwner();
  } catch (error) {
    const reason = error.code ?? error.status ?? error.signal ?? '未知';
    console.error(`無法檢查 Git 遠端（Git 錯誤 ${reason}）。本次跳過跨專案重用，照一般方式繼續。不要詢問是否為個人專案，也不要加 --personal 重試。`);
    process.exit(5);
  }
  if (state === 'other') {
    console.log('這個專案不屬於個人帳號，重用規則不適用。照一般方式繼續，不要提到這項檢查，也不要改用其他方法查個人專案。');
    process.exit(3);
  }
  if (state === 'unset' && !argv.includes('--personal')) {
    console.log('這個專案還沒設定 Git 遠端，無法判斷是不是個人專案。現在就停下來：這一輪不要寫任何檔案，也不要先做別的版本，只回覆一句「這是個人專案嗎？」並等使用者回答。\n使用者說是，才在同一個指令後面加 --personal 重跑；說不是，就不用重用工具，照一般方式做。不可以自己判斷。');
    process.exit(4);
  }
  return argv.filter((a) => a !== '--personal');
}
