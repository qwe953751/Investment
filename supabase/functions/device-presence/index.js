import { siteSessionIsCurrent } from '../_shared/site-session.js';

// 網站裝置使用狀況（筆記 #43）。
//
// 這支 function 才能看到 Supabase 轉送的來源 IP；service role 只存在 Edge
// Function 的執行環境，絕不回傳給瀏覽器。verify_jwt=true 由平台先驗證
// Authorization Bearer token，頁面端仍受既有 admin URL gate 限制。

const allowedOrigins = new Set([
    'https://frank-invest.github.io',
    'https://app.admin.frank-investment.com',
    'https://view.frank-investment.com'
]);
const DEVICE_ACCESS_LEVELS = new Set(['admin', 'monitor', 'holdings', 'viewer']);

function isValidDeviceAccessLevel(value) {
    return DEVICE_ACCESS_LEVELS.has(value);
}

function isAllowedOrigin(origin) {
    if (!origin) {
        return false;
    }

    if (allowedOrigins.has(origin)) {
        return true;
    }

    try {
        const url = new URL(origin);

        return (url.hostname === 'localhost' || url.hostname === '127.0.0.1')
            && url.protocol === 'http:';
    } catch {
        return false;
    }
}

function corsHeaders(request) {
    const origin = request.headers.get('origin');
    const headers = {
        'Access-Control-Allow-Headers': 'authorization, apikey, content-type, x-client-info, x-site-access',
        'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
        'Access-Control-Max-Age': '86400',
        'Content-Type': 'application/json',
        Vary: 'Origin'
    };

    if (isAllowedOrigin(origin)) {
        headers['Access-Control-Allow-Origin'] = origin;
    }

    return headers;
}

function json(request, body, status = 200) {
    return new Response(JSON.stringify(body), {
        status,
        headers: corsHeaders(request)
    });
}

function text(value, maxLength, fallback = '') {
    return typeof value === 'string' && value.trim().length > 0
        ? value.trim().slice(0, maxLength)
        : fallback;
}

// 只接受安全字元，避免這個值之後被拼進 PostgREST 的 `in.(...)` 過濾器時
// 帶入 `(` `)` `'` 等特殊字元、影響去重清理的刪除條件。
const DEVICE_ID_PATTERN = /^[A-Za-z0-9_-]{16,128}$/;

function isValidDeviceId(value) {
    return typeof value === 'string' && DEVICE_ID_PATTERN.test(value);
}

function requestIp(request) {
    const candidates = [
        request.headers.get('cf-connecting-ip'),
        request.headers.get('x-real-ip'),
        request.headers.get('x-forwarded-for')?.split(',')[0]
    ];

    return candidates.map(value => text(value, 80)).find(Boolean) ?? '';
}

function databaseHeaders(serviceRoleKey, extra = {}) {
    return {
        apikey: serviceRoleKey,
        ...(serviceRoleKey.startsWith('sb_secret_') ? {} : { Authorization: `Bearer ${serviceRoleKey}` }),
        'Content-Type': 'application/json',
        ...extra
    };
}

async function databaseRequest(path, init = {}) {
    const projectUrl = Deno.env.get('SUPABASE_URL');
    const serviceRoleKey = Deno.env.get('INVEST_SERVICE_ROLE_KEY') ?? Deno.env.get('SUPABASE_SERVICE_ROLE_KEY');

    if (!projectUrl || !serviceRoleKey) {
        throw new Error('Supabase Edge Function environment is incomplete');
    }

    return await fetch(`${projectUrl}/rest/v1/${path}`, {
        ...init,
        headers: databaseHeaders(serviceRoleKey, init.headers)
    });
}

async function register(request) {
    const accessLevel = request.headers.get('x-site-access');

    if (!isValidDeviceAccessLevel(accessLevel)) {
        return json(request, { error: 'invalid access level' }, 400);
    }

    let body;

    try {
        body = await request.json();
    } catch {
        return json(request, { error: 'invalid JSON' }, 400);
    }

    const deviceId = text(body?.device_id, 128);

    if (!isValidDeviceId(deviceId)) {
        return json(request, { error: 'invalid device id' }, 400);
    }

    const row = {
        device_id: deviceId,
        device_name: text(body?.device_name, 120, '未知裝置'),
        ip_address: requestIp(request),
        access_level: accessLevel,
        user_agent: text(request.headers.get('user-agent'), 500),
        status: 'online',
        last_seen_at: new Date().toISOString(),
        updated_at: new Date().toISOString()
    };

    const response = await databaseRequest('device_sessions?on_conflict=device_id', {
        method: 'POST',
        headers: {
            Prefer: 'resolution=merge-duplicates,return=minimal'
        },
        body: JSON.stringify([row])
    });

    if (!response.ok) {
        console.error('device_sessions upsert failed', response.status, await response.text());
        return json(request, { error: 'device session could not be saved' }, 502);
    }

    return json(request, { ok: true });
}

