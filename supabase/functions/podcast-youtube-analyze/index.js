import { siteSessionIsCurrent } from '../_shared/site-session.js';

// 最高權限管理員送出公開 YouTube 連結後，由伺服器端代理呼叫 Gemini API
// 並擷取影片標題與發布時間，回傳「筆記 > 股癌」匯入表單所需的預填資料。
const SUPABASE_URL = Deno.env.get('SUPABASE_URL') ?? '';
const SERVICE_KEY = Deno.env.get('INVEST_SERVICE_ROLE_KEY') ?? Deno.env.get('SUPABASE_SERVICE_ROLE_KEY') ?? '';
const GEMINI_API_KEY = Deno.env.get('GEMINI_API_KEY') ?? '';
const GEMINI_PODCAST_MODEL = (Deno.env.get('GEMINI_PODCAST_MODEL') ?? '').trim();

const GEMINI_API_BASE = 'https://generativelanguage.googleapis.com/v1beta';
const ALLOWED_ORIGINS = new Set([
    'https://frank-invest.github.io',
    'http://localhost:5000', 'http://localhost:5173',
    'http://127.0.0.1:5000', 'http://127.0.0.1:5173'
]);
const YOUTUBE_HOSTS = new Set([
    'youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com',
    'youtu.be', 'www.youtu.be'
]);
const KNOWN_CHANNEL_IDS_BY_HANDLE = {
    '@gooaye': 'UC23rnlQU_qE3cec9x709peA'
};
const YOUTUBE_BROWSER_HEADERS = {
    'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36',
    'Accept-Language': 'zh-TW,zh;q=0.9,en;q=0.8',
    Cookie: 'CONSENT=YES+cb.20210328-17-p0.en+FX+999; SOCS=CAI'
};
const FALLBACK_FLASH_MODELS = [
    'gemini-3.8-flash',
    'gemini-3.8-flash-lite',
    'gemini-3.6-flash',
    'gemini-2.5-flash-lite'
];
const VALID_STANCES = new Set(['偏多', '偏空', '待驗證', '中性']);
const TOTAL_GEMINI_BUDGET_MS = 130_000;
const PER_MODEL_TIMEOUT_MS = 45_000;
const MODEL_LIST_CACHE_MS = 30 * 60 * 1000;
const PODCAST_PROMPT_KEY = 'gooaye';
const PODCAST_PROMPT_MAX_LENGTH = 4000;
const DEFAULT_GOOAYE_PROMPT = [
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

let cachedModels = null;
let cachedModelsAt = 0;

function json(request, status, body) {
    const origin = request.headers.get('origin') ?? '';
    return new Response(JSON.stringify(body), {
        status,
        headers: {
            'Content-Type': 'application/json; charset=utf-8',
            'Access-Control-Allow-Origin': ALLOWED_ORIGINS.has(origin) ? origin : 'https://frank-invest.github.io',
            'Access-Control-Allow-Headers': 'authorization, apikey, content-type',
            'Access-Control-Allow-Methods': 'POST, OPTIONS',
            Vary: 'Origin'
        }
    });
}

function normalizeYouTubeUrl(raw) {
    if (typeof raw !== 'string') return null;
    const trimmed = raw.trim();
    if (!trimmed || trimmed.length > 2048) return null;

    let parsed;
    try {
        parsed = new URL(trimmed);
    } catch {
        return null;
    }

    const host = parsed.hostname.toLowerCase();
    if (parsed.protocol !== 'https:' || parsed.username || parsed.password || parsed.port || !YOUTUBE_HOSTS.has(host)) {
        return null;
    }

    const path = parsed.pathname.replace(/\/+$/, '');
    let videoId = '';
    if (host === 'youtu.be' || host === 'www.youtu.be') {
        const match = path.match(/^\/([A-Za-z0-9_-]{11})$/);
        videoId = match ? match[1] : '';
    } else if (path === '/watch') {
        videoId = parsed.searchParams.get('v') ?? '';
    } else {
        const match = path.match(/^\/(?:live|shorts|embed)\/([A-Za-z0-9_-]{11})$/);
        videoId = match ? match[1] : '';
    }

    if (!/^[A-Za-z0-9_-]{11}$/.test(videoId)) return null;
    return {
        videoId,
        canonicalUrl: `https://www.youtube.com/watch?v=${videoId}`
    };
}

function extractEpisodeFromText(text) {
    const value = String(text ?? '');
    const epMatch = value.match(/(?:^|[\s|｜【(\[（])EP\s*\.?\s*(\d{1,5})\b/i)
        ?? value.match(/\bEP\s*\.?\s*(\d{1,5})\b/i);
    if (epMatch) return `EP${epMatch[1]}`;
    const zhMatch = value.match(/第\s*(\d{1,5})\s*集/);
    if (zhMatch) return `EP${zhMatch[1]}`;
    return '';
}

function toTaipeiDateTimeLocal(isoOrDate) {
    const raw = String(isoOrDate ?? '').trim();
    if (!raw) return '';
    if (/^\d{4}-\d{2}-\d{2}$/.test(raw)) {
        return `${raw}T00:00`;
    }
    const ms = Date.parse(raw);
    if (!Number.isFinite(ms)) return '';
    const taipei = new Date(ms + 8 * 60 * 60 * 1000);
    const pad = n => String(n).padStart(2, '0');
    return `${taipei.getUTCFullYear()}-${pad(taipei.getUTCMonth() + 1)}-${pad(taipei.getUTCDate())}T${pad(taipei.getUTCHours())}:${pad(taipei.getUTCMinutes())}`;
}

async function fetchWithTimeout(url, options, timeoutMs) {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeoutMs);
    try {
        return await fetch(url, { ...options, signal: controller.signal });
    } finally {
        clearTimeout(timer);
    }
}

async function fetchPublishedTimeFromRss(channelId, videoId) {
    if (!/^UC[A-Za-z0-9_-]{20,}$/.test(channelId)) return '';
    try {
        const resp = await fetchWithTimeout(
            `https://www.youtube.com/feeds/videos.xml?channel_id=${encodeURIComponent(channelId)}`,
            { method: 'GET', headers: { 'User-Agent': YOUTUBE_BROWSER_HEADERS['User-Agent'] } },
            8_000
        );
        if (!resp.ok) return '';
        const xml = await resp.text();
        const entryPattern = new RegExp(`<yt:videoId>${videoId}</yt:videoId>[\\s\\S]*?<published>([^<]+)</published>`);
        const match = xml.match(entryPattern);
        return match ? toTaipeiDateTimeLocal(match[1]) : '';
    } catch {
        return '';
    }
}

async function resolveChannelIdFromAuthorUrl(authorUrl) {
    const raw = String(authorUrl ?? '').trim();
    if (!raw) return '';
    let parsed;
    try {
        parsed = new URL(raw);
    } catch {
        return '';
    }
    const host = parsed.hostname.toLowerCase();
    if (parsed.protocol !== 'https:' || (host !== 'www.youtube.com' && host !== 'youtube.com')) {
        return '';
    }
    const directChannel = parsed.pathname.match(/^\/channel\/(UC[A-Za-z0-9_-]{20,})/);
    if (directChannel) return directChannel[1];
    const handleMatch = parsed.pathname.match(/^\/(@[^/]+)/);
    if (handleMatch) {
        const known = KNOWN_CHANNEL_IDS_BY_HANDLE[handleMatch[1].toLowerCase()];
        if (known) return known;
    }
    try {
        const resp = await fetchWithTimeout(parsed.href, { method: 'GET', headers: YOUTUBE_BROWSER_HEADERS }, 8_000);
        if (!resp.ok) return '';
        const html = await resp.text();
        const idMatch = html.match(/"externalId":"(UC[A-Za-z0-9_-]{20,})"/)
            ?? html.match(/"channelId":"(UC[A-Za-z0-9_-]{20,})"/)
            ?? html.match(/https:\/\/www\.youtube\.com\/feeds\/videos\.xml\?channel_id=(UC[A-Za-z0-9_-]{20,})/);
        return idMatch ? idMatch[1] : '';
    } catch {
        return '';
    }
}

async function fetchYouTubeMetadata(canonicalUrl, videoId) {
    const result = {
        title: '',
        author: '',
        authorUrl: '',
        channelId: '',
        episode: '',
        time: '',
        durationSeconds: null,
        unavailable: false
    };

    const oembedUrl = `https://www.youtube.com/oembed?url=${encodeURIComponent(canonicalUrl)}&format=json`;
    const [oembedSettled, watchSettled] = await Promise.allSettled([
        fetchWithTimeout(oembedUrl, { method: 'GET' }, 5_000),
        fetchWithTimeout(canonicalUrl, {
            method: 'GET',
            headers: YOUTUBE_BROWSER_HEADERS
        }, 6_000)
    ]);

    if (oembedSettled.status === 'fulfilled') {
        const resp = oembedSettled.value;
        if (resp.status === 401 || resp.status === 403 || resp.status === 404) {
            result.unavailable = true;
            return result;
        }
        if (resp.ok) {
            try {
                const data = await resp.json();
                result.title = String(data?.title ?? '').trim();
                result.author = String(data?.author_name ?? '').trim();
                result.authorUrl = String(data?.author_url ?? '').trim();
                result.episode = extractEpisodeFromText(result.title);
            } catch {
                // Ignore malformed oEmbed JSON; continue with watch metadata.
            }
        }
    }

    if (watchSettled.status === 'fulfilled' && watchSettled.value.ok) {
        try {
            const html = await watchSettled.value.text();
            const publishMatch = html.match(/"publishDate":"([^"]+)"/)
                ?? html.match(/"uploadDate":"([^"]+)"/)
                ?? html.match(/itemprop="datePublished"\s+content="([^"]+)"/i)
                ?? html.match(/itemprop="uploadDate"\s+content="([^"]+)"/i);
            if (publishMatch) {
                result.time = toTaipeiDateTimeLocal(publishMatch[1]);
            }
            const channelMatch = html.match(/"channelId":"(UC[A-Za-z0-9_-]{20,})"/);
            if (channelMatch) {
                result.channelId = channelMatch[1];
            }
            const lengthMatch = html.match(/"lengthSeconds":"(\d+)"/);
            if (lengthMatch) {
                const secs = Number(lengthMatch[1]);
                if (Number.isFinite(secs) && secs > 0) result.durationSeconds = secs;
            }
            if (!result.title) {
                const titleMatch = html.match(/<meta\s+name="title"\s+content="([^"]+)"/i);
                if (titleMatch) {
                    result.title = titleMatch[1].trim();
                    result.episode = extractEpisodeFromText(result.title);
                }
            }
        } catch {
            // Best-effort metadata extraction; fall back to RSS below.
        }
    }

    // 雲端機房 IP 偶爾會被 YouTube watch 頁擋成同意頁而漏掉 publishDate，改走公開頻道 RSS 補齊精確發布時間。
    if (!result.time) {
        const channelId = result.channelId || await resolveChannelIdFromAuthorUrl(result.authorUrl);
        if (channelId) {
            result.channelId = channelId;
            result.time = await fetchPublishedTimeFromRss(channelId, videoId);
            if (result.time) result.timeSource = 'rss';
        }
    } else {
        result.timeSource = 'watch';
    }

    return result;
}

