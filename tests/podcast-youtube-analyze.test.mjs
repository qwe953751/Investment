import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';
import { edgeVmSource } from './helpers/edge-vm.mjs';

const root = path.resolve(import.meta.dirname, '..');
const edgeSource = fs.readFileSync(path.join(root, 'supabase/functions/podcast-youtube-analyze/index.js'), 'utf8');
const configToml = fs.readFileSync(path.join(root, 'supabase/config.toml'), 'utf8');
const siteSource = fs.readFileSync(path.join(root, 'src/Invest.Web/Infrastructure/StaticSite/Assets/site.js'), 'utf8');
const cssSource = fs.readFileSync(path.join(root, 'src/Invest.Web/Infrastructure/StaticSite/Assets/site.css'), 'utf8');
const htmlSource = fs.readFileSync(path.join(root, 'src/Invest.Web/Infrastructure/StaticSite/Assets/index.html'), 'utf8');
const promptMigrationSql = fs.readFileSync(path.join(root, 'db/079_podcast_prompts.sql'), 'utf8');

const EXPECTED_DEFAULT_GOOAYE_PROMPT = [
    '你是一位專業的產業與投資研究員。請根據這份上傳的音訊來源，產出一份結構嚴謹、細節豐富的「深度解析報告」，請包含以下章節：',
    '',
    '1. 【核心主題與市場背景】',
    '   - 本集探討的主要市場現象或核心議題是什麼？',
    '',
    '2. 【主要論點與邏輯推演】',
    '   - 主講者提出了哪些關鍵觀點？',
    '   - 支持這些觀點的事實、數據或產業邏輯為何？',
    '',
    '3. 【具體產業、標的與操作思維】（若有提及）',
    '   - 節目中具體提及的產業趨勢、個股/標的觀察與評價。',
    '   - 主講者的部位配置邏輯、停損/停利思維或風險提示。',
    '',
    '4. 【Q&A 精華整理】（若該集有聽眾問答）',
    '   - 條列重要問題與主講者的核心回覆邏輯。',
    '',
    '5. 【總結與行動啟示】',
    '   - 提煉 3~5 點能應用於實際決策的核心啟示。'
].join('\n');

const SAMPLE_GEMINI_RESULT = {
    episode: 'EP724',
    analysisMarkdown: [
        '1. 【核心主題與市場背景】',
        '- 本集探討 AI 伺服器與客製化晶片供應鏈變化。',
        '',
        '2. 【主要論點與邏輯推演】',
        '- 關鍵觀點一：CSP 自研晶片需求持續擴大。',
        '',
        '3. 【具體產業、標的與操作思維】',
        '- 提及聯發科 (2454) 與 Broadcom (AVGO) 進展。',
        '',
        '4. 【Q&A 精華整理】',
        '- 本集無聽眾問答。',
        '',
        '5. 【總結與行動啟示】',
        '- 持續追蹤法說會資本支出指引。'
    ].join('\n'),
    generated: {
        coreTheme: 'AI 伺服器與 ASIC 供應鏈趨勢觀察',
        groups: ['AI 伺服器', 'ASIC'],
        targets: ['聯發科 (2454)', 'Broadcom (AVGO)'],
        points: ['關鍵觀點一：CSP 自研晶片需求持續擴大。'],
        market: '雲端巨頭資本支出維持高檔，供應鏈進入驗證期。',
        followUps: ['追蹤下季法說會資本支出指引'],
        stance: '偏多'
    }
};

const SAMPLE_ITUNES_BODY = {
    resultCount: 2,
    results: [
        {
            wrapperType: 'track',
            kind: 'podcast',
            collectionName: 'Gooaye 股癌',
            trackId: 1500839292
        },
        {
            wrapperType: 'podcastEpisode',
            kind: 'podcast-episode',
            collectionName: 'Gooaye 股癌',
            trackId: 1000808359453,
            trackName: 'EP724 | 🌧️',
            releaseDate: '2026-12-19T06:43:36Z',
            trackTimeMillis: 3203000,
            episodeUrl: 'https://rss.soundon.fm/rssf/gooaye/ep724.mp3',
            episodeFileExtension: 'mp3'
        }
    ]
};