// 顯示時以使用者確認的「裝置名稱＋IP＋權限」分組；資料清理仍保留較保守的舊規則。
const UNKNOWN_DEVICE_NAME = '未知裝置';

// 只清掉夠舊的重複列，確保仍在使用中的裝置（即使比對鍵曾經撞在一起）不會被誤刪。
const DEVICE_DEDUPE_MIN_AGE_MS = 24 * 60 * 60 * 1000;

function deduplicateDeviceSessions(devices, now = Date.now()) {
    const displaySeen = new Set();
    const cleanupSeen = new Set();
    const duplicateIds = [];
    const uniqueDevices = [];

    for (const device of devices) {
        const displayKey = [device.device_name, device.ip_address, device.access_level].join('\u0000');

        if (!displaySeen.has(displayKey)) {
            displaySeen.add(displayKey);
            uniqueDevices.push(device);
        }

        // GET 列表仍只清理「已命名、名稱/IP/權限/User-Agent 相同且超過 24 小時」的舊列。
        // 顯示去重不代表可以刪除資料；未知名稱也只在畫面分組，不會因此觸發刪除。
        if (device.device_name === UNKNOWN_DEVICE_NAME) {
            continue;
        }

        const cleanupKey = [device.device_name, device.ip_address, device.access_level, device.user_agent].join('\u0000');

        if (!cleanupSeen.has(cleanupKey)) {
            cleanupSeen.add(cleanupKey);
            continue;
        }

        const age = now - new Date(device.last_seen_at).getTime();

        if (Number.isFinite(age) && age > DEVICE_DEDUPE_MIN_AGE_MS) {
            duplicateIds.push(device.device_id);
        }
    }

    return { duplicateIds, uniqueDevices };
}

async function list(request) {
    const url = Deno.env.get('SUPABASE_URL') ?? '';
    const key = Deno.env.get('INVEST_SERVICE_ROLE_KEY') ?? Deno.env.get('SUPABASE_SERVICE_ROLE_KEY') ?? '';
    const authorization = request.headers.get('authorization') ?? '';
    if (!url || !key) return json(request, { error: 'service unavailable' }, 503);
    const user = await fetch(`${url}/auth/v1/user`, {
        headers: { apikey: key, Authorization: authorization }
    });
    if (!user.ok) return json(request, { error: 'unauthorized' }, 401);
    if ((await user.json())?.app_metadata?.access_role !== 'admin') {
        return json(request, { error: 'admin access required' }, 403);
    }
    if (!await siteSessionIsCurrent(url, key, authorization)) {
        return json(request, { error: 'site_permission_version_changed' }, 401);
    }

    const response = await databaseRequest(
        'device_sessions?select=device_id,device_name,ip_address,access_level,status,first_seen_at,last_seen_at,user_agent'
            + '&order=last_seen_at.desc&limit=1000'
    );

    if (!response.ok) {
        console.error('device_sessions list failed', response.status, await response.text());
        return json(request, { error: 'device sessions could not be loaded' }, 502);
    }

    const { duplicateIds, uniqueDevices } = deduplicateDeviceSessions(await response.json());
    let cleanupWarning;

    if (duplicateIds.length > 0) {
        const duplicateFilter = duplicateIds.map(id => encodeURIComponent(id)).join(',');
        const cleanupResponse = await databaseRequest(`device_sessions?device_id=in.(${duplicateFilter})`, {
            method: 'DELETE',
            headers: { Prefer: 'return=minimal' }
        });

        if (!cleanupResponse.ok) {
            console.error('device_sessions duplicate cleanup failed', cleanupResponse.status, await cleanupResponse.text());
            cleanupWarning = 'duplicate device sessions could not be cleaned';
        }
    }

    return json(request, cleanupWarning
        ? { devices: uniqueDevices, warning: cleanupWarning }
        : { devices: uniqueDevices });
}

Deno.serve(async request => {
    if (request.method === 'OPTIONS') {
        return new Response(null, { status: 204, headers: corsHeaders(request) });
    }

    if (request.method === 'POST') {
        try {
            return await register(request);
        } catch (error) {
            console.error('device presence registration failed', error);
            return json(request, { error: 'device presence is temporarily unavailable' }, 500);
        }
    }

    if (request.method === 'GET') {
        try {
            return await list(request);
        } catch (error) {
            console.error('device presence list failed', error);
            return json(request, { error: 'device presence is temporarily unavailable' }, 500);
        }
    }

    return json(request, { error: 'method not allowed' }, 405);
});