function scoreGeminiModel(modelId) {
    const id = modelId.toLowerCase();
    if (!id.startsWith('gemini-')) return -1;
    if (/(tts|image|live|embedding|aqa|robotics|computer-use|audio|transcribe|thinking-exp|vision)/i.test(id)) {
        return -1;
    }
    if (!id.includes('flash')) return -1;

    const versionMatch = id.match(/^gemini-(\d+)(?:\.(\d+))?/);
    const major = versionMatch ? Number(versionMatch[1]) : 0;
    const minor = versionMatch && versionMatch[2] ? Number(versionMatch[2]) : 0;
    const isLite = id.includes('lite');
    const isPreview = id.includes('preview') || id.includes('exp');

    return major * 1000 + minor * 50 + (isLite ? 0 : 20) + (isPreview ? 0 : 10);
}

async function resolveCandidateModels() {
    const ordered = [];
    const pushUnique = id => {
        const clean = String(id ?? '').replace(/^models\//, '').trim();
        if (clean && !ordered.includes(clean)) ordered.push(clean);
    };

    if (GEMINI_PODCAST_MODEL) {
        pushUnique(GEMINI_PODCAST_MODEL);
    }

    const now = Date.now();
    if (!cachedModels || now - cachedModelsAt > MODEL_LIST_CACHE_MS) {
        try {
            const resp = await fetchWithTimeout(
                `${GEMINI_API_BASE}/models?pageSize=100`,
                {
                    method: 'GET',
                    headers: { 'x-goog-api-key': GEMINI_API_KEY }
                },
                8_000
            );
            if (resp.ok) {
                const body = await resp.json();
                const models = Array.isArray(body?.models) ? body.models : [];
                const ranked = models
                    .filter(item => Array.isArray(item?.supportedGenerationMethods)
                        && item.supportedGenerationMethods.includes('generateContent'))
                    .map(item => String(item?.name ?? '').replace(/^models\//, '').trim())
                    .map(id => ({ id, score: scoreGeminiModel(id) }))
                    .filter(item => item.score >= 0)
                    .sort((a, b) => b.score - a.score)
                    .map(item => item.id);
                if (ranked.length > 0) {
                    // 避免 4 個候選全擠在同一世代重載池：優先排最新 Flash、最新 Flash-Lite、次新 Flash、次新 Flash-Lite。
                    const standard = ranked.filter(id => !id.toLowerCase().includes('lite'));
                    const lite = ranked.filter(id => id.toLowerCase().includes('lite'));
                    const diverse = [];
                    const maxLen = Math.max(standard.length, lite.length);
                    for (let i = 0; i < maxLen; i++) {
                        if (standard[i]) diverse.push(standard[i]);
                        if (lite[i]) diverse.push(lite[i]);
                    }
                    cachedModels = diverse;
                    cachedModelsAt = now;
                }
            }
        } catch {
            // Fall back to built-in model candidates below.
        }
    }

    for (const id of (cachedModels ?? [])) pushUnique(id);
    for (const id of FALLBACK_FLASH_MODELS) pushUnique(id);
    return ordered.slice(0, 4);
}

function normalizeCustomPrompt(raw) {
    if (raw === undefined || raw === null) {
        return { ok: true, value: '' };
    }
    if (typeof raw !== 'string') {
        return { ok: false, error: 'invalid_prompt', message: 'Prompt 格式不正確。' };
    }
    const trimmed = raw.trim();
    if (trimmed.length > PODCAST_PROMPT_MAX_LENGTH) {
        return {
            ok: false,
            error: 'prompt_too_long',
            message: `Prompt 長度不可超過 ${PODCAST_PROMPT_MAX_LENGTH} 字。`
        };
    }
    return { ok: true, value: trimmed };
}

async function fetchSavedGooayePrompt(authorization) {
    try {
        const resp = await fetchWithTimeout(
            `${SUPABASE_URL}/rest/v1/podcast_prompts?key=eq.${encodeURIComponent(PODCAST_PROMPT_KEY)}&select=content&limit=1`,
            {
                method: 'GET',
                headers: {
                    apikey: SERVICE_KEY,
                    Authorization: authorization
                }
            },
            5_000
        );
        if (!resp.ok) return '';
        const rows = await resp.json();
        const content = Array.isArray(rows) ? String(rows[0]?.content ?? '').trim() : '';
        return content ? content.slice(0, PODCAST_PROMPT_MAX_LENGTH) : '';
    } catch {
        return '';
    }
}

function buildAnalysisPrompt(metadata, analysisPrompt = DEFAULT_GOOAYE_PROMPT) {
    const contextLines = [];
    if (metadata.title) contextLines.push(`影片標題：${metadata.title}`);
    if (metadata.author) contextLines.push(`頻道名稱：${metadata.author}`);
    if (metadata.episode) contextLines.push(`已知集數：${metadata.episode}`);
    if (metadata.time) contextLines.push(`發布日期（台北時間）：${metadata.time.replace('T', ' ')}`);
    const contextBlock = contextLines.length > 0
        ? `【已知影片資訊】\n${contextLines.join('\n')}\n（若主講者提到「今年」「去年」「明年」「本季」等相對時間，請以已知發布日期為基準正確判讀年份，切勿誤寫成其他年份。）\n\n`
        : '';
    const activePrompt = String(analysisPrompt ?? '').trim() || DEFAULT_GOOAYE_PROMPT;

    return `${contextBlock}${activePrompt}

【輸出格式與網站結構化欄位規則】
1. 請全程使用**正體中文**，嚴格依照上方 Prompt 要求產出完整報告本文，並放入 JSON 的 \`analysisMarkdown\` 欄位（內容詳實、條理清楚、不可省略或敷衍；提及台股個股時請盡量附上 4 碼代號，例如「聯發科 (2454)」、「台積電 (2330)」，提及美股或海外企業時請盡量附上 ticker，例如「Broadcom (AVGO)」、「Nvidia (NVDA)」；定位為研究整理與觀察指標，禁止捏造節目未提及的數據，也不得給出具體下單或買賣指令）。
2. \`generated\` 物件必須嚴格對齊以下欄位供網站總覽卡片使用：
   - \`coreTheme\`：一句話精煉本集核心主題（不超過 60 字）。
   - \`groups\`：最多 8 個關聯產業／族群標籤（精簡名詞，如「AI 伺服器」「ASIC」「先進封裝」）。
   - \`targets\`：最多 8 個具體提及標的，格式統一為「名稱 (代號)」，例如「聯發科 (2454)」、「Nvidia (NVDA)」。
   - \`points\`：3~6 條跨集總覽用的關鍵觀點（每條以「關鍵觀點一：…」等簡潔句式呈現）。
   - \`market\`：1~2 句市場背景與景氣情境摘要。
   - \`followUps\`：2~6 條後續需觀察、待驗證的指標、財報、法說或風險事項。
   - \`stance\`：只能是 \`偏多\`、\`偏空\`、\`待驗證\`、\`中性\` 四選一，代表本集主講者對主要討論題材或市場的整體基調。
3. \`episode\`：若影片或標題有集數（如 EP724），填正規化集數字串，否則留空字串。`;
}

const GEMINI_RESPONSE_SCHEMA = {
    type: 'OBJECT',
    required: ['episode', 'analysisMarkdown', 'generated'],
    properties: {
        episode: { type: 'STRING' },
        analysisMarkdown: { type: 'STRING' },
        generated: {
            type: 'OBJECT',
            required: ['coreTheme', 'groups', 'targets', 'points', 'market', 'followUps', 'stance'],
            properties: {
                coreTheme: { type: 'STRING' },
                groups: { type: 'ARRAY', items: { type: 'STRING' } },
                targets: { type: 'ARRAY', items: { type: 'STRING' } },
                points: { type: 'ARRAY', items: { type: 'STRING' } },
                market: { type: 'STRING' },
                followUps: { type: 'ARRAY', items: { type: 'STRING' } },
                stance: { type: 'STRING', enum: ['偏多', '偏空', '待驗證', '中性'] }
            }
        }
    }
};

function thinkingConfigForModel(model) {
    const id = String(model ?? '').toLowerCase();
    if (/^gemini-(?:3|4)/.test(id)) {
        return { thinkingLevel: 'low' };
    }
    if (/^gemini-2\.5/.test(id)) {
        return { thinkingBudget: 0 };
    }
    return null;
}

function buildGeminiPayload(canonicalUrl, prompt, model, useOptimizedOptions) {
    const filePart = useOptimizedOptions
        ? { fileData: { fileUri: canonicalUrl }, videoMetadata: { fps: 0.05 } }
        : { fileData: { fileUri: canonicalUrl } };
    const generationConfig = {
        temperature: 0.2,
        responseMimeType: 'application/json',
        responseSchema: GEMINI_RESPONSE_SCHEMA
    };
    if (useOptimizedOptions) {
        generationConfig.mediaResolution = 'MEDIA_RESOLUTION_LOW';
        const thinkingConfig = thinkingConfigForModel(model);
        if (thinkingConfig) {
            generationConfig.thinkingConfig = thinkingConfig;
        }
    }
    return {
        contents: [
            {
                role: 'user',
                parts: [filePart, { text: prompt }]
            }
        ],
        generationConfig
    };
}

function cleanStringList(items, limit) {
    if (!Array.isArray(items)) return [];
    const seen = new Set();
    const out = [];
    for (const item of items) {
        const text = String(item ?? '').replace(/\*\*/g, '').trim();
        if (!text || seen.has(text)) continue;
        seen.add(text);
        out.push(text.slice(0, 240));
        if (out.length >= limit) break;
    }
    return out;
}

function parseGeminiStructuredOutput(responseBody) {
    const parts = responseBody?.candidates?.[0]?.content?.parts;
    const rawText = Array.isArray(parts)
        ? parts.map(part => (typeof part?.text === 'string' ? part.text : '')).join('\n').trim()
        : '';
    if (!rawText) {
        const blockReason = responseBody?.promptFeedback?.blockReason
            ?? responseBody?.candidates?.[0]?.finishReason
            ?? 'empty_response';
        throw new Error(`Gemini 未回傳分析文字（${blockReason}）。`);
    }

    const stripped = rawText
        .replace(/^```(?:json)?\s*/i, '')
        .replace(/\s*```$/i, '')
        .trim();

    let parsed;
    try {
        parsed = JSON.parse(stripped);
    } catch {
        // Fallback if model returned plain markdown despite responseMimeType
        return {
            episode: '',
            analysis: rawText,
            generated: null
        };
    }

    const analysis = String(parsed?.analysisMarkdown ?? parsed?.analysis ?? '').trim();
    if (!analysis) {
        throw new Error('Gemini 回傳內容缺少分析報告本文。');
    }

    const gen = parsed?.generated && typeof parsed.generated === 'object' ? parsed.generated : {};
    const stance = VALID_STANCES.has(gen.stance) ? gen.stance : '待驗證';
    return {
        episode: extractEpisodeFromText(parsed?.episode) || String(parsed?.episode ?? '').trim().slice(0, 32),
        analysis,
        generated: {
            coreTheme: String(gen.coreTheme ?? '').trim().slice(0, 160),
            groups: cleanStringList(gen.groups, 8),
            targets: cleanStringList(gen.targets, 8),
            points: cleanStringList(gen.points, 6),
            market: String(gen.market ?? '').trim().slice(0, 500),
            followUps: cleanStringList(gen.followUps, 6),
            stance
        }
    };
}

async function invokeGemini(canonicalUrl, metadata, startedAt, analysisPrompt = DEFAULT_GOOAYE_PROMPT) {
    const models = await resolveCandidateModels();
    const prompt = buildAnalysisPrompt(metadata, analysisPrompt);
    const attempts = [];
    let lastStatus = 502;
    let lastDetail = 'Gemini API 暫時無法回應。';

    for (const model of models) {
        const remainingMs = TOTAL_GEMINI_BUDGET_MS - (Date.now() - startedAt);
        if (remainingMs < 15_000) {
            return {
                ok: false,
                status: 504,
                error: 'gemini_timeout',
                message: '分析耗時超過伺服器上限（約 130 秒），請稍後重試或改以手動匯入。',
                attempts
            };
        }

        let useOptimizedOptions = true;
        for (let attempt = 0; attempt < 2; attempt++) {
            const budgetLeft = TOTAL_GEMINI_BUDGET_MS - (Date.now() - startedAt);
            const perAttemptTimeout = Math.max(10_000, Math.min(PER_MODEL_TIMEOUT_MS, budgetLeft));
            const attemptStartedAt = Date.now();
            let resp;
            try {
                resp = await fetchWithTimeout(
                    `${GEMINI_API_BASE}/models/${encodeURIComponent(model)}:generateContent`,
                    {
                        method: 'POST',
                        headers: {
                            'Content-Type': 'application/json',
                            'x-goog-api-key': GEMINI_API_KEY
                        },
                        body: JSON.stringify(buildGeminiPayload(canonicalUrl, prompt, model, useOptimizedOptions))
                    },
                    perAttemptTimeout
                );
            } catch (error) {
                const elapsedMs = Date.now() - attemptStartedAt;
                if (error?.name === 'AbortError') {
                    attempts.push({ model, optimized: useOptimizedOptions, status: 'timeout', elapsedMs });
                    lastStatus = 504;
                    lastDetail = `${model} 逾時（${Math.round(elapsedMs / 1000)}s）`;
                    // Try the next candidate model if time remains.
                    break;
                }
                attempts.push({ model, optimized: useOptimizedOptions, status: 'network_error', elapsedMs });
                lastStatus = 502;
                lastDetail = '無法連線至 Gemini API。';
                break;
            }

            const elapsedMs = Date.now() - attemptStartedAt;
            const body = await resp.json().catch(() => null);
            if (resp.ok) {
                try {
                    const parsed = parseGeminiStructuredOutput(body);
                    attempts.push({ model, optimized: useOptimizedOptions, status: 200, elapsedMs });
                    return {
                        ok: true,
                        model,
                        parsed,
                        usage: body?.usageMetadata ?? null,
                        attempts
                    };
                } catch (parseError) {
                    attempts.push({ model, optimized: useOptimizedOptions, status: 'parse_error', elapsedMs });
                    lastStatus = 502;
                    lastDetail = parseError instanceof Error ? parseError.message : 'Gemini 回應解析失敗。';
                    break;
                }
            }

            const errMessage = String(body?.error?.message ?? '').trim();
            attempts.push({ model, optimized: useOptimizedOptions, status: resp.status, elapsedMs });
            lastStatus = resp.status;
            lastDetail = errMessage.slice(0, 200) || `HTTP ${resp.status}`;

            if (resp.status === 400
                && useOptimizedOptions
                && /(videoMetadata|mediaResolution|thinkingConfig|thinkingLevel|thinkingBudget|fps|Unknown name|INVALID_ARGUMENT)/i.test(errMessage)) {
                useOptimizedOptions = false;
                continue;
            }

            if (resp.status === 404 || resp.status === 429 || resp.status === 503) {
                // Try the next candidate model.
                break;
            }

            if (resp.status === 401 || resp.status === 403) {
                return {
                    ok: false,
                    status: 502,
                    error: 'gemini_auth_failed',
                    message: 'Supabase 設定的 GEMINI_API_KEY 權限或金鑰無效，請檢查 Google AI Studio 金鑰設定。',
                    attempts
                };
            }

            return {
                ok: false,
                status: resp.status === 400 ? 422 : 502,
                error: 'gemini_request_failed',
                message: `Gemini 無法分析這支影片（HTTP ${resp.status}：${lastDetail}）。`,
                attempts
            };
        }
    }

    if (lastStatus === 429) {
        return {
            ok: false,
            status: 429,
            error: 'gemini_rate_limited',
            message: 'Gemini 免費額度暫時達上限（HTTP 429），請稍候 1 分鐘後重試。',
            attempts
        };
    }

    return {
        ok: false,
        status: lastStatus === 504 ? 504 : 502,
        error: lastStatus === 504 ? 'gemini_timeout' : 'gemini_unavailable',
        message: lastStatus === 504
            ? `Gemini 分析超過時間上限（${lastDetail}），請稍後重試。`
            : `Gemini 分析失敗（${lastDetail}）。`,
        attempts
    };
}

Deno.serve(async request => {
    if (request.method === 'OPTIONS') return json(request, 200, {});
    if (request.method !== 'POST') return json(request, 405, { error: 'method_not_allowed' });

    if (!SUPABASE_URL || !SERVICE_KEY || !GEMINI_API_KEY) {
        return json(request, 503, {
            error: 'podcast_analyze_not_configured',
            message: '伺服器尚未完成 GEMINI_API_KEY 或 Supabase 設定。'
        });
    }

    const authorization = request.headers.get('authorization') ?? '';
    if (!authorization.startsWith('Bearer ')) {
        return json(request, 401, { error: 'unauthorized', message: '請先登入最高權限帳號。' });
    }

    const startedAt = Date.now();

    try {
        const userResponse = await fetch(`${SUPABASE_URL}/auth/v1/user`, {
            headers: { apikey: SERVICE_KEY, Authorization: authorization }
        });
        if (!userResponse.ok) {
            return json(request, 401, { error: 'unauthorized', message: '登入已失效，請重新登入。' });
        }
        const user = await userResponse.json();
        if (user?.app_metadata?.access_role !== 'admin') {
            return json(request, 403, { error: 'forbidden', message: '只有最高權限帳號可以使用 YouTube AI 分析。' });
        }

        if (!await siteSessionIsCurrent(SUPABASE_URL, SERVICE_KEY, authorization)) {
            return json(request, 401, {
                error: 'site_permission_version_changed',
                message: '權限版本已更新，請重新登入最高權限帳號。'
            });
        }

        let body;
        try {
            body = await request.json();
        } catch {
            return json(request, 400, { error: 'invalid_json', message: '請求格式錯誤。' });
        }

        const normalized = normalizeYouTubeUrl(body?.url);
        if (!normalized) {
            return json(request, 400, {
                error: 'invalid_youtube_url',
                message: '請貼上公開的 YouTube 影片連結（支援 youtube.com 與 youtu.be）。'
            });
        }

        const customPrompt = normalizeCustomPrompt(body?.prompt);
        if (!customPrompt.ok) {
            return json(request, 400, {
                error: customPrompt.error,
                message: customPrompt.message
            });
        }

        const metadataStartedAt = Date.now();
        const [metadata, dbPrompt] = await Promise.all([
            fetchYouTubeMetadata(normalized.canonicalUrl, normalized.videoId),
            fetchSavedGooayePrompt(authorization)
        ]);
        const metadataMs = Date.now() - metadataStartedAt;
        if (metadata.unavailable) {
            return json(request, 422, {
                error: 'youtube_unavailable',
                message: '無法讀取這支 YouTube 影片，請確認連結正確且影片為公開狀態。'
            });
        }

        const effectivePrompt = dbPrompt || customPrompt.value || DEFAULT_GOOAYE_PROMPT;
        const promptSource = dbPrompt ? 'database' : (customPrompt.value ? 'request' : 'default');

        const gemini = await invokeGemini(normalized.canonicalUrl, metadata, startedAt, effectivePrompt);
        if (!gemini.ok) {
            return json(request, gemini.status, {
                error: gemini.error,
                message: gemini.message,
                diagnostics: {
                    metadataMs,
                    timeDetected: Boolean(metadata.time),
                    timeSource: metadata.timeSource ?? 'none',
                    attempts: gemini.attempts ?? []
                }
            });
        }

        const episode = metadata.episode || gemini.parsed.episode || '';
        const elapsedMs = Date.now() - startedAt;

        return json(request, 200, {
            time: metadata.time,
            episode,
            meta: {
                videoId: normalized.videoId,
                canonicalUrl: normalized.canonicalUrl,
                title: metadata.title,
                author: metadata.author,
                durationSeconds: metadata.durationSeconds,
                model: gemini.model,
                elapsedMs,
                metadataMs,
                timeDetected: Boolean(metadata.time),
                timeSource: metadata.timeSource ?? 'none',
                promptSource,
                promptLength: effectivePrompt.length,
                promptTokens: gemini.usage?.promptTokenCount ?? null,
                outputTokens: gemini.usage?.candidatesTokenCount ?? null,
                attempts: gemini.attempts ?? []
            },
            generated: gemini.parsed.generated,
            analysis: gemini.parsed.analysis
        });
    } catch (error) {
        console.error('podcast-youtube-analyze failed', error?.name ?? 'Error');
        return json(request, 503, {
            error: 'analyze_temporarily_unavailable',
            message: 'YouTube AI 分析暫時無法使用，請稍後重試。'
        });
    }
});
