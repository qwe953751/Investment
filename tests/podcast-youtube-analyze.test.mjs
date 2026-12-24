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
            if (target.includes(':generateContent')) {
                if (typeof geminiHandler === 'function') {
                    return geminiHandler(target, options);
                }
                return Response.json({
                    candidates: [{ content: { parts: [
                        { thought: true, text: 'separate thought part' },
                        { text: JSON.stringify(SAMPLE_GEMINI_RESULT) }
                    ] } }],
                    usageMetadata: { promptTokenCount: 112000, candidatesTokenCount: 1850 }
                });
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
    assert.equal(harness.calls.some(call => call.url.includes(':generateContent')), false);

    const privateAudioHarness = createEdgeHarness({
        audioFinalUrl: 'https://169.254.169.254/latest/meta-data'
    });
    const ssrfResp = await privateAudioHarness.handler(makeRequest({
        url: 'https://podcasts.apple.com/tw/podcast/ep724/id1500839292?i=1000808359453'
    }));
    assert.equal(ssrfResp.status, 422);
    assert.equal((await ssrfResp.json()).error, 'podcast_unavailable');
    assert.equal(privateAudioHarness.calls.some(call => call.url.includes(':generateContent')), false);
});

test('Edge Function parses YouTube EP724 metadata, uses sampled fps=0.05 without broken transcript mode, and calls Helium Medium first', async () => {
    const harness = createEdgeHarness();
    const response = await harness.handler(makeRequest());
    assert.equal(response.status, 200);
    const data = await response.json();

    assert.equal(data.time, '2026-12-19T15:30');
    assert.equal(data.episode, 'EP724');
    assert.match(data.analysis, /【核心主題與市場背景】/);
    assert.deepEqual(data.generated.targets, ['聯發科 (2454)', 'Broadcom (AVGO)']);
    assert.equal(data.generated.stance, '偏多');
    assert.equal(data.meta.sourceType, 'youtube');
    assert.equal(data.meta.videoId, 'okDII8G-uvo');
    assert.equal(data.meta.canonicalUrl, 'https://www.youtube.com/watch?v=okDII8G-uvo');
    assert.equal(data.meta.model, 'gemini-4-helium');
    assert.equal(data.meta.thinkingLevel, 'MEDIUM');
    assert.equal(data.meta.mediaMode, 'sampled');
    assert.equal(data.meta.durationSeconds, 3203);

    const geminiCall = harness.calls.find(call => call.url.includes(':generateContent'));
    assert.ok(geminiCall);
    assert.match(geminiCall.url, /\/models\/gemini-4-helium:generateContent$/);
    assert.equal(geminiCall.url.includes('key='), false, 'API key must not be placed in query string');
    assert.equal(geminiCall.options.headers['x-goog-api-key'], 'fake-gemini-key');
    const payload = JSON.parse(geminiCall.options.body);
    assert.equal(payload.contents[0].parts[0].fileData.fileUri, 'https://www.youtube.com/watch?v=okDII8G-uvo');
    assert.equal(payload.contents[0].parts[0].mediaProcessing, undefined);
    assert.deepEqual(payload.contents[0].parts[0].videoMetadata, { fps: 0.05 });
    assert.equal(payload.generationConfig.mediaResolution, 'MEDIA_RESOLUTION_LOW');
    assert.deepEqual(payload.generationConfig.thinkingConfig, { thinkingLevel: 'MEDIUM' });
    assert.equal(payload.generationConfig.responseMimeType, 'application/json');
});