function createEdgeHarness({
    role = 'admin',
    sessionStatus = 200,
    oembedStatus = 200,
    oembedBody = { title: 'EP724 | 🌧', author_name: 'Gooaye 股癌', author_url: 'https://www.youtube.com/@Gooaye' },
    watchHtml = '<html><head><meta itemprop="uploadDate" content="2026-12-18T23:30:22-08:00"></head><body>"publishDate":"2026-12-18T23:30:22-08:00","lengthSeconds":"3203"</body></html>',
    rssXml = '<feed><entry><yt:videoId>okDII8G-uvo</yt:videoId><published>2026-12-19T07:30:22+00:00</published></entry></feed>',
    itunesBody = SAMPLE_ITUNES_BODY,
    audioFinalUrl = 'https://filesb.soundon.fm/file/filesb/ep724.mp3',
    audioContentLength = 1024,
    audioBytes = new Uint8Array(1024),
    geminiHandler = null,
    savedPrompt = null,
    timers = { setTimeout, clearTimeout },
    envOverrides = {},
    dateImpl = Date
} = {}) {
    const calls = [];
    let handler;
    const env = {
        SUPABASE_URL: 'https://example.supabase.co',
        INVEST_SERVICE_ROLE_KEY: 'server-key',
        GEMINI_API_KEY: 'fake-gemini-key',
        ...envOverrides
    };
    const context = {
        Deno: {
            env: { get: key => env[key] },
            serve: value => { handler = value; }
        },
        AbortController,
        Date: dateImpl,
        Headers,
        Request,
        Response,
        Uint8Array,
        URL,
        clearTimeout: timers.clearTimeout,
        setTimeout: timers.setTimeout,
        console: { error() {} },
        fetch: async (url, options = {}) => {
            calls.push({ url: String(url), options });
            const target = String(url);
            if (target.endsWith('/auth/v1/user')) {
                return Response.json({ app_metadata: { access_role: role } });
            }
            if (target.endsWith('/rest/v1/rpc/site_session_is_current')) {
                return Response.json(sessionStatus === 200, { status: sessionStatus });
            }
            if (target.includes('/rest/v1/podcast_prompts?')) {
                const rows = typeof savedPrompt === 'string' && savedPrompt.length > 0
                    ? [{ content: savedPrompt }]
                    : [];
                return Response.json(rows, { status: 200 });
            }
            if (target.startsWith('https://www.youtube.com/oembed')) {
                return oembedStatus === 200
                    ? Response.json(oembedBody, { status: 200 })
                    : new Response('not found', { status: oembedStatus });
            }
            if (target.startsWith('https://www.youtube.com/watch?v=')) {
                return new Response(watchHtml, { status: 200, headers: { 'Content-Type': 'text/html' } });
            }
            if (target.startsWith('https://www.youtube.com/feeds/videos.xml?channel_id=')) {
                return new Response(rssXml, { status: 200, headers: { 'Content-Type': 'application/atom+xml' } });
            }
            if (target.startsWith('https://itunes.apple.com/lookup?')) {
                return Response.json(itunesBody, { status: 200 });
            }
            if (target.startsWith('https://rss.soundon.fm/') || target.startsWith('https://filesb.soundon.fm/')) {
                const resp = options.method === 'HEAD'
                    ? new Response(null, {
                        status: 200,
                        headers: { 'Content-Type': 'audio/mpeg', 'Content-Length': String(audioContentLength) }
                    })
                    : new Response(audioBytes, {
                        status: 200,
                        headers: { 'Content-Type': 'audio/mpeg', 'Content-Length': String(audioContentLength) }
                    });
                Object.defineProperty(resp, 'url', { value: audioFinalUrl });
                return resp;
            }
            if (target === 'https://generativelanguage.googleapis.com/upload/v1beta/files') {
                return new Response('{}', {
                    status: 200,
                    headers: { 'x-goog-upload-url': 'https://generativelanguage.googleapis.com/upload/v1beta/files?upload_id=mock-1' }
                });
            }
            if (target.startsWith('https://generativelanguage.googleapis.com/upload/v1beta/files?upload_id=')) {
                return Response.json({
                    file: {
                        name: 'files/mock-ep724',
                        uri: 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724',
                        mimeType: 'audio/mpeg',
                        state: 'ACTIVE'
                    }
                });
            }
            if (target === 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724' && options.method === 'DELETE') {
                return new Response('{}', { status: 200 });
            }
            if (target === 'https://generativelanguage.googleapis.com/v1beta/interactions' && options.method === 'POST') {
                if (typeof geminiHandler === 'function') {
                    return geminiHandler(target, options);
                }
                return Response.json({
                    id: 'int_mock_ep724',
                    model: 'gemini-4-helium',
                    status: 'in_progress'
                }, { status: 200 });
            }
            if (target.startsWith('https://generativelanguage.googleapis.com/v1beta/interactions/') && target.endsWith('/cancel') && options.method === 'POST') {
                if (typeof geminiHandler === 'function') {
                    return geminiHandler(target, options);
                }
                return Response.json({ id: 'int_mock_ep724', status: 'cancelled' }, { status: 200 });
            }
            if (target.startsWith('https://generativelanguage.googleapis.com/v1beta/interactions/') && options.method === 'GET') {
                if (typeof geminiHandler === 'function') {
                    return geminiHandler(target, options);
                }
                return Response.json({
                    id: 'int_mock_ep724',
                    model: 'gemini-4-helium',
                    status: 'completed',
                    steps: [
                        { type: 'thought', content: [{ type: 'thought', text: 'separate thought part' }] },
                        { type: 'model_output', content: [{ type: 'text', text: JSON.stringify(SAMPLE_GEMINI_RESULT) }] }
                    ],
                    usage: { input_tokens: 112000, output_tokens: 1850 }
                }, { status: 200 });
            }
            throw new Error(`unexpected fetch: ${target}`);
        }
    };
    vm.runInNewContext(edgeVmSource(edgeSource), context);
    return { handler, calls };
}

function makeRequest(body = { url: 'https://youtu.be/okDII8G-uvo?si=mWJlg_24r_h0GcrU' }, headers = {}) {
    return new Request('https://example.supabase.co/functions/v1/podcast-youtube-analyze', {
        method: 'POST',
        headers: {
            Authorization: 'Bearer admin-jwt',
            Origin: 'https://frank-invest.github.io',
            'Content-Type': 'application/json',
            ...headers
        },
        body: JSON.stringify(body)
    });
}

test('supabase/config.toml registers podcast-youtube-analyze with verify_jwt = true', () => {
    assert.match(configToml, /\[functions\.podcast-youtube-analyze\][\s\S]*?entrypoint\s*=\s*'\.\/functions\/podcast-youtube-analyze\/index\.js'[\s\S]*?verify_jwt\s*=\s*true/);
});

