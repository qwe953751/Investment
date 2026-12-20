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

function createEdgeHarness({
    role = 'admin',
    sessionStatus = 200,
    oembedStatus = 200,
    oembedBody = { title: 'EP724 | 🌧', author_name: 'Gooaye 股癌', author_url: 'https://www.youtube.com/@Gooaye' },
    watchHtml = '<html><head><meta itemprop="uploadDate" content="2026-12-18T23:30:22-08:00"></head><body>"publishDate":"2026-12-18T23:30:22-08:00","lengthSeconds":"3203"</body></html>',
    rssXml = '<feed><entry><yt:videoId>okDII8G-uvo</yt:videoId><published>2026-12-19T07:30:22+00:00</published></entry></feed>',
    modelsList = [
        { name: 'models/gemini-3.8-flash-tts', supportedGenerationMethods: ['generateContent'] },
        { name: 'models/gemini-3.8-flash', supportedGenerationMethods: ['generateContent'] },
        { name: 'models/gemini-3.6-flash', supportedGenerationMethods: ['generateContent'] },
        { name: 'models/gemini-2.5-flash-lite', supportedGenerationMethods: ['generateContent'] }
    ],
    geminiHandler = null,
    envOverrides = {}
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
        Date,
        Headers,
        Request,
        Response,
        URL,
        clearTimeout,
        setTimeout,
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
            if (target.includes('/v1beta/models?')) {
                return Response.json({ models: modelsList });
            }
            if (target.includes(':generateContent')) {
                if (typeof geminiHandler === 'function') {
                    return geminiHandler(target, options);
                }
                return Response.json({
                    candidates: [{ content: { parts: [{ text: JSON.stringify(SAMPLE_GEMINI_RESULT) }] } }],
                    usageMetadata: { promptTokenCount: 112000, candidatesTokenCount: 1850 }
                });
            }
            throw new Error(`unexpected fetch: ${target}`);
        }
    };
    vm.runInNewContext(edgeVmSource(edgeSource), context);
    return { handler, calls };
}

function makeRequest(body = { url: 'https://youtu.be/okDII8G-uvo?si=NsG8aDt7sbEzqciP' }, headers = {}) {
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

test('Edge Function enforces admin auth, session version, and YouTube URL whitelist', async () => {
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
});

test('Edge Function rejects private or unavailable YouTube videos before calling Gemini', async () => {
    const harness = createEdgeHarness({ oembedStatus: 404 });
    const response = await harness.handler(makeRequest());
    assert.equal(response.status, 422);
    assert.equal((await response.json()).error, 'youtube_unavailable');
    assert.equal(harness.calls.some(call => call.url.includes(':generateContent')), false);
});

test('Edge Function parses EP724 metadata, converts to Taipei time, and calls Gemini via header key', async () => {
    const harness = createEdgeHarness();
    const response = await harness.handler(makeRequest());
    assert.equal(response.status, 200);
    const data = await response.json();

    assert.equal(data.time, '2026-12-19T15:30');
    assert.equal(data.episode, 'EP724');
    assert.match(data.analysis, /【核心主題與市場背景】/);
    assert.deepEqual(data.generated.targets, ['聯發科 (2454)', 'Broadcom (AVGO)']);
    assert.equal(data.generated.stance, '偏多');
    assert.equal(data.meta.videoId, 'okDII8G-uvo');
    assert.equal(data.meta.canonicalUrl, 'https://www.youtube.com/watch?v=okDII8G-uvo');
    assert.equal(data.meta.model, 'gemini-3.8-flash');
    assert.equal(data.meta.durationSeconds, 3203);

    const geminiCall = harness.calls.find(call => call.url.includes(':generateContent'));
    assert.ok(geminiCall);
    assert.equal(geminiCall.url.includes('key='), false, 'API key must not be placed in query string');
    assert.equal(geminiCall.options.headers['x-goog-api-key'], 'fake-gemini-key');
    const payload = JSON.parse(geminiCall.options.body);
    assert.equal(payload.contents[0].parts[0].fileData.fileUri, 'https://www.youtube.com/watch?v=okDII8G-uvo');
    assert.equal(payload.contents[0].parts[0].videoMetadata.fps, 0.1);
    assert.equal(payload.generationConfig.mediaResolution, 'MEDIA_RESOLUTION_LOW');
    assert.equal(payload.generationConfig.responseMimeType, 'application/json');
});

test('Edge Function retries without videoMetadata/mediaResolution on 400 and falls back on 429/404', async () => {
    const seen = [];
    const harness = createEdgeHarness({
        geminiHandler: (url, options) => {
            const payload = JSON.parse(options.body);
            const hasLowOpts = Boolean(payload.contents[0].parts[0].videoMetadata);
            seen.push({ url, hasLowOpts });
            if (url.includes('gemini-3.8-flash') && hasLowOpts) {
                return Response.json(
                    { error: { message: 'Invalid JSON payload received. Unknown name "videoMetadata"' } },
                    { status: 400 }
                );
            }
            if (url.includes('gemini-3.8-flash') && !hasLowOpts) {
                return Response.json({ error: { message: 'Quota exceeded' } }, { status: 429 });
            }
            return Response.json({
                candidates: [{ content: { parts: [{ text: JSON.stringify(SAMPLE_GEMINI_RESULT) }] } }]
            });
        }
    });

    const response = await harness.handler(makeRequest());
    assert.equal(response.status, 200);
    const data = await response.json();
    assert.equal(data.meta.model, 'gemini-3.6-flash');
    assert.equal(seen.length, 3);
    assert.equal(seen[0].hasLowOpts, true);
    assert.equal(seen[1].hasLowOpts, false);
    assert.match(seen[2].url, /gemini-3\.6-flash:generateContent$/);
});

test('frontend podcast YouTube URL normalizer, Taiwan ticker parser, and form wiring contract', () => {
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
        'podcastPreviewNormalizeYouTubeUrl'
    ].map(extractFn).join('\n');
    vm.runInNewContext(helpers, helperContext);

    assert.equal(
        helperContext.podcastPreviewNormalizeYouTubeUrl('https://youtu.be/okDII8G-uvo?si=NsG8aDt7sbEzqciP'),
        'https://www.youtube.com/watch?v=okDII8G-uvo'
    );
    assert.equal(
        helperContext.podcastPreviewNormalizeYouTubeUrl('https://www.youtube.com/live/okDII8G-uvo?feature=share'),
        'https://www.youtube.com/watch?v=okDII8G-uvo'
    );
    assert.equal(helperContext.podcastPreviewNormalizeYouTubeUrl('http://youtu.be/okDII8G-uvo'), null);
    assert.equal(helperContext.podcastPreviewNormalizeYouTubeUrl('https://example.com/watch?v=okDII8G-uvo'), null);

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
    // 60s refreshNotes must skip gooaye tab and guard against open/analyzing import panel
    assert.match(
        siteSource,
        /podcastPreviewTabKey\(\) !== 'gooaye'\s*&& notesIsStale\(\)/
    );
    assert.match(
        siteSource,
        /podcastPreviewTabKey\(\) === 'gooaye'\s*&& podcastSourcesIsStale\(\)\s*&& !isPodcastImportPanelBusyOrOpen\(\)/
    );
    // Passive renderNotes must keep an already-mounted open import panel intact
    assert.match(
        siteSource,
        /const keepOpenImportPanel = !podcastPreview\.hidden\s*&& isPodcastImportPanelBusyOrOpen\(\)\s*&& podcastPreview\.querySelector\('\.podcast-preview-import-panel:not\(\[hidden\]\)'\) !== null;/
    );
});