test('Edge Function parses Apple Podcast EP724, streams MP3 to Gemini File API, and always deletes temporary file', async () => {
    const harness = createEdgeHarness();
    const response = await harness.handler(makeRequest({
        url: 'https://podcasts.apple.com/tw/podcast/ep724/id1500839292?i=1000808359453'
    }));
    assert.equal(response.status, 200);
    const data = await response.json();

    assert.equal(data.time, '2026-12-19T14:43');
    assert.equal(data.episode, 'EP724');
    assert.equal(data.meta.sourceType, 'apple_podcast');
    assert.equal(data.meta.podcastId, '1500839292');
    assert.equal(data.meta.episodeId, '1000808359453');
    assert.equal(data.meta.timeSource, 'itunes');
    assert.equal(data.meta.mediaMode, 'audio_file');
    assert.equal(data.meta.durationSeconds, 3203);
    assert.equal(typeof data.meta.uploadMs, 'number');

    const geminiCall = harness.calls.find(call => call.url.includes(':generateContent'));
    assert.ok(geminiCall);
    const payload = JSON.parse(geminiCall.options.body);
    assert.equal(payload.contents[0].parts[0].fileData.fileUri, 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724');
    assert.equal(payload.contents[0].parts[0].fileData.mimeType, 'audio/mpeg');
    assert.equal(payload.contents[0].parts[0].videoMetadata, undefined);
    assert.equal(payload.generationConfig.mediaResolution, undefined);

    const deleteCall = harness.calls.find(call =>
        call.url === 'https://generativelanguage.googleapis.com/v1beta/files/mock-ep724' && call.options.method === 'DELETE');
    assert.ok(deleteCall, 'temporary Gemini audio file must be deleted in finally');

    // Verify cleanup also runs when Gemini fails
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

test('Edge Function falls back from overloaded Helium Medium to Helium Low / Alias within 2-minute budget', async () => {
    const fastTimers = {
        setTimeout(callback, delay) {
            return setTimeout(callback, delay < 5000 ? 0 : delay);
        },
        clearTimeout
    };

    // Case 1: Helium Medium 503 -> Helium Low succeeds
    let call1 = 0;
    const case1 = createEdgeHarness({
        timers: fastTimers,
        geminiHandler: () => {
            call1 += 1;
            if (call1 === 1) {
                return Response.json({ error: { message: 'High demand' } }, { status: 503 });
            }
            return Response.json({
                candidates: [{ content: { parts: [{ text: JSON.stringify(SAMPLE_GEMINI_RESULT) }] } }]
            });
        }
    });
    const resp1 = await case1.handler(makeRequest());
    assert.equal(resp1.status, 200);
    const data1 = await resp1.json();
    assert.equal(data1.meta.model, 'gemini-4-helium');
    assert.equal(data1.meta.thinkingLevel, 'LOW');
    assert.deepEqual(
        data1.meta.attempts.map(a => [a.model, a.thinkingLevel, a.status]),
        [
            ['gemini-4-helium', 'MEDIUM', 503],
            ['gemini-4-helium', 'LOW', 200]
        ]
    );

    // Case 2: Helium Medium 503 -> Helium Low 503 -> gemini-helium Low succeeds
    let callCount = 0;
    const case2 = createEdgeHarness({
        timers: fastTimers,
        geminiHandler: (_url, options) => {
            callCount += 1;
            const payload = JSON.parse(options.body);
            if (callCount <= 2) {
                return Response.json({ error: { message: 'High demand' } }, { status: 503 });
            }
            assert.equal(payload.generationConfig.thinkingConfig.thinkingLevel, 'LOW');
            return Response.json({
                candidates: [{ content: { parts: [{ text: JSON.stringify(SAMPLE_GEMINI_RESULT) }] } }]
            });
        }
    });
    const resp2 = await case2.handler(makeRequest());
    assert.equal(resp2.status, 200);
    const data2 = await resp2.json();
    assert.equal(data2.meta.model, 'gemini-helium');
    assert.equal(data2.meta.thinkingLevel, 'LOW');
    assert.deepEqual(
        data2.meta.attempts.map(a => [a.model, a.thinkingLevel, a.status]),
        [
            ['gemini-4-helium', 'MEDIUM', 503],
            ['gemini-4-helium', 'LOW', 503],
            ['gemini-helium', 'LOW', 200]
        ]
    );
});

test('Edge Function retries incompatible sampled video options with default mode and fails fast on 401/403', async () => {
    const harness = createEdgeHarness({
        geminiHandler: (_url, options) => {
            const payload = JSON.parse(options.body);
            if (payload.contents[0].parts[0].videoMetadata) {
                return Response.json(
                    { error: { message: 'Invalid JSON payload received. Unknown name "videoMetadata"' } },
                    { status: 400 }
                );
            }
            return Response.json({
                candidates: [{ content: { parts: [{ text: JSON.stringify(SAMPLE_GEMINI_RESULT) }] } }]
            });
        }
    });

    const response = await harness.handler(makeRequest());
    assert.equal(response.status, 200);
    const data = await response.json();
    assert.deepEqual(
        data.meta.attempts.map(attempt => [attempt.status, attempt.mediaMode]),
        [[400, 'sampled'], [200, 'default']]
    );

    const authHarness = createEdgeHarness({
        geminiHandler: () => Response.json({ error: { message: 'API key invalid' } }, { status: 403 })
    });
    const authResp = await authHarness.handler(makeRequest());
    assert.equal(authResp.status, 502);
    const authData = await authResp.json();
    assert.equal(authData.error, 'gemini_auth_failed');
    assert.equal(authData.diagnostics.attempts.length, 1);
});

test('Edge Function reports 503 when every ladder step is overloaded and restores newlines for flattened Markdown', async () => {
    const fastTimers = {
        setTimeout(callback, delay) {
            return setTimeout(callback, delay < 5000 ? 0 : delay);
        },
        clearTimeout
    };

    const overloaded = createEdgeHarness({
        timers: fastTimers,
        geminiHandler: () => Response.json({ error: { message: 'Unavailable' } }, { status: 503 })
    });
    const overResp = await overloaded.handler(makeRequest());
    assert.equal(overResp.status, 503);
    const overData = await overResp.json();
    assert.equal(overData.error, 'gemini_overloaded');
    // 只用 Helium 系列：全部過載時直接回報 503，不改用 gemini-4-hydrogen（2026-12-24 移除）。
    assert.deepEqual(
        overData.diagnostics.attempts.map(a => [a.model, a.thinkingLevel]),
        [
            ['gemini-4-helium', 'MEDIUM'],
            ['gemini-4-helium', 'LOW'],
            ['gemini-helium', 'LOW'],
            ['gemini-4-helium', 'LOW']
        ]
    );

    const flattened = '### 1. 【核心主題與市場背景】 ' + '背景內容詳述。'.repeat(25)
        + ' ### 2. 【主要論點與邏輯推演】 ' + '論點推演詳述。'.repeat(25)
        + ' ### 4. 【Q&A 精華整理】 **Q1（聽眾甲）：問題** 回覆細節。 --- ### 5. 【總結與行動啟示】 **1. 紀律** 內容。';
    const flatHarness = createEdgeHarness({
        geminiHandler: () => Response.json({
            candidates: [{
                content: {
                    parts: [{
                        text: JSON.stringify({ ...SAMPLE_GEMINI_RESULT, analysisMarkdown: flattened })
                    }]
                }
            }]
        })
    });
    const flatResp = await flatHarness.handler(makeRequest());
    assert.equal(flatResp.status, 200);
    const flatData = await flatResp.json();
    assert.ok(flatData.analysis.includes('\n\n### 2. 【主要論點與邏輯推演】'));
    assert.ok(flatData.analysis.includes('\n\n- **Q1（聽眾甲）：問題**'));

    // Verify slow upload / elapsed time skips Helium Medium when remaining budget < 68s and jumps straight to Helium Low
    let fakeNow = 1_700_000_000_000;
    const FakeDate = class extends Date {
        static now() { return fakeNow; }
    };
    let stepCalls = 0;
    const budgetHarness = createEdgeHarness({
        dateImpl: FakeDate,
        timers: fastTimers,
        geminiHandler: (_url, options) => {
            stepCalls += 1;
            const payload = JSON.parse(options.body);
            if (stepCalls === 1) {
                // First attempt is Helium Medium; simulate 50s elapsed -> remaining 65s
                fakeNow += 50_000;
                assert.equal(payload.generationConfig.thinkingConfig.thinkingLevel, 'MEDIUM');
                return Response.json({ error: { message: 'High demand' } }, { status: 503 });
            }
            assert.equal(payload.generationConfig.thinkingConfig.thinkingLevel, 'LOW');
            return Response.json({
                candidates: [{ content: { parts: [{ text: JSON.stringify(SAMPLE_GEMINI_RESULT) }] } }]
            });
        }
    });
    const budgetResp = await budgetHarness.handler(makeRequest());
    assert.equal(budgetResp.status, 200);
    const budgetData = await budgetResp.json();
    assert.equal(budgetData.meta.model, 'gemini-4-helium');
    assert.equal(budgetData.meta.thinkingLevel, 'LOW');
    assert.deepEqual(
        budgetData.meta.attempts.map(a => [a.model, a.thinkingLevel, a.status]),
        [
            ['gemini-4-helium', 'MEDIUM', 503],
            ['gemini-4-helium', 'LOW', 200]
        ]
    );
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
    assert.equal(response.status, 200);
    const data = await response.json();
    assert.equal(data.time, '2026-12-19T15:30');
    assert.equal(data.meta.timeDetected, true);
    assert.ok(harness.calls.some(call => call.url.includes('feeds/videos.xml?channel_id=UC23rnlQU_qE3cec9x709peA')));
    const geminiCall = harness.calls.find(call => call.url.includes(':generateContent'));
    const payload = JSON.parse(geminiCall.options.body);
    assert.match(payload.contents[0].parts[1].text, /發布日期（台北時間）：2026-12-19 15:30/);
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
    assert.equal(dbResp.status, 200);
    const dbData = await dbResp.json();
    assert.equal(dbData.meta.promptSource, 'database');
    const dbGeminiCall = dbHarness.calls.find(call => call.url.includes(':generateContent'));
    const dbPayload = JSON.parse(dbGeminiCall.options.body);
    assert.match(dbPayload.contents[0].parts[1].text, /你是資深半導體研究員，請聚焦 CoWoS 與 ASIC 供應鏈產能變化。/);

    const reqCustomPrompt = '請著重整理美股科技巨頭資本支出與台灣供應鏈受惠族群。';
    const reqHarness = createEdgeHarness({ savedPrompt: null });
    const reqResp = await reqHarness.handler(makeRequest({
        url: 'https://youtu.be/okDII8G-uvo',
        prompt: reqCustomPrompt
    }));
    assert.equal(reqResp.status, 200);
    const reqData = await reqResp.json();
    assert.equal(reqData.meta.promptSource, 'request');
    const reqGeminiCall = reqHarness.calls.find(call => call.url.includes(':generateContent'));
    const reqPayload = JSON.parse(reqGeminiCall.options.body);
    assert.match(reqPayload.contents[0].parts[1].text, /請著重整理美股科技巨頭資本支出與台灣供應鏈受惠族群。/);

    const defaultHarness = createEdgeHarness({ savedPrompt: null });
    const defaultResp = await defaultHarness.handler(makeRequest({ url: 'https://youtu.be/okDII8G-uvo' }));
    assert.equal(defaultResp.status, 200);
    const defaultData = await defaultResp.json();
    assert.equal(defaultData.meta.promptSource, 'default');
    const defaultGeminiCall = defaultHarness.calls.find(call => call.url.includes(':generateContent'));
    const defaultPayload = JSON.parse(defaultGeminiCall.options.body);
    assert.ok(defaultPayload.contents[0].parts[1].text.includes(EXPECTED_DEFAULT_GOOAYE_PROMPT));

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