test('Edge Function enforces admin auth, session version, and YouTube / Apple Podcast URL whitelist', async () => {
    const viewer = createEdgeHarness({ role: 'holdings' });
    const forbidden = await viewer.handler(makeRequest());
    assert.equal(forbidden.status, 403);
    assert.equal(viewer.calls.length, 1);

    const stale = createEdgeHarness({ sessionStatus: 409 });
    const expired = await stale.handler(makeRequest());
    assert.equal(expired.status, 401);
    assert.equal((await expired.json()).error, 'site_permission_version_changed');

    const badUrl = createEdgeHarness();
    const rejected = await badUrl.handler(makeRequest({ url: 'https://evil.example.com/watch?v=okDII8G-uvo' }));
    assert.equal(rejected.status, 400);
    assert.equal((await rejected.json()).error, 'invalid_youtube_url');

    const httpUrl = await badUrl.handler(makeRequest({ url: 'http://youtu.be/okDII8G-uvo' }));
    assert.equal(httpUrl.status, 400);

    const podcastShowOnly = await badUrl.handler(makeRequest({
        url: 'https://podcasts.apple.com/tw/podcast/gooaye/id1500839292'
    }));
    assert.equal(podcastShowOnly.status, 400);
    assert.equal((await podcastShowOnly.json()).error, 'invalid_apple_podcast_url');
});

test('Edge Function rejects private/unavailable YouTube videos and unsafe Apple Podcast audio URLs before calling Gemini', async () => {
    const harness = createEdgeHarness({ oembedStatus: 404 });
    const response = await harness.handler(makeRequest());
    assert.equal(response.status, 422);
    assert.equal((await response.json()).error, 'youtube_unavailable');
    assert.equal(harness.calls.some(call => call.url.includes('/v1beta/interactions')), false);

    const privateAudioHarness = createEdgeHarness({
        audioFinalUrl: 'https://169.254.169.254/latest/meta-data'
    });
    const ssrfResp = await privateAudioHarness.handler(makeRequest({
        url: 'https://podcasts.apple.com/tw/podcast/ep724/id1500839292?i=1000808359453'
    }));
    assert.equal(ssrfResp.status, 422);
    assert.equal((await ssrfResp.json()).error, 'podcast_unavailable');
    assert.equal(privateAudioHarness.calls.some(call => call.url.includes('/v1beta/interactions')), false);
});

test('Edge Function Route A starts YouTube EP724 background interaction on Helium Medium and polls to completion', async () => {
    const harness = createEdgeHarness();
    const startResp = await harness.handler(makeRequest());
    assert.equal(startResp.status, 202);
    const started = await startResp.json();

    assert.equal(started.status, 'in_progress');
    assert.equal(started.interactionId, 'int_mock_ep724');
    assert.equal(started.time, '2026-12-19T15:30');
    assert.equal(started.episode, 'EP724');
    assert.equal(started.meta.sourceType, 'youtube');
    assert.equal(started.meta.videoId, 'okDII8G-uvo');
    assert.equal(started.meta.canonicalUrl, 'https://www.youtube.com/watch?v=okDII8G-uvo');
    assert.equal(started.meta.model, 'gemini-4-helium');
    assert.equal(started.meta.thinkingLevel, 'MEDIUM');
    assert.equal(started.meta.mediaMode, 'youtube_url');
    assert.equal(started.meta.durationSeconds, 3203);

    const startCall = harness.calls.find(call => call.url.endsWith('/v1beta/interactions') && call.options.method === 'POST');
    assert.ok(startCall);
    assert.equal(startCall.url.includes('key='), false, 'API key must not be placed in query string');
    assert.equal(startCall.options.headers['x-goog-api-key'], 'fake-gemini-key');
    const payload = JSON.parse(startCall.options.body);
    assert.equal(payload.model, 'gemini-4-helium');
    assert.equal(payload.background, true);
    assert.equal(payload.store, true);
    assert.deepEqual(payload.generation_config, { thinking_level: 'medium' });
    assert.deepEqual(payload.input[0], { type: 'video', uri: 'https://www.youtube.com/watch?v=okDII8G-uvo' });
    assert.equal(payload.response_format.mime_type, 'application/json');

    const pollResp = await harness.handler(makeRequest({
        action: 'poll',
        interactionId: started.interactionId
    }));
    assert.equal(pollResp.status, 200);
    const data = await pollResp.json();
    assert.equal(data.status, 'completed');
    assert.equal(data.episode, 'EP724');
    assert.match(data.analysis, /【核心主題與市場背景】/);
    assert.deepEqual(data.generated.targets, ['聯發科 (2454)', 'Broadcom (AVGO)']);
    assert.equal(data.generated.stance, '偏多');
    assert.equal(data.meta.promptTokens, 112000);
    assert.equal(data.meta.outputTokens, 1850);
});

