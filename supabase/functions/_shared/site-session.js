// PostgREST 驗證呼叫者 JWT，並以同一筆 Auth session 的建立時間套用權限版本。
export async function siteSessionIsCurrent(url, apiKey, authorization) {
    const response = await fetch(`${url}/rest/v1/rpc/site_session_is_current`, {
        method: 'POST',
        headers: { apikey: apiKey, Authorization: authorization, 'Content-Type': 'application/json' },
        body: '{}'
    });
    if (response.status === 409 || response.status === 401) return false;
    if (!response.ok) throw new Error('site session check unavailable');
    return await response.json() === true;
}
