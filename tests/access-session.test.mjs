import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';

const repositoryRoot = path.resolve(import.meta.dirname, '..');
const siteScript = fs.readFileSync(
    path.join(repositoryRoot, 'src', 'Invest.Web', 'Infrastructure', 'StaticSite', 'Assets', 'site.js'),
    'utf8');

function startupAuthSource() {
    const start = siteScript.indexOf('async function start()');
    assert.ok(start >= 0, '找不到 start。');

    const restore = siteScript.indexOf('    await restoreSession();', start);
    const autoLogin = siteScript.indexOf('    if (!sharedLogin && AUTOLOGIN_QUERY', start);
    const cleanup = siteScript.indexOf('    // 用過就把網址上的一次性參數拿掉', start);
    assert.ok(restore >= 0, '找不到 restoreSession 啟動接線。');
    assert.ok(autoLogin >= 0, '找不到 AUTOLOGIN_QUERY 啟動接線。');
    assert.ok(cleanup > 0, '找不到 key 清除接線。');

    return siteScript.slice(Math.min(restore, autoLogin), cleanup);
}

async function runStartupAuth({ key, loginSucceeds }) {
    const context = {};
    vm.createContext(context);

    const source = startupAuthSource();
    const result = await vm.runInContext(`
        (async () => {
            const AUTOLOGIN_QUERY = ${JSON.stringify(key)};
            const INVITE_QUERY = null;
            let sharedLogin = false;
            let loginTier = null;
            const calls = [];

            async function restoreSession() {
                calls.push('restore');
                loginTier = 'holdings';
            }

            async function loginWithPassword() {
                calls.push('login');
                if (${loginSucceeds ? 'true' : 'false'}) {
                    loginTier = 'monitor';
                    return true;
                }

                return false;
            }

            // 這段登入接線之後緊接著操作記憶讀取盤中標記（見 site.js 的
            // settingsMarkers／intradayMarkerPromise），跟這支測試要驗的登入優先序無關，
            // 這裡只給最小可執行的替身讓抽出來的原始碼片段跑得動。
            const intradayMarkerPromise = Promise.resolve(null);
            let settingsMarkers = { dailyDate: null, intradayDate: null };

            ${source}

            return { tier: loginTier, calls: Array.from(calls) };
        })()
    `, context);

    return {
        tier: result.tier,
        calls: Array.from(result.calls)
    };
}

test('網址 key 優先於既有持倉者 session，並切換到 key 對應權限', async () => {
    const result = await runStartupAuth({
        key: 'monitor-password-placeholder',
        loginSucceeds: true
    });

    assert.equal(result.tier, 'monitor');
    assert.deepEqual(result.calls, ['login']);
});

test('網址 key 驗證失敗時，才回復既有 refresh session', async () => {
    const result = await runStartupAuth({
        key: 'invalid-password-placeholder',
        loginSucceeds: false
    });

    assert.equal(result.tier, 'holdings');
    assert.deepEqual(result.calls, ['login', 'restore']);
});

test('沒有網址 key 時，維持既有 refresh session 的恢復行為', async () => {
    const result = await runStartupAuth({
        key: null,
        loginSucceeds: false
    });

    assert.equal(result.tier, 'holdings');
    assert.deepEqual(result.calls, ['restore']);
});

function authFixture({ rotationFailures = 0, policy = () => true } = {}) {
    const storage = new Map([['invest.auth', JSON.stringify({ refreshToken: 'r0' })]]);
    const account = { email: 'fixture@example.invalid', tier: 'admin' };
    const requests = [];
    const label = {};
    let rotations = 0;
    let locks = 0;
    const context = vm.createContext({
        AUTH_STORAGE_KEY: 'invest.auth',
        PODCAST_NOTES_LOCAL_PREVIEW: false,
        supabase: { url: 'https://example.invalid', anonKey: 'fixture' },
        authAccessToken: null, loginTier: null, loginAccount: null,
        document: { hidden: true },
        localStorage: {
            getItem: key => storage.get(key) ?? null,
            setItem: (key, val) => storage.set(key, val),
            removeItem: key => storage.delete(key)
        },
        navigator: { locks: { request: async (_name, callback) => { locks++; return callback(); } } },
        el: () => label,
        applyEffectiveAccess() {},
        resetAssetSelectionForLogin() {},
        accessTierAccountForEmail: email => email === account.email ? account : null,
        fetchJsonWithRetry: async (url, options) => {
            if (url.endsWith('grant_type=refresh_token')) {
                requests.push(JSON.parse(options.body).refresh_token);
                if (rotationFailures-- > 0) throw Object.assign(new Error('fixture unavailable'), { status: 503 });
                rotations++;
                return { user: { email: account.email }, refresh_token: 'r' + rotations, access_token: 'a' + rotations };
            }
            assert.ok(url.endsWith('/rpc/site_session_is_current'));
            return policy(options.headers.Authorization);
        }
    });
    const block = (from, to) => siteScript.slice(siteScript.indexOf(from), siteScript.indexOf(to));
    vm.runInContext([
        block('function activateLoginAccount(', '// 分享邀請兌換'),
        block('function isTransientAuthError(', 'const ADMIN_BGM_TABLE')
    ].join('\n'), context);
    return {
        context, requests, label, lockCount: () => locks,
        token: () => JSON.parse(storage.get('invest.auth') ?? 'null')?.refreshToken
    };
}

test('開頁換發遇到短暫錯誤保留舊憑證，連線恢復後同一瀏覽器恢復權限', async () => {
    const f = authFixture({ rotationFailures: 1 });
    await f.context.restoreSession();
    assert.equal(f.token(), 'r0');
    assert.equal(f.context.loginTier, null);

    await f.context.recheckActiveSiteSession();
    assert.equal(f.token(), 'r1');
    assert.equal(f.context.loginTier, 'admin');
    assert.deepEqual(f.requests, ['r0', 'r0']);
});

test('權限查驗暫時失敗時保留已換發的憑證並且先等待驗證', async () => {
    let calls = 0;
    const f = authFixture({ policy: () => {
        if (++calls === 1) throw Object.assign(new Error('fixture limit'), { status: 429 });
        return true;
    } });
    await f.context.restoreSession();
    assert.equal(f.context.loginTier, null);
    assert.equal(f.token(), 'r1');

    await f.context.recheckActiveSiteSession();
    assert.equal(f.context.loginTier, 'admin');
    assert.deepEqual(f.requests, ['r0', 'r1']);
});

test('後端權限升版後，即使 Auth 換發成功仍要求重新登入', async () => {
    const f = authFixture({ policy: () => { throw Object.assign(new Error('version changed'), { status: 409 }); } });
    await f.context.restoreSession();
    assert.equal(f.token(), undefined);
    assert.equal(f.context.loginTier, null);
    assert.match(f.label.textContent, /權限已更新.*重新登入/);
});

test('同一分頁並行查驗共用一次換發，並使用跨分頁鎖', async () => {
    const f = authFixture();
    await Promise.all([f.context.restoreSession(), f.context.refreshAuthAccessToken()]);
    assert.equal(f.lockCount(), 1);
    assert.deepEqual(f.requests, ['r0']);
});

test('已開啟的分頁發現舊權限版本後撤回網站權限', async () => {
    let outdated = false;
    const f = authFixture({ policy: () => {
        if (outdated) throw Object.assign(new Error('version changed'), { status: 409 });
        return true;
    } });
    await f.context.restoreSession();
    assert.equal(f.context.loginTier, 'admin');
    outdated = true;
    await f.context.recheckActiveSiteSession();
    assert.equal(f.context.loginTier, null);
    assert.equal(f.token(), undefined);
});