test('Edge Function Route A keeps uploaded Apple Podcast audio alive during background run and deletes on poll completion or failure', async () => {
    const harness = createEdgeHarness();
    const startResp = await harness.handler(makeRequest({
        action: 'start',
        url: 'https://podcasts.apple.com/tw/podcast/ep724/id1500839292?i=1000808359453'
    }));
    assert.equal(startResp.status, 202);
    const started = await startResp.json();

    assert.equal(started.time, '2026-12-19T14:43');
    assert.equal(started.episode, 'EP724');
    assert.equal(started.uploadedFileName, 'files/mock-ep724');
    assert.equal(started.meta.sourceType, 'apple_podcast');
    assert.equal(started.meta.podcastId, '1500839292');
    assert.equal(started.meta.episodeId, '1000808359453');
    assert.equal(started.meta.timeSource, 'itunes');
    assert.equal(started.meta.mediaMode, 'audio_file');
    assert.equal(started.meta.durationSeconds, 3203);
    assert.equal(typeof started.meta.uploadMs, 'number');

    const startCall = harness.calls.find(call => call.url.endsWith('/v1beta/interactions') && call.options.method === 'POST');
    assert.ok(startCall);
    const payload = JSON.parse(startCall.options.body);
    assert.deepEqual(payload.input[0], {
        type: 'audio',
        uri: 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724',
        mime_type: 'audio/mpeg'
    });

    // start 成功進入背景時不可提前刪檔
    assert.equal(
        harness.calls.some(call => call.url === 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724' && call.options.method === 'DELETE'),
        false,
        'uploaded audio must remain available while background interaction is in progress'
    );

    // poll 完成後立即刪除暫存音檔
    const pollResp = await harness.handler(makeRequest({
        action: 'poll',
        interactionId: started.interactionId,
        uploadedFileName: started.uploadedFileName
    }));
    assert.equal(pollResp.status, 200);
    assert.ok(harness.calls.some(call =>
        call.url === 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724' && call.options.method === 'DELETE'));

    // start 階段失敗時立即清理暫存音檔
    const failHarness = createEdgeHarness({
        geminiHandler: () => Response.json({ error: { message: 'Forbidden' } }, { status: 403 })
    });
    const failResp = await failHarness.handler(makeRequest({
        url: 'https://podcasts.apple.com/tw/podcast/ep724/id1500839292?i=1000808359453'
    }));
    assert.equal(failResp.status, 502);
    assert.ok(failHarness.calls.some(call =>
        call.url === 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724' && call.options.method === 'DELETE'));
});

test('Edge Function fails fast on 429 daily quota without retrying, retries fast 503 at most once on Helium only, and validates cancel/poll params', async () => {
    const fastTimers = {
        setTimeout(callback, delay) {
            return setTimeout(callback, delay < 5000 ? 0 : delay);
        },
        clearTimeout
    };

    // 429 每日額度用完：立即停止（僅 1 次請求），回傳明確每日額度重置提示
    const dailyQuota = createEdgeHarness({
        timers: fastTimers,
        geminiHandler: () => Response.json({
            error: {
                message: 'You exceeded your current quota, limit: 20 GenerateRequestsPerDayPerProjectPerModel-FreeTier'
            }
        }, { status: 429 })
    });
    const rpdResp = await dailyQuota.handler(makeRequest());
    assert.equal(rpdResp.status, 429);
    const rpdData = await rpdResp.json();
    assert.equal(rpdData.error, 'gemini_daily_quota_exceeded');
    assert.match(rpdData.message, /16:00/);
    assert.equal(rpdData.diagnostics.attempts.length, 1, '429 must stop immediately without wasting quota');

    // 429 短時間 RPM：同樣只打 1 次
    const rpmQuota = createEdgeHarness({
        timers: fastTimers,
        geminiHandler: () => Response.json({
            error: { message: 'Resource exhausted: rate limit per minute' }
        }, { status: 429 })
    });
    const rpmResp = await rpmQuota.handler(makeRequest());
    assert.equal(rpmResp.status, 429);
    const rpmData = await rpmResp.json();
    assert.equal(rpmData.error, 'gemini_rate_limited');
    assert.equal(rpmData.diagnostics.attempts.length, 1);

    // start 階段遇快速 503：最多重試 1 次（共 2 次，皆為 gemini-4-helium）
    let calls503 = 0;
    const retry503 = createEdgeHarness({
        timers: fastTimers,
        geminiHandler: () => {
            calls503 += 1;
            if (calls503 === 1) {
                return Response.json({ error: { message: 'High demand' } }, { status: 503 });
            }
            return Response.json({ id: 'int_retry_ok', model: 'gemini-4-helium', status: 'in_progress' });
        }
    });
    const retryResp = await retry503.handler(makeRequest());
    assert.equal(retryResp.status, 202);
    const retryData = await retryResp.json();
    assert.deepEqual(
        retryData.meta.attempts.map(a => [a.model, a.status]),
        [['gemini-4-helium', 503], ['gemini-4-helium', 200]]
    );

    // 連續 503：最多 2 次即回 503，不混用非 Helium 模型
    const all503 = createEdgeHarness({
        timers: fastTimers,
        geminiHandler: () => Response.json({ error: { message: 'Unavailable' } }, { status: 503 })
    });
    const all503Resp = await all503.handler(makeRequest());
    assert.equal(all503Resp.status, 503);
    const all503Data = await all503Resp.json();
    assert.equal(all503Data.error, 'gemini_overloaded');
    assert.deepEqual(
        all503Data.diagnostics.attempts.map(a => a.model),
        ['gemini-4-helium', 'gemini-4-helium']
    );

    // poll / cancel 嚴格驗證 interactionId 與 uploadedFileName 防路徑注入
    const badPoll = await all503.handler(makeRequest({ action: 'poll', interactionId: '../bad/path' }));
    assert.equal(badPoll.status, 400);
    assert.equal((await badPoll.json()).error, 'invalid_interaction_id');

    const badFile = await all503.handler(makeRequest({ action: 'poll', interactionId: 'int_valid_1', uploadedFileName: '../etc/passwd' }));
    assert.equal(badFile.status, 400);
    assert.equal((await badFile.json()).error, 'invalid_file_name');

    // cancel 正常取消背景任務並刪檔
    const cancelHarness = createEdgeHarness();
    const cancelResp = await cancelHarness.handler(makeRequest({
        action: 'cancel',
        interactionId: 'int_mock_ep724',
        uploadedFileName: 'files/mock-ep724'
    }));
    assert.equal(cancelResp.status, 200);
    assert.ok(cancelHarness.calls.some(call => call.url.endsWith('/interactions/int_mock_ep724/cancel') && call.options.method === 'POST'));
    assert.ok(cancelHarness.calls.some(call => call.url.endsWith('/v1beta/files/mock-ep724') && call.options.method === 'DELETE'));
});

test('Edge Function restores newlines for flattened Markdown and supports legacy outputs array', async () => {
    const flattened = '### 1. 【核心主題與市場背景】 ' + '背景內容詳述。'.repeat(25)
        + ' ### 2. 【主要論點與邏輯推演】 ' + '論點推演詳述。'.repeat(25)
        + ' ### 4. 【Q&A 精華整理】 **Q1（聽眾甲）：問題** 回覆細節。 --- ### 5. 【總結與行動啟示】 **1. 紀律** 內容。';
    const flatHarness = createEdgeHarness({
        geminiHandler: () => Response.json({
            id: 'int_flat_1',
            model: 'gemini-4-helium',
            status: 'completed',
            outputs: [{
                type: 'text',
                text: JSON.stringify({ ...SAMPLE_GEMINI_RESULT, analysisMarkdown: flattened })
            }]
        })
    });
    const flatResp = await flatHarness.handler(makeRequest({ action: 'poll', interactionId: 'int_flat_1' }));
    assert.equal(flatResp.status, 200);
    const flatData = await flatResp.json();
    assert.ok(flatData.analysis.includes('\n\n### 2. 【主要論點與邏輯推演】'));
    assert.ok(flatData.analysis.includes('\n\n- **Q1（聽眾甲）：問題**'));

    // 401/403 立即失敗
    const authHarness = createEdgeHarness({
        geminiHandler: () => Response.json({ error: { message: 'API key invalid' } }, { status: 403 })
    });
    const authResp = await authHarness.handler(makeRequest());
    assert.equal(authResp.status, 502);
    const authData = await authResp.json();
    assert.equal(authData.error, 'gemini_auth_failed');
    assert.equal(authData.diagnostics.attempts.length, 1);
});

test('frontend podcast YouTube / Apple Podcast URL normalizer, Taiwan ticker parser, and form wiring contract', () => {
    // Syntax validation for site.js
    new vm.Script(siteSource, { filename: 'site.js' });

    const extractFn = name => {
        const start = siteSource.indexOf(`function ${name}(`);
        assert.notEqual(start, -1, `missing function ${name}`);
        let depth = 0;
        let inBody = false;
        for (let i = start; i < siteSource.length; i++) {
            if (siteSource[i] === '{') {
                depth += 1;
                inBody = true;
            } else if (siteSource[i] === '}') {
                depth -= 1;
                if (inBody && depth === 0) {
                    return siteSource.slice(start, i + 1);
                }
            }
        }
        throw new Error(`unterminated function ${name}`);
    };

    const helperContext = { URL, Date, Math, Set, Array, String, RegExp };
    const helpers = [
        'podcastPreviewSourceDate',
        'podcastPreviewCleanText',
        'podcastPreviewExtractLabel',
        'podcastPreviewSplitGeneratedList',
        'podcastPreviewGenerateAnalysis',
        'podcastPreviewNormalizeGenerated',
        'podcastPreviewNormalizeYouTubeUrl',
        'podcastPreviewNormalizeApplePodcastUrl',
        'podcastPreviewNormalizeMediaUrl'
    ].map(extractFn).join('\n');
    vm.runInNewContext(helpers, helperContext);

    assert.equal(
        helperContext.podcastPreviewNormalizeYouTubeUrl('https://youtu.be/okDII8G-uvo?si=mWJlg_24r_h0GcrU'),
        'https://www.youtube.com/watch?v=okDII8G-uvo'
    );
    assert.equal(
        helperContext.podcastPreviewNormalizeYouTubeUrl('https://www.youtube.com/live/okDII8G-uvo?feature=share'),
        'https://www.youtube.com/watch?v=okDII8G-uvo'
    );
    assert.equal(helperContext.podcastPreviewNormalizeYouTubeUrl('http://youtu.be/okDII8G-uvo'), null);
    assert.equal(helperContext.podcastPreviewNormalizeYouTubeUrl('https://example.com/watch?v=okDII8G-uvo'), null);

    assert.equal(
        helperContext.podcastPreviewNormalizeApplePodcastUrl('https://podcasts.apple.com/tw/podcast/ep724/id1500839292?i=1000808359453'),
        'https://podcasts.apple.com/tw/podcast/id1500839292?i=1000808359453'
    );
    assert.equal(
        helperContext.podcastPreviewNormalizeApplePodcastUrl('https://podcasts.apple.com/tw/podcast/gooaye/id1500839292'),
        null
    );
    assert.equal(
        helperContext.podcastPreviewNormalizeMediaUrl('https://podcasts.apple.com/tw/podcast/ep724/id1500839292?i=1000808359453'),
        'https://podcasts.apple.com/tw/podcast/id1500839292?i=1000808359453'
    );
    assert.equal(
        helperContext.podcastPreviewNormalizeMediaUrl('https://youtu.be/okDII8G-uvo?si=whZoLrYmqxMU7wfC'),
        'https://www.youtube.com/watch?v=okDII8G-uvo'
    );

    const parsed = helperContext.podcastPreviewGenerateAnalysis(SAMPLE_GEMINI_RESULT.analysisMarkdown);
    assert.ok(parsed.targets.includes('聯發科 (2454)'));
    assert.ok(parsed.targets.includes('Broadcom (AVGO)'));

    // Ensure form uses explicit data-podcast-field attributes rather than positional input indices
    assert.match(siteSource, /dataset\.podcastField = 'youtube-url'/);
    assert.match(siteSource, /dataset\.podcastField = 'time'/);
    assert.match(siteSource, /dataset\.podcastField = 'episode'/);
    assert.match(siteSource, /dataset\.podcastField = 'analysis'/);
    assert.match(siteSource, /\/functions\/v1\/podcast-youtube-analyze/);
    assert.match(siteSource, /canUsePodcastYouTubeAi\(\)/);
    assert.match(siteSource, /rawThinking === 'LOW' \? ' · Low'/);
    assert.match(cssSource, /\.podcast-preview-youtube-controls/);
});

test('Edge Function falls back to public YouTube channel RSS when watch page lacks publishDate and injects date into prompt', async () => {
    const harness = createEdgeHarness({
        watchHtml: '<html><body>consent interstitial without publish date</body></html>'
    });
    const response = await harness.handler(makeRequest());
    assert.equal(response.status, 202);
    const data = await response.json();
    assert.equal(data.time, '2026-12-19T15:30');
    assert.equal(data.meta.timeDetected, true);
    assert.ok(harness.calls.some(call => call.url.includes('feeds/videos.xml?channel_id=UC23rnlQU_qE3cec9x709peA')));
    const geminiCall = harness.calls.find(call => call.url.endsWith('/v1beta/interactions') && call.options.method === 'POST');
    const payload = JSON.parse(geminiCall.options.body);
    assert.match(payload.input[1].text, /發布日期（台北時間）：2026-12-19 15:30/);
});

test('60s notes background refresh and passive renderNotes must not wipe an open podcast import panel', () => {
    assert.match(
        siteSource,
        /podcastPreviewTabKey\(\) !== 'gooaye'\s*&& notesIsStale\(\)/
    );
    assert.match(
        siteSource,
        /podcastPreviewTabKey\(\) === 'gooaye'\s*&& !isPodcastPromptSection\(\)\s*&& podcastSourcesIsStale\(\)\s*&& !isPodcastImportPanelBusyOrOpen\(\)/
    );
    assert.match(
        siteSource,
        /const keepOpenImportPanel = isPodcastImportPanelBusyOrOpen\(\)\s*&& podcastPreview\.querySelector\('\.podcast-preview-import-panel:not\(\[hidden\]\)'\) !== null;/
    );
});

test('Gooaye keeps the parent selected and opens Prompt through its child navigation or the old URL', () => {
    const functions = [
        'podcastPreviewTabKey', 'isPodcastPromptSection', 'podcastPreviewMakeSubtabs',
        'podcastPreviewMakeSectionTabs'
    ].map(name => {
        const match = siteSource.match(new RegExp(`^function ${name}\\([^\\n]*\\) \\{[\\s\\S]*?^\\}`, 'm'));
        assert.ok(match, name);
        return match[0];
    });
    const element = (tag, className, textContent) => ({
        tag, className, textContent, children: [], attributes: {},
        append(child) { this.children.push(child); },
        setAttribute(key, value) { this.attributes[key] = value; }
    });
    const location = { search: '?notesTab=gooaye' };
    const changes = [];
    const { getTab, isPrompt, makeTabs, makeSections } = vm.runInNewContext(`
        ${functions.join('\n')}
        ({
            getTab: podcastPreviewTabKey, isPrompt: isPodcastPromptSection,
            makeTabs: () => podcastPreviewMakeSubtabs(podcastPreviewTabKey()),
            makeSections: podcastPreviewMakeSectionTabs
        });
    `, {
        URLSearchParams, window: { location }, canAccessPrivateNotes: () => true,
        PODCAST_NOTES_LOCAL_PREVIEW: false, podcastPreviewElement: element,
        podcastPreviewButton: (label, css, click) => ({ ...element('button', css, label), click }),
        podcastPreviewSetUrl: update => changes.push(update),
        podcastPromptStatusText: '', podcastPromptStatusTone: '',
        refreshPodcastPrompt: () => Promise.resolve(), state: { view: 'assets' },
        renderNotes() {}, renderSnapshotNote() {}, el: () => null
    });
    const parent = makeTabs().children;
    assert.deepEqual(parent.map(button => button.children[0].textContent),
        ['網站維護', '異常紀錄', '股癌', '私人筆記']);
    const sections = makeSections().children;
    assert.equal(sections[0].attributes['aria-pressed'], 'true');
    assert.equal(sections[1].textContent, '股癌 Prompt');
    sections[1].click();
    assert.equal(changes[0].notesTab, 'gooaye');
    assert.equal(changes[0].podcastSection, 'prompt');
    for (const search of ['?notesTab=gooaye&podcastSection=prompt', '?notesTab=gooaye-prompt']) {
        location.search = search;
        assert.equal(getTab(), 'gooaye');
        assert.equal(isPrompt(), true);
        assert.equal(makeTabs().children[2].attributes['aria-pressed'], 'true');
        const activeSections = makeSections().children;
        assert.equal(activeSections[1].attributes['aria-pressed'], 'true');
        activeSections[0].click();
        assert.equal(changes.at(-1).podcastSection, null);
    }
    location.search = '?notesTab=private&podcastSection=prompt';
    assert.equal(isPrompt(), false);
    assert.match(siteSource, /if \(podcastTab === 'gooaye'\) \{\s*podcastSubtabs\.append\(podcastPreviewMakeSectionTabs\(\)\)/);
});

test('Edge Function uses database-saved prompt, falls back to request prompt and default prompt, and rejects invalid prompts', async () => {
    const dbCustomPrompt = '你是資深半導體研究員，請聚焦 CoWoS 與 ASIC 供應鏈產能變化。';
    const dbHarness = createEdgeHarness({ savedPrompt: dbCustomPrompt });
    const dbResp = await dbHarness.handler(makeRequest({
        url: 'https://youtu.be/okDII8G-uvo',
        prompt: '這段應被資料庫最新版本覆蓋'
    }));
    assert.equal(dbResp.status, 202);
    const dbData = await dbResp.json();
    assert.equal(dbData.meta.promptSource, 'database');
    const dbGeminiCall = dbHarness.calls.find(call => call.url.endsWith('/v1beta/interactions') && call.options.method === 'POST');
    const dbPayload = JSON.parse(dbGeminiCall.options.body);
    assert.match(dbPayload.input[1].text, /你是資深半導體研究員，請聚焦 CoWoS 與 ASIC 供應鏈產能變化。/);

    const reqCustomPrompt = '請著重整理美股科技巨頭資本支出與台灣供應鏈受惠族群。';
    const reqHarness = createEdgeHarness({ savedPrompt: null });
    const reqResp = await reqHarness.handler(makeRequest({
        url: 'https://youtu.be/okDII8G-uvo',
        prompt: reqCustomPrompt
    }));
    assert.equal(reqResp.status, 202);
    const reqData = await reqResp.json();
    assert.equal(reqData.meta.promptSource, 'request');
    const reqGeminiCall = reqHarness.calls.find(call => call.url.endsWith('/v1beta/interactions') && call.options.method === 'POST');
    const reqPayload = JSON.parse(reqGeminiCall.options.body);
    assert.match(reqPayload.input[1].text, /請著重整理美股科技巨頭資本支出與台灣供應鏈受惠族群。/);

    const defaultHarness = createEdgeHarness({ savedPrompt: null });
    const defaultResp = await defaultHarness.handler(makeRequest({ url: 'https://youtu.be/okDII8G-uvo' }));
    assert.equal(defaultResp.status, 202);
    const defaultData = await defaultResp.json();
    assert.equal(defaultData.meta.promptSource, 'default');
    const defaultGeminiCall = defaultHarness.calls.find(call => call.url.endsWith('/v1beta/interactions') && call.options.method === 'POST');
    const defaultPayload = JSON.parse(defaultGeminiCall.options.body);
    assert.ok(defaultPayload.input[1].text.includes(EXPECTED_DEFAULT_GOOAYE_PROMPT));

    const overLimit = await defaultHarness.handler(makeRequest({
        url: 'https://youtu.be/okDII8G-uvo',
        prompt: '字'.repeat(4001)
    }));
    assert.equal(overLimit.status, 400);
    assert.equal((await overLimit.json()).error, 'prompt_too_long');

    const badType = await defaultHarness.handler(makeRequest({
        url: 'https://youtu.be/okDII8G-uvo',
        prompt: { text: 'bad' }
    }));
    assert.equal(badType.status, 400);
    assert.equal((await badType.json()).error, 'invalid_prompt');
});

test('gooaye-prompt tab HTML, CSS, JS default prompt, and migration 079 contract stay in sync', () => {
    assert.match(htmlSource, /id="podcast-prompt-layout"/);
    assert.match(htmlSource, /id="podcast-prompt-textarea"/);
    assert.match(htmlSource, /id="podcast-prompt-counter"/);
    assert.match(htmlSource, /id="podcast-prompt-save"/);
    assert.match(htmlSource, /id="podcast-prompt-reset"/);

    assert.match(siteSource, /const PODCAST_PROMPTS_TABLE = 'podcast_prompts';/);
    assert.match(siteSource, /prompt:\s*getSavedPodcastPrompt\(\)/);
    assert.match(cssSource, /\.podcast-prompt-card\s*\{/);
    assert.match(cssSource, /:root\[data-theme="dark"\] \.podcast-prompt-save-button\s*\{/);

    const promptConstMatch = siteSource.match(/const PODCAST_PROMPT_DEFAULT_GOOAYE = \[[\s\S]*?\]\.join\('\\n'\);/);
    assert.ok(promptConstMatch, 'missing PODCAST_PROMPT_DEFAULT_GOOAYE in site.js');
    const sitePromptValue = vm.runInNewContext(`${promptConstMatch[0]} PODCAST_PROMPT_DEFAULT_GOOAYE;`);
    assert.equal(sitePromptValue, EXPECTED_DEFAULT_GOOAYE_PROMPT);

    const edgePromptMatch = edgeSource.match(/const DEFAULT_GOOAYE_PROMPT = \[[\s\S]*?\]\.join\('\\n'\);/);
    assert.ok(edgePromptMatch, 'missing DEFAULT_GOOAYE_PROMPT in Edge Function');
    const edgePromptValue = vm.runInNewContext(`${edgePromptMatch[0]} DEFAULT_GOOAYE_PROMPT;`);
    assert.equal(edgePromptValue, EXPECTED_DEFAULT_GOOAYE_PROMPT);

    assert.match(promptMigrationSql, /create table if not exists public\.podcast_prompts/);
    assert.match(promptMigrationSql, /enable row level security/);
    assert.match(promptMigrationSql, /grant select on public\.podcast_prompts to anon, authenticated, invest_writer/);
    assert.match(promptMigrationSql, /'079_podcast_prompts\.sql'/);
    assert.ok(promptMigrationSql.replaceAll('\r\n', '\n').includes(EXPECTED_DEFAULT_GOOAYE_PROMPT));
});

test('Plan 2A: expireAuthSession defers kicking user off page while AI analysis or unsaved work is active', () => {
    const fnMatch = siteSource.match(/^function expireAuthSession\([^\n]*\) \{[\s\S]*?^\}/m);
    assert.ok(fnMatch, 'missing expireAuthSession');

    const events = [];
    const ctx = vm.createContext({
        loginAccount: { email: 'admin@example.com' },
        accessBarReady: true,
        blocking: true,
        clearAuthSession: () => events.push('clear'),
        applyEffectiveAccess: () => events.push('apply'),
        showAuthNotice: msg => events.push(['notice', msg]),
        renderAccessBar: () => events.push('renderAccessBar'),
        afterAccessChange: () => events.push('afterAccessChange'),
        hasActiveWorkBlockingRefresh: () => ctx.blocking
    });
    vm.runInContext(fnMatch[0], ctx);

    ctx.expireAuthSession('登入已失效，請重新登入。');
    assert.equal(events.includes('afterAccessChange'), false, 'must not kick user off active AI table');
    assert.ok(events.includes('renderAccessBar'));
    assert.ok(events.some(e => Array.isArray(e) && e[0] === 'notice' && e[1].includes('草稿已保留')));

    events.length = 0;
    ctx.blocking = false;
    ctx.expireAuthSession('登入已失效，請重新登入。');
    assert.ok(events.includes('afterAccessChange'), 'idle page should still run afterAccessChange');
});

test('Plan 2A: refreshAssetsIfDue re-checks assetsAreEditing after async refreshAssets completes', async () => {
    const fnMatch = siteSource.match(/^async function refreshAssetsIfDue\([^\n]*\) \{[\s\S]*?^\}/m);
    assert.ok(fnMatch, 'missing refreshAssetsIfDue');

    let editing = false;
    let renders = 0;
    let resolveRefresh;
    const ctx = vm.createContext({
        state: { view: 'assets' },
        document: { hidden: false },
        assetsAreStale: () => true,
        assetsAreEditing: () => editing,
        refreshAssets: () => new Promise(resolve => { resolveRefresh = resolve; }),
        renderAssetsDashboard: () => { renders += 1; }
    });
    vm.runInContext(fnMatch[0], ctx);

    const pending = ctx.refreshAssetsIfDue();
    editing = true; // User picked a screenshot and started AI OCR while refreshAssets was in-flight
    resolveRefresh();
    await pending;
    assert.equal(renders, 0, 'must not re-render assets dashboard after editing/OCR started mid-refresh');
});

test('Plan 2A: podcast localStorage draft persistence, pending update banner, non-destructive notice close, and beforeunload guard', async () => {
    const extractBlock = pattern => {
        const match = siteSource.match(pattern);
        assert.ok(match, `missing ${pattern}`);
        return match[0];
    };
    const store = new Map();
    const ctx = vm.createContext({
        PODCAST_IMPORT_DRAFT_KEY: 'invest.podcast.gooaye.import-draft.v1',
        PODCAST_NOTES_LOCAL_PREVIEW: false,
        podcastYouTubeActiveJob: null,
        localStorage: {
            getItem: key => (store.has(key) ? store.get(key) : null),
            setItem: (key, val) => store.set(key, String(val)),
            removeItem: key => store.delete(key)
        }
    });
    vm.runInContext([
        extractBlock(/^function readPodcastImportDraft\([\s\S]*?^\}/m),
        extractBlock(/^function writePodcastImportDraft\([\s\S]*?^\}/m),
        extractBlock(/^function clearPodcastImportDraft\([\s\S]*?^\}/m)
    ].join('\n'), ctx);

    assert.equal(ctx.readPodcastImportDraft(), null);
    ctx.writePodcastImportDraft({
        editingId: '',
        rows: [{ youtubeUrl: 'https://youtu.be/okDII8G-uvo', time: '2026-12-19T15:30', episode: 'EP724', analysis: '深度報告' }],
        activeJob: { interactionId: 'int_ep724', uploadedFileName: 'files/ep724', rowIndex: 0, url: 'https://youtu.be/okDII8G-uvo', startedAt: 1000 }
    });
    const restored = ctx.readPodcastImportDraft();
    assert.equal(restored.rows.length, 1);
    assert.equal(restored.rows[0].episode, 'EP724');
    assert.equal(restored.activeJob.interactionId, 'int_ep724');
    assert.equal(restored.activeJob.uploadedFileName, 'files/ep724');

    ctx.clearPodcastImportDraft();
    assert.equal(ctx.readPodcastImportDraft(), null);

    // reloadIfStale shows pending banner instead of reloading when blocked by isCurrent() === false
    let bannerVersion = null;
    const reloads = [];
    const reloadCtx = vm.createContext({
        version: 'old',
        URL,
        location: { href: 'https://frank-invest.github.io/', replace: url => reloads.push(url) },
        fetchJsonWithRetry: async () => ({ version: 'new-v2' }),
        showPendingSiteUpdateBanner: v => { bannerVersion = v; }
    });
    vm.runInContext(extractBlock(/^async function reloadIfStale\([\s\S]*?^\}/m), reloadCtx);
    const didReload = await reloadCtx.reloadIfStale(() => false);
    assert.equal(didReload, false);
    assert.deepEqual(reloads, []);
    assert.equal(bannerVersion, 'new-v2');

    // Contract checks: notice close removes only itself, beforeunload is wired, manual refresh button confirms
    assert.match(siteSource, /podcastPreviewNotice = '';\s*notice\.remove\(\);/);
    assert.match(siteSource, /window\.addEventListener\('beforeunload', event => \{\s*if \(hasActiveWorkBlockingRefresh\(\)\)/);
    assert.match(siteSource, /if \(hasActiveWorkBlockingRefresh\(\)\s*&& !window\.confirm\(/);
    assert.match(siteSource, /if \(state\.view === 'assets' && !assetsAreEditing\(\)\)/);
    assert.match(cssSource, /\.site-update-pending-banner\s*\{/);
});
