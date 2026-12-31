import { siteSessionIsCurrent } from '../_shared/site-session.js';

const url = Deno.env.get('SUPABASE_URL') ?? '';
const apiKey = Deno.env.get('INVEST_SERVICE_ROLE_KEY') ?? Deno.env.get('SUPABASE_SERVICE_ROLE_KEY') ?? '';
const githubToken = Deno.env.get('GH_ACTIONS_PAT') ?? '';
const dispatchUrl = 'https://api.github.com/repos/qwe953751/Investment/actions/workflows/asset-stock-review.yml/dispatches';

function json(status, body) {
    return Response.json(body, {
        status,
        headers: {
            'Access-Control-Allow-Origin': 'https://frank-invest.github.io',
            'Access-Control-Allow-Headers': 'authorization, apikey, content-type',
            'Access-Control-Allow-Methods': 'POST, OPTIONS'
        }
    });
}

Deno.serve(async request => {
    if (request.method === 'OPTIONS') return json(200, {});
    if (request.method !== 'POST') return json(405, { error: 'method not allowed' });
    const authorization = request.headers.get('authorization') ?? '';
    if (!authorization.startsWith('Bearer ')) return json(401, { error: 'unauthorized' });
    if (!url || !apiKey || !githubToken) return json(503, { error: 'dispatch not configured' });

    const accountId = (await request.json().catch(() => null))?.account_id;
    if (typeof accountId !== 'string' || !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(accountId)) {
        return json(400, { error: 'invalid account_id' });
    }

    try {
        const headers = { apikey: apiKey, Authorization: authorization };
        const userResponse = await fetch(`${url}/auth/v1/user`, { headers });
        if (!userResponse.ok) return json(401, { error: 'unauthorized' });
        const user = await userResponse.json();
        if (!['admin@investment.local', 'fortune@investment.local'].includes(user.email) || user.app_metadata?.access_role !== 'admin') {
            return json(403, { error: 'forbidden' });
        }
        if (!await siteSessionIsCurrent(url, apiKey, authorization)) {
            return json(401, { error: 'site_permission_version_changed' });
        }

        // Run the queue scan only for a pending snapshot visible to the caller under RLS.
        const filter = `account_id=eq.${accountId}&ocr_applied=is.true&comparison=is.null&captured_at=not.is.null`;
        const pending = await fetch(`${url}/rest/v1/asset_stock_review?select=snapshot_date&${filter}&limit=1`, { headers });
        if (!pending.ok) return json(503, { error: 'queue unavailable' });
        if ((await pending.json()).length === 0) {
            const assets = await fetch(
                `${url}/rest/v1/asset_snapshot_jobs?select=snapshot_date&account_id=eq.${accountId}&status=eq.pending&limit=1`,
                { headers });
            if (!assets.ok) return json(503, { error: 'queue unavailable' });
            if ((await assets.json()).length === 0) return json(200, { dispatched: false });
        }

        const response = await fetch(dispatchUrl, {
            method: 'POST',
            headers: {
                Authorization: `Bearer ${githubToken}`,
                Accept: 'application/vnd.github+json',
                'X-GitHub-Api-Version': '2022-11-28',
                'Content-Type': 'application/json'
            },
            body: JSON.stringify({ ref: 'main', inputs: { market: 'pending' } })
        });
        if (!response.ok) {
            console.error('Stock review workflow dispatch failed', response.status);
            return json(503, { error: 'workflow dispatch failed' });
        }
        return json(202, { dispatched: true });
    } catch (error) {
        console.error('Stock review dispatch failed', error?.name ?? 'Error');
        return json(503, { error: 'dispatch temporarily unavailable' });
    }
});
