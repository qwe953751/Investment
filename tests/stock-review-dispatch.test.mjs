import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = fs.readFileSync(new URL('../supabase/functions/stock-review-dispatch/index.js', import.meta.url), 'utf8')
    .replace(/^import [^\n]+\n/, '');
const account = '518f9455-ed12-4504-8e7c-6864977d748a';

async function invoke({ email = 'admin@investment.local', pending = true, pendingAsset = false, sessionCurrent = true } = {}) {
    const calls = [];
    let handler;
    vm.runInNewContext(source, {
        Deno: {
            env: { get: name => name === 'SUPABASE_URL' ? 'https://db.example' : 'test' },
            serve: fn => { handler = fn; }
        },
        Response,
        siteSessionIsCurrent: async () => sessionCurrent,
        fetch: async (url, options) => {
            calls.push({ url, options });
            if (url.includes('/auth/v1/user')) {
                return Response.json({ email, app_metadata: { access_role: 'admin' } });
            }
            if (url.includes('/rest/v1/asset_stock_review')) return Response.json(pending ? [{}] : []);
            if (url.includes('/rest/v1/asset_snapshot_jobs')) return Response.json(pendingAsset ? [{}] : []);
            return new Response(null, { status: 204 });
        }
    });
    const response = await handler(new Request('https://functions.example/stock-review-dispatch', {
        method: 'POST',
        headers: { authorization: 'Bearer caller' },
        body: JSON.stringify({ account_id: account })
    }));
    return { response, calls };
}

test('最高權限的待算復盤以呼叫者權限查詢，並只觸發待算模式', async () => {
    const { response, calls } = await invoke();
    assert.equal(response.status, 202);
    assert.match(calls[1].url, /ocr_applied=is.true&comparison=is.null/);
    assert.equal(calls[1].options.headers.Authorization, 'Bearer caller');
    assert.match(calls[2].url, /asset-stock-review.yml\/dispatches$/);
    assert.deepEqual(JSON.parse(calls[2].options.body), { ref: 'main', inputs: { market: 'pending' } });
});

test('無待算快照、非最高權限或登入已失效時不觸發工作', async () => {
    for (const [options, status] of [
        [{ pending: false }, 200],
        [{ email: 'someone@example.com' }, 403],
        [{ sessionCurrent: false }, 401]
    ]) {
        const result = await invoke(options);
        assert.equal(result.response.status, status);
        assert.equal(result.calls.some(row => row.url.includes('api.github.com')), false);
    }
});

test('財神僅能為 RLS 可見的資產工作請求重算', async () => {
    const { response, calls } = await invoke({ email: 'fortune@investment.local', pending: false, pendingAsset: true });
    assert.equal(response.status, 202);
    assert.match(calls[2].url, /asset_snapshot_jobs.*status=eq.pending/);
    assert.equal(calls[2].options.headers.Authorization, 'Bearer caller');
});
