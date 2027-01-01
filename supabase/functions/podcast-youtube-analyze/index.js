import { siteSessionIsCurrent } from '../_shared/site-session.js';

// 最高權限管理員送出公開 YouTube 或 Apple Podcast 單集連結後，由伺服器端代理呼叫 Gemini API
// 並擷取節目／影片標題與發布時間，回傳「筆記 > 股癌」匯入表單所需的預填資料。
const SUPABASE_URL = Deno.env.get('SUPABASE_URL') ?? '';
const SERVICE_KEY = Deno.env.get('INVEST_SERVICE_ROLE_KEY') ?? Deno.env.get('SUPABASE_SERVICE_ROLE_KEY') ?? '';
const GEMINI_API_KEY = Deno.env.get('GEMINI_API_KEY') ?? '';

const GEMINI_API_BASE = 'https://generativelanguage.googleapis.com/v1beta';
const GEMINI_INTERACTIONS_BASE = `${GEMINI_API_BASE}/interactions`;
const GEMINI_UPLOAD_BASE = 'https://generativelanguage.googleapis.com/upload/v1beta/files';
const ALLOWED_ORIGINS = new Set([
    'https://frank-invest.github.io',
    'http://localhost:5000', 'http://localhost:5173',
    'http://127.0.0.1:5000', 'http://127.0.0.1:5173'
]);
const YOUTUBE_HOSTS = new Set([
    'youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com',
    'youtu.be', 'www.youtu.be'
]);
const APPLE_PODCAST_HOSTS = new Set([
    'podcasts.apple.com', 'itunes.apple.com'
]);
const KNOWN_CHANNEL_IDS_BY_HANDLE = {
    '@gooaye': 'UC23rnlQU_qE3cec9x709peA'
};
const YOUTUBE_BROWSER_HEADERS = {
    'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36',
    'Accept-Language': 'zh-TW,zh;q=0.9,en;q=0.8',
    Cookie: 'CONSENT=YES+cb.20210328-17-p0.en+FX+999; SOCS=CAI'
};
const VALID_STANCES = new Set(['偏多', '偏空', '待驗證', '中性']);

// 路線 A：改採 Gemini Interactions API 背景執行（background: true），將請求拆為 start 與 poll：
// - start（約 5~10 秒）：抓 metadata、Apple Podcast 串流上傳音檔、建立背景任務並立即回傳 interactionId，
//   完全不受 Supabase Edge Function 150 秒上限限制。
// - poll（約 0.5 秒）：前端每 5 秒輪詢進度；completed／failed／cancelled 時才清理暫存音檔。
// 只使用 Helium 系列（gemini-4-helium），不再因逾時切斷或 4 階重複連打浪費每日 20 次免費額度；
// 遇 429 立即中止並區分每日額度（RPD）與短時間限流（RPM），僅 start 階段快速 503 允許退避重試 1 次。
const GEMINI_PRIMARY_MODEL = 'gemini-4-helium';
const GEMINI_PRIMARY_THINKING_LEVEL = 'medium';
const GEMINI_START_TIMEOUT_MS = 30_000;
const GEMINI_POLL_TIMEOUT_MS = 15_000;
const GEMINI_OVERLOAD_BACKOFF_MS = 1_500;
const GEMINI_START_MAX_503_RETRIES = 1;
const MAX_AUDIO_BYTES = 200 * 1024 * 1024;
const AUDIO_UPLOAD_TIMEOUT_MS = 45_000;
const INTERACTION_ID_PATTERN = /^[A-Za-z0-9_.:-]{4,200}$/;
const GEMINI_FILE_NAME_PATTERN = /^files\/[A-Za-z0-9_-]{4,120}$/;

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
        sourceType: 'youtube',
        videoId,
        canonicalUrl: `https://www.youtube.com/watch?v=${videoId}`
    };
}

function normalizeApplePodcastUrl(raw) {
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
    if (parsed.protocol !== 'https:' || parsed.username || parsed.password || parsed.port || !APPLE_PODCAST_HOSTS.has(host)) {
        return null;
    }

    const idMatch = parsed.pathname.match(/\/id(\d{5,15})(?:\/|$)/);
    if (!idMatch) return null;
    const podcastId = idMatch[1];

    const episodeId = (parsed.searchParams.get('i') ?? '').trim();
    if (!/^\d{5,20}$/.test(episodeId)) {
        return {
            sourceType: 'apple_podcast_missing_episode',
            podcastId
        };
    }

    const countryMatch = parsed.pathname.match(/^\/([a-z]{2})\/podcast\//i);
    const country = countryMatch ? countryMatch[1].toLowerCase() : 'tw';

    return {
        sourceType: 'apple_podcast',
        podcastId,
        episodeId,
        country,
        canonicalUrl: `https://podcasts.apple.com/${country}/podcast/id${podcastId}?i=${episodeId}`
    };
}

function normalizeMediaUrl(raw) {
    const yt = normalizeYouTubeUrl(raw);
    if (yt) return yt;
    return normalizeApplePodcastUrl(raw);
}

function isSafePublicAudioUrl(raw) {
    if (typeof raw !== 'string') return false;
    const trimmed = raw.trim();
    if (!trimmed || trimmed.length > 2048) return false;
    let parsed;
    try {
        parsed = new URL(trimmed);
    } catch {
        return false;
    }
    if (parsed.protocol !== 'https:' || parsed.username || parsed.password || parsed.port) {
        return false;
    }
    const host = parsed.hostname.toLowerCase().replace(/^\[|\]$/g, '');
    if (!host || host === 'localhost' || host.endsWith('.localhost') || host.endsWith('.local') || host.endsWith('.internal')) {
        return false;
    }
    // Block IPv4 private / loopback / link-local / CGNAT ranges and bare IPv6 literals
    if (host.includes(':')) return false;
    const ipv4 = host.match(/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/);
    if (ipv4) {
        const [a, b] = [Number(ipv4[1]), Number(ipv4[2])];
        if (a === 0 || a === 10 || a === 127) return false;
        if (a === 169 && b === 254) return false;
        if (a === 172 && b >= 16 && b <= 31) return false;
        if (a === 192 && b === 168) return false;
        if (a === 100 && b >= 64 && b <= 127) return false;
    }
    return host.includes('.');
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
        sourceType: 'youtube',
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

function inferAudioMimeType(contentType, extension) {
    const clean = String(contentType ?? '').split(';')[0].trim().toLowerCase();
    if (clean.startsWith('audio/')) return clean;
    const ext = String(extension ?? '').trim().toLowerCase();
    if (ext === 'm4a' || ext === 'mp4') return 'audio/mp4';
    if (ext === 'aac') return 'audio/aac';
    if (ext === 'ogg') return 'audio/ogg';
    if (ext === 'wav') return 'audio/wav';
    return 'audio/mpeg';
}

async function fetchApplePodcastMetadata(podcastId, episodeId, country) {
    const result = {
        sourceType: 'apple_podcast',
        title: '',
        author: '',
        episode: '',
        time: '',
        timeSource: 'none',
        durationSeconds: null,
        audioUrl: '',
        audioMimeType: 'audio/mpeg',
        audioBytes: null,
        unavailable: false,
        unavailableReason: ''
    };

    const countries = country === 'us' ? ['us'] : [country, 'us'];
    let matchedEpisode = null;
    let showCollection = null;

    for (const c of countries) {
        try {
            const lookupUrl = `https://itunes.apple.com/lookup?id=${encodeURIComponent(podcastId)}&country=${encodeURIComponent(c)}&media=podcast&entity=podcastEpisode&limit=200`;
            const resp = await fetchWithTimeout(lookupUrl, { method: 'GET' }, 10_000);
            if (!resp.ok) continue;
            const data = await resp.json();
            const items = Array.isArray(data?.results) ? data.results : [];
            if (!showCollection) {
                showCollection = items.find(item => item?.wrapperType === 'track' && item?.kind === 'podcast') ?? null;
            }
            matchedEpisode = items.find(item => String(item?.trackId ?? '') === String(episodeId)) ?? null;
            if (matchedEpisode) break;
        } catch {
            // Try next country fallback if available.
        }
    }

    if (!matchedEpisode) {
        result.unavailable = true;
        result.unavailableReason = '找不到這集 Apple Podcast 單集（可能為未公開、已下架或超過近期 200 集查詢範圍）。';
        return result;
    }

    result.title = String(matchedEpisode.trackName ?? '').trim();
    result.author = String(matchedEpisode.collectionName ?? showCollection?.collectionName ?? '').trim();
    result.episode = extractEpisodeFromText(result.title);
    result.time = toTaipeiDateTimeLocal(matchedEpisode.releaseDate);
    if (result.time) result.timeSource = 'itunes';

    const millis = Number(matchedEpisode.trackTimeMillis);
    if (Number.isFinite(millis) && millis > 0) {
        result.durationSeconds = Math.round(millis / 1000);
    }

    const rawAudioUrl = String(matchedEpisode.episodeUrl ?? '').trim();
    if (!isSafePublicAudioUrl(rawAudioUrl)) {
        result.unavailable = true;
        result.unavailableReason = '這集 Apple Podcast 缺少可用的公開 HTTPS 音檔來源，建議改貼對應的 YouTube 連結。';
        return result;
    }

    result.audioUrl = rawAudioUrl;
    result.audioMimeType = inferAudioMimeType('', matchedEpisode.episodeFileExtension);

    // 預先透過 HEAD 取得重導向後的公開 CDN 音檔網址、檔案大小與 MIME Type（同步檢查防 SSRF）。
    try {
        const headResp = await fetchWithTimeout(rawAudioUrl, {
            method: 'HEAD',
            headers: { 'User-Agent': YOUTUBE_BROWSER_HEADERS['User-Agent'] },
            redirect: 'follow'
        }, 8_000);
        if (headResp.url && !isSafePublicAudioUrl(headResp.url)) {
            result.unavailable = true;
            result.unavailableReason = '音檔重導向至非公開位址，已拒絕讀取。';
            return result;
        }
        if (headResp.ok) {
            if (headResp.url) result.audioUrl = headResp.url;
            const len = Number(headResp.headers.get('content-length') ?? 0);
            if (Number.isFinite(len) && len > 0) {
                if (len > MAX_AUDIO_BYTES) {
                    result.unavailable = true;
                    result.unavailableReason = '音檔大小超過 200 MB 上限，請改貼對應的 YouTube 連結。';
                    return result;
                }
                result.audioBytes = len;
            }
            result.audioMimeType = inferAudioMimeType(
                headResp.headers.get('content-type'),
                matchedEpisode.episodeFileExtension
            );
        }
    } catch {
        // Proceed with original episodeUrl; GET during upload will validate again.
    }

    return result;
}

async function uploadAudioToGeminiFileApi(audioUrl, mimeType, displayName, timeoutMs) {
    const startedAt = Date.now();
    const audioResp = await fetchWithTimeout(audioUrl, {
        method: 'GET',
        headers: { 'User-Agent': YOUTUBE_BROWSER_HEADERS['User-Agent'] },
        redirect: 'follow'
    }, timeoutMs);

    if (audioResp.url && !isSafePublicAudioUrl(audioResp.url)) {
        await audioResp.body?.cancel?.().catch(() => {});
        throw new Error('音檔重導向至非公開位址，已拒絕下載。');
    }
    if (!audioResp.ok) {
        await audioResp.body?.cancel?.().catch(() => {});
        throw new Error(`無法下載 Podcast 音檔（HTTP ${audioResp.status}）。`);
    }

    const headerLen = Number(audioResp.headers.get('content-length') ?? 0);
    const resolvedMime = inferAudioMimeType(audioResp.headers.get('content-type'), '') || mimeType;
    let bodyToUpload = audioResp.body;
    let numBytes = Number.isFinite(headerLen) && headerLen > 0 ? headerLen : 0;

    if (numBytes > MAX_AUDIO_BYTES) {
        await audioResp.body?.cancel?.().catch(() => {});
        throw new Error('音檔大小超過 200 MB 上限，請改貼對應的 YouTube 連結。');
    }

    // 若來源未提供 Content-Length 或環境不支援 ReadableStream body，退回讀取位元組陣列。
    if (!numBytes || !bodyToUpload) {
        const buffer = new Uint8Array(await audioResp.arrayBuffer());
        if (buffer.byteLength === 0) {
            throw new Error('下載到的 Podcast 音檔為空。');
        }
        if (buffer.byteLength > MAX_AUDIO_BYTES) {
            throw new Error('音檔大小超過 200 MB 上限。');
        }
        numBytes = buffer.byteLength;
        bodyToUpload = buffer;
    }

    const startResp = await fetchWithTimeout(GEMINI_UPLOAD_BASE, {
        method: 'POST',
        headers: {
            'x-goog-api-key': GEMINI_API_KEY,
            'X-Goog-Upload-Protocol': 'resumable',
            'X-Goog-Upload-Command': 'start',
            'X-Goog-Upload-Header-Content-Length': String(numBytes),
            'X-Goog-Upload-Header-Content-Type': resolvedMime,
            'Content-Type': 'application/json'
        },
        body: JSON.stringify({ file: { display_name: displayName } })
    }, 15_000);

    if (!startResp.ok) {
        const detail = (await startResp.text().catch(() => '')).slice(0, 160);
        if (typeof bodyToUpload?.cancel === 'function') {
            await bodyToUpload.cancel().catch(() => {});
        }
        throw new Error(`Gemini 音檔上傳初始化失敗（HTTP ${startResp.status}${detail ? `：${detail}` : ''}）。`);
    }

    const uploadUrl = startResp.headers.get('x-goog-upload-url');
    if (!uploadUrl) {
        if (typeof bodyToUpload?.cancel === 'function') {
            await bodyToUpload.cancel().catch(() => {});
        }
        throw new Error('Gemini 未回傳音檔上傳位址。');
    }

    const remainingUploadMs = Math.max(10_000, timeoutMs - (Date.now() - startedAt));
    const finalizeResp = await fetchWithTimeout(uploadUrl, {
        method: 'PUT',
        headers: {
            'Content-Length': String(numBytes),
            'X-Goog-Upload-Offset': '0',
            'X-Goog-Upload-Command': 'upload, finalize'
        },
        body: bodyToUpload
    }, remainingUploadMs);

    const finalizeData = await finalizeResp.json().catch(() => null);
    if (!finalizeResp.ok || !finalizeData?.file?.uri) {
        throw new Error(`Gemini 音檔上傳失敗（HTTP ${finalizeResp.status}）。`);
    }

    const file = finalizeData.file;
    let state = file.state;
    const pollStart = Date.now();
    while (state === 'PROCESSING' && Date.now() - pollStart < 15_000) {
        await new Promise(resolve => setTimeout(resolve, 800));
        const stResp = await fetchWithTimeout(`${GEMINI_API_BASE}/${file.name}`, {
            method: 'GET',
            headers: { 'x-goog-api-key': GEMINI_API_KEY }
        }, 5_000);
        const stData = await stResp.json().catch(() => null);
        state = stData?.state ?? state;
        if (state === 'FAILED') {
            throw new Error('Gemini 音檔處理失敗。');
        }
    }

    return {
        uri: file.uri,
        name: file.name,
        mimeType: file.mimeType || resolvedMime,
        numBytes,
        uploadMs: Date.now() - startedAt
    };
}

async function deleteGeminiFile(fileName) {
    if (typeof fileName !== 'string' || !GEMINI_FILE_NAME_PATTERN.test(fileName)) return;
    try {
        await fetchWithTimeout(`${GEMINI_API_BASE}/${fileName}`, {
            method: 'DELETE',
            headers: { 'x-goog-api-key': GEMINI_API_KEY }
        }, 5_000);
    } catch {
        // Best-effort cleanup of temporary uploaded audio file.
    }
}

async function cancelGeminiInteraction(interactionId) {
    if (typeof interactionId !== 'string' || !INTERACTION_ID_PATTERN.test(interactionId)) return;
    try {
        await fetchWithTimeout(`${GEMINI_INTERACTIONS_BASE}/${encodeURIComponent(interactionId)}/cancel`, {
            method: 'POST',
            headers: { 'x-goog-api-key': GEMINI_API_KEY }
        }, 5_000);
    } catch {
        // Best-effort cancellation; interaction may have already completed or expired.
    }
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
    if (metadata.title) contextLines.push(`節目／影片標題：${metadata.title}`);
    if (metadata.author) contextLines.push(`節目／頻道名稱：${metadata.author}`);
    if (metadata.episode) contextLines.push(`已知集數：${metadata.episode}`);
    if (metadata.time) contextLines.push(`發布日期（台北時間）：${metadata.time.replace('T', ' ')}`);
    const contextBlock = contextLines.length > 0
        ? `【已知節目資訊】\n${contextLines.join('\n')}\n（若主講者提到「今年」「去年」「明年」「本季」等相對時間，請以已知發布日期為基準正確判讀年份，切勿誤寫成其他年份。）\n\n`
        : '';
    const activePrompt = String(analysisPrompt ?? '').trim() || DEFAULT_GOOAYE_PROMPT;

    return `${contextBlock}${activePrompt}

【輸出格式與網站結構化欄位規則】
1. 請全程使用**正體中文**，嚴格依照上方 Prompt 要求產出完整報告本文，並放入 JSON 的 \`analysisMarkdown\` 欄位：
   - 每個章節皆須充分展開、內容詳實、條理清楚（目標總篇幅約 2,500～4,500 字，媲美專業研究員讀取完整音訊後的深度報告，不可省略或敷衍）；完整保留主講者的產業邏輯、數據、比喻、風險提示與所有重要聽眾 Q&A。
   - **排版規定**：\`analysisMarkdown\` 必須使用標準 Markdown 換行（以 \`\\n\\n\` 分隔章節與段落、以 \`- \` 條列重點），禁止將多個章節壓縮成單行文字。
   - 提及台股個股時請盡量附上 4 碼代號（例如「聯發科 (2454)」、「台積電 (2330)」），提及美股或海外企業時請盡量附上 ticker（例如「Broadcom (AVGO)」、「Nvidia (NVDA)」）；定位為研究整理與觀察指標，禁止捏造節目未提及的數據，也不得給出具體下單或買賣指令。
2. \`generated\` 物件必須嚴格對齊以下欄位供網站總覽卡片使用：
   - \`coreTheme\`：一句話精煉本集核心主題（不超過 60 字）。
   - \`groups\`：最多 8 個關聯產業／族群標籤（精簡名詞，如「AI 伺服器」「ASIC」「先進封裝」）。
   - \`targets\`：最多 8 個具體提及標的，格式統一為「名稱 (代號)」，例如「聯發科 (2454)」、「Nvidia (NVDA)」。
   - \`points\`：3~6 條跨集總覽用的關鍵觀點（每條以「關鍵觀點一：…」等簡潔句式呈現）。
   - \`market\`：1~2 句市場背景與景氣情境摘要。
   - \`followUps\`：2~6 條後續需觀察、待驗證的指標、財報、法說或風險事項。
   - \`stance\`：只能是 \`偏多\`、\`偏空\`、\`待驗證\`、\`中性\` 四選一，代表本集主講者對主要討論題材或市場的整體基調。
3. \`episode\`：若節目或標題有集數（如 EP724），填正規化集數字串，否則留空字串。`;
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

function buildInteractionPayload(mediaInput, prompt, thinkingLevel = GEMINI_PRIMARY_THINKING_LEVEL) {
    const mediaPart = mediaInput.kind === 'audio_file'
        ? { type: 'audio', uri: mediaInput.fileUri, mime_type: mediaInput.mimeType }
        : { type: 'video', uri: mediaInput.fileUri };

    return {
        model: GEMINI_PRIMARY_MODEL,
        input: [
            mediaPart,
            { type: 'text', text: prompt }
        ],
        background: true,
        store: true,
        generation_config: {
            thinking_level: String(thinkingLevel || GEMINI_PRIMARY_THINKING_LEVEL).toLowerCase()
        },
        response_format: {
            type: 'text',
            mime_type: 'application/json',
            schema: GEMINI_RESPONSE_SCHEMA
        }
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

function normalizeAnalysisMarkdown(raw) {
    const text = String(raw ?? '').replace(/\r\n/g, '\n').trim();
    if (!text) return '';
    // 若模型已正常使用換行分段，保留原始排版。
    const newlineCount = (text.match(/\n/g) ?? []).length;
    if (newlineCount >= 3 || text.length < 300) {
        return text;
    }
    // 防呆：少數 JSON 結構化輸出可能把段落換行壓縮成空白，自動依章節與小標還原可讀分段。
    return text
        .replace(/[ \t]+---[ \t]+/g, '\n\n---\n\n')
        .replace(/[ \t]+(#{2,4}\s+\d+\.?\s*【)/g, '\n\n$1')
        .replace(/[ \t]+(#{2,4}\s+)/g, '\n\n$1')
        .replace(/[ \t]+(\*\*\d+\.\s*【)/g, '\n\n$1')
        .replace(/[ \t]+(\*\*Q\d+[^\n*]{0,40}\*\*)/g, '\n\n- $1')
        .replace(/[ \t]+(\*\*\d+\.\s+[^*\n]{2,40}\*\*)/g, '\n\n$1')
        .replace(/[ \t]+(-\s+\*\*)/g, '\n$1')
        .replace(/\n{3,}/g, '\n\n')
        .trim();
}

function extractInteractionText(interaction) {
    const chunks = [];
    if (Array.isArray(interaction?.steps)) {
        for (const step of interaction.steps) {
            if (step?.type !== 'model_output' && step?.role !== 'model') continue;
            const content = Array.isArray(step?.content) ? step.content : [];
            for (const item of content) {
                if (!item || item.thought || item.type === 'thought') continue;
                if (typeof item.text === 'string' && item.text.trim()) {
                    chunks.push(item.text);
                }
            }
        }
    }
    if (chunks.length === 0 && Array.isArray(interaction?.outputs)) {
        for (const output of interaction.outputs) {
            if (!output || output.thought || output.type === 'thought') continue;
            if (typeof output.text === 'string' && output.text.trim()) {
                chunks.push(output.text);
            }
        }
    }
    if (chunks.length === 0 && typeof interaction?.output_text === 'string' && interaction.output_text.trim()) {
        chunks.push(interaction.output_text);
    }
    if (chunks.length === 0) {
        const parts = interaction?.candidates?.[0]?.content?.parts;
        if (Array.isArray(parts)) {
            for (const part of parts) {
                if (!part?.thought && typeof part?.text === 'string' && part.text.trim()) {
                    chunks.push(part.text);
                }
            }
        }
    }
    return chunks.join('\n').trim();
}

function parseGeminiStructuredOutput(responseBody) {
    const rawText = extractInteractionText(responseBody);
    if (!rawText) {
        const blockReason = responseBody?.error?.message
            ?? responseBody?.promptFeedback?.blockReason
            ?? responseBody?.candidates?.[0]?.finishReason
            ?? responseBody?.status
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
        // Fallback if model returned plain markdown despite response_format
        return {
            episode: '',
            analysis: normalizeAnalysisMarkdown(rawText),
            generated: null
        };
    }

    const analysis = normalizeAnalysisMarkdown(parsed?.analysisMarkdown ?? parsed?.analysis ?? '');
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

function extractGeminiErrorDetail(body) {
    const parts = [];
    if (typeof body?.error?.message === 'string' && body.error.message.trim()) {
        parts.push(body.error.message.trim());
    }
    if (Array.isArray(body?.error?.details)) {
        for (const item of body.error.details) {
            if (Array.isArray(item?.violations)) {
                for (const v of item.violations) {
                    if (typeof v?.quotaId === 'string' && v.quotaId.trim()) parts.push(v.quotaId.trim());
                    if (typeof v?.quotaMetric === 'string' && v.quotaMetric.trim()) parts.push(v.quotaMetric.trim());
                }
            }
        }
    }
    return parts.join(' ').slice(0, 320);
}

function classifyGeminiRateLimit(body) {
    const detail = extractGeminiErrorDetail(body);
    const isDailyQuota = /(per\s*day|perday|\brpd\b|daily|dayperproject|requestsperday|limit:\s*20\b)/i.test(detail);
    if (isDailyQuota) {
        return {
            error: 'gemini_daily_quota_exceeded',
            isDailyQuota: true,
            message: 'Gemini 今日免費額度已用完（HTTP 429，每日上限 20 次），預計台北時間隔日 16:00 左右重置，請勿重複點擊。',
            detail: detail.slice(0, 200)
        };
    }
    return {
        error: 'gemini_rate_limited',
        isDailyQuota: false,
        message: 'Gemini 短時間用量達上限（HTTP 429），請稍候 1～2 分鐘再試。',
        detail: detail.slice(0, 200)
    };
}

function extractInteractionUsage(interaction) {
    const usage = interaction?.usage ?? interaction?.usageMetadata ?? null;
    if (!usage || typeof usage !== 'object') {
        return { promptTokens: null, outputTokens: null };
    }
    return {
        promptTokens: usage.input_tokens ?? usage.total_input_tokens ?? usage.promptTokenCount ?? null,
        outputTokens: usage.output_tokens ?? usage.total_output_tokens ?? usage.candidatesTokenCount ?? null
    };
}

function geminiRetryAfterMs(value, now) {
    if (!value) return 0;
    const seconds = Number(value);
    if (Number.isFinite(seconds)) return Math.max(0, seconds * 1000);
    const retryAt = Date.parse(value);
    return Number.isFinite(retryAt) ? Math.max(0, retryAt - now) : 0;
}

async function startGeminiInteraction(mediaInput, metadata, analysisPrompt = DEFAULT_GOOAYE_PROMPT) {
    const prompt = buildAnalysisPrompt(metadata, analysisPrompt);
    const mediaMode = mediaInput.kind === 'audio_file' ? 'audio_file' : 'youtube_url';
    const payload = buildInteractionPayload(mediaInput, prompt, GEMINI_PRIMARY_THINKING_LEVEL);
    const attempts = [];
    const failure = (status, error, message, extra = {}) => ({ ok: false, status, error, message, attempts, ...extra });

    for (let attempt = 0; attempt <= GEMINI_START_MAX_503_RETRIES; attempt += 1) {
        const attemptStartedAt = Date.now();
        const recordAttempt = status => attempts.push({
            model: GEMINI_PRIMARY_MODEL,
            thinkingLevel: GEMINI_PRIMARY_THINKING_LEVEL.toUpperCase(),
            mediaMode,
            background: true,
            status,
            elapsedMs: Date.now() - attemptStartedAt
        });

        let resp;
        let body;
        try {
            resp = await fetchWithTimeout(GEMINI_INTERACTIONS_BASE, {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    'x-goog-api-key': GEMINI_API_KEY
                },
                body: JSON.stringify(payload)
            }, GEMINI_START_TIMEOUT_MS);
            body = await resp.json().catch(() => null);
        } catch (error) {
            if (error?.name === 'AbortError') {
                recordAttempt('timeout');
                return failure(504, 'gemini_start_timeout',
                    '建立 Gemini 背景分析任務逾時，請稍後再試（未自動重試以免重複扣額度）。');
            }
            recordAttempt('network_error');
            return failure(502, 'gemini_unavailable', '無法連線至 Gemini API，請稍後重試。');
        }

        if (resp.ok) {
            const interactionId = String(body?.id ?? '').trim();
            if (!INTERACTION_ID_PATTERN.test(interactionId)) {
                recordAttempt('invalid_id');
                return failure(502, 'gemini_unavailable', 'Gemini 未回傳有效的背景任務編號。');
            }
            recordAttempt(resp.status);
            return {
                ok: true,
                interactionId,
                interaction: body,
                model: String(body?.model || GEMINI_PRIMARY_MODEL),
                thinkingLevel: GEMINI_PRIMARY_THINKING_LEVEL.toUpperCase(),
                mediaMode,
                attempts
            };
        }

        recordAttempt(resp.status);
        const detail = extractGeminiErrorDetail(body).slice(0, 200);

        if (resp.status === 401 || resp.status === 403) {
            return failure(502, 'gemini_auth_failed',
                'Gemini API 拒絕存取，請檢查 Google AI Studio 金鑰與模型使用權限。');
        }
        if (resp.status === 429) {
            const rate = classifyGeminiRateLimit(body);
            return failure(429, rate.error, rate.message, { isDailyQuota: rate.isDailyQuota });
        }
        if (resp.status === 503) {
            if (attempt < GEMINI_START_MAX_503_RETRIES) {
                const retryAfterMs = geminiRetryAfterMs(resp.headers.get('Retry-After'), Date.now());
                const delayMs = Math.min(4_000, Math.max(retryAfterMs > 0 && retryAfterMs <= 4_000 ? retryAfterMs : 0, GEMINI_OVERLOAD_BACKOFF_MS));
                await new Promise(resolve => setTimeout(resolve, delayMs));
                continue;
            }
            return failure(503, 'gemini_overloaded',
                'Gemini 目前高負載過載（HTTP 503），請稍後重試或改以手動匯入。');
        }

        return failure(resp.status === 400 ? 422 : 502, 'gemini_request_failed',
            `Gemini 無法啟動背景分析（HTTP ${resp.status}${detail ? `：${detail}` : ''}）。`);
    }

    return failure(503, 'gemini_overloaded',
        'Gemini 目前高負載過載（HTTP 503），請稍後重試或改以手動匯入。');
}

async function pollGeminiInteraction(interactionId) {
    let resp;
    let body;
    try {
        resp = await fetchWithTimeout(`${GEMINI_INTERACTIONS_BASE}/${encodeURIComponent(interactionId)}`, {
            method: 'GET',
            headers: {
                'x-goog-api-key': GEMINI_API_KEY
            }
        }, GEMINI_POLL_TIMEOUT_MS);
        body = await resp.json().catch(() => null);
    } catch (error) {
        return {
            ok: false,
            transient: true,
            status: error?.name === 'AbortError' ? 504 : 502,
            error: 'gemini_poll_transient',
            message: '暫時無法查詢 Gemini 背景分析進度，將自動重試。'
        };
    }

    if (resp.ok) {
        return { ok: true, interaction: body };
    }

    const detail = extractGeminiErrorDetail(body).slice(0, 200);
    if (resp.status === 401 || resp.status === 403) {
        return {
            ok: false,
            transient: false,
            status: 502,
            error: 'gemini_auth_failed',
            message: 'Gemini API 拒絕存取，請檢查 Google AI Studio 金鑰與模型使用權限。'
        };
    }
    if (resp.status === 404) {
        return {
            ok: false,
            transient: false,
            terminal: true,
            status: 404,
            error: 'interaction_not_found',
            message: '找不到這筆 Gemini 背景分析任務（可能已過期或已清除），請重新送出分析。'
        };
    }
    if (resp.status === 429) {
        const rate = classifyGeminiRateLimit(body);
        return {
            ok: false,
            transient: !rate.isDailyQuota,
            terminal: rate.isDailyQuota,
            status: 429,
            error: rate.error,
            message: rate.message
        };
    }
    if (resp.status >= 500) {
        return {
            ok: false,
            transient: true,
            status: 503,
            error: 'gemini_poll_transient',
            message: `Gemini 查詢進度暫時異常（HTTP ${resp.status}），將自動重試。`
        };
    }

    return {
        ok: false,
        transient: false,
        terminal: true,
        status: 502,
        error: 'gemini_poll_failed',
        message: `查詢 Gemini 背景分析失敗（HTTP ${resp.status}${detail ? `：${detail}` : ''}）。`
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
    let uploadedAudioFile = null;
    let keepUploadedAudioFile = false;

    try {
        const userResponse = await fetch(`${SUPABASE_URL}/auth/v1/user`, {
            headers: { apikey: SERVICE_KEY, Authorization: authorization }
        });
        if (!userResponse.ok) {
            return json(request, 401, { error: 'unauthorized', message: '登入已失效，請重新登入。' });
        }
        const user = await userResponse.json();
        if (user?.app_metadata?.access_role !== 'admin') {
            return json(request, 403, { error: 'forbidden', message: '只有最高權限帳號可以使用 Podcast／YouTube AI 分析。' });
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

        const action = typeof body?.action === 'string' && body.action.trim()
            ? body.action.trim().toLowerCase()
            : 'start';

        if (action === 'cancel') {
            const interactionId = String(body?.interactionId ?? '').trim();
            const uploadedFileName = String(body?.uploadedFileName ?? '').trim();
            if (interactionId && !INTERACTION_ID_PATTERN.test(interactionId)) {
                return json(request, 400, { error: 'invalid_interaction_id', message: '無效的任務編號。' });
            }
            if (uploadedFileName && !GEMINI_FILE_NAME_PATTERN.test(uploadedFileName)) {
                return json(request, 400, { error: 'invalid_file_name', message: '無效的暫存音檔名稱。' });
            }
            await Promise.all([
                interactionId ? cancelGeminiInteraction(interactionId) : Promise.resolve(),
                uploadedFileName ? deleteGeminiFile(uploadedFileName) : Promise.resolve()
            ]);
            return json(request, 200, { ok: true, cancelled: true });
        }

        if (action === 'poll') {
            const interactionId = String(body?.interactionId ?? '').trim();
            const uploadedFileName = String(body?.uploadedFileName ?? '').trim();
            if (!INTERACTION_ID_PATTERN.test(interactionId)) {
                return json(request, 400, { error: 'invalid_interaction_id', message: '缺少或無效的 Gemini 任務編號。' });
            }
            if (uploadedFileName && !GEMINI_FILE_NAME_PATTERN.test(uploadedFileName)) {
                return json(request, 400, { error: 'invalid_file_name', message: '無效的暫存音檔名稱。' });
            }

            const polled = await pollGeminiInteraction(interactionId);
            if (!polled.ok) {
                if (polled.terminal && uploadedFileName) {
                    await deleteGeminiFile(uploadedFileName);
                }
                return json(request, polled.status, {
                    error: polled.error,
                    transient: Boolean(polled.transient),
                    message: polled.message
                });
            }

            const interaction = polled.interaction;
            const status = String(interaction?.status ?? '').toLowerCase();
            if (status === 'in_progress' || status === 'queued' || status === 'pending' || status === 'running') {
                return json(request, 200, {
                    status: 'in_progress',
                    interactionId
                });
            }

            if (uploadedFileName) {
                await deleteGeminiFile(uploadedFileName);
            }

            if (status === 'completed') {
                try {
                    const parsed = parseGeminiStructuredOutput(interaction);
                    const usage = extractInteractionUsage(interaction);
                    return json(request, 200, {
                        status: 'completed',
                        interactionId,
                        episode: parsed.episode || '',
                        meta: {
                            model: String(interaction?.model || GEMINI_PRIMARY_MODEL),
                            thinkingLevel: GEMINI_PRIMARY_THINKING_LEVEL.toUpperCase(),
                            promptTokens: usage.promptTokens,
                            outputTokens: usage.outputTokens
                        },
                        generated: parsed.generated,
                        analysis: parsed.analysis
                    });
                } catch (error) {
                    return json(request, 502, {
                        error: 'gemini_parse_failed',
                        message: error instanceof Error ? error.message : 'Gemini 回傳格式無法解析。'
                    });
                }
            }

            const detail = extractGeminiErrorDetail(interaction).slice(0, 200);
            if (/(429|quota|rate.?limit|per.?day)/i.test(detail)) {
                const rate = classifyGeminiRateLimit(interaction);
                return json(request, 429, { error: rate.error, message: rate.message });
            }
            return json(request, 502, {
                error: 'gemini_interaction_failed',
                interactionStatus: status || 'unknown',
                message: `Gemini 背景分析未完成（${status || 'failed'}${detail ? `：${detail}` : ''}）。`
            });
        }

        if (action !== 'start') {
            return json(request, 400, { error: 'invalid_action', message: '不支援的操作類型。' });
        }

        const normalized = normalizeMediaUrl(body?.url);
        if (!normalized) {
            return json(request, 400, {
                error: 'invalid_youtube_url',
                message: '請貼上公開的 YouTube 影片連結或 Apple Podcast 單集連結（支援 youtube.com、youtu.be、podcasts.apple.com）。'
            });
        }
        if (normalized.sourceType === 'apple_podcast_missing_episode') {
            return json(request, 400, {
                error: 'invalid_apple_podcast_url',
                message: '請貼上 Apple Podcast「單集」連結（網址需包含 ?i= 單集編號，而非節目首頁）。'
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
            normalized.sourceType === 'apple_podcast'
                ? fetchApplePodcastMetadata(normalized.podcastId, normalized.episodeId, normalized.country)
                : fetchYouTubeMetadata(normalized.canonicalUrl, normalized.videoId),
            fetchSavedGooayePrompt(authorization)
        ]);
        const metadataMs = Date.now() - metadataStartedAt;

        if (metadata.unavailable) {
            const isPodcast = normalized.sourceType === 'apple_podcast';
            return json(request, 422, {
                error: isPodcast ? 'podcast_unavailable' : 'youtube_unavailable',
                message: isPodcast
                    ? (metadata.unavailableReason || '無法讀取這集 Apple Podcast 單集，請確認連結正確。')
                    : '無法讀取這支 YouTube 影片，請確認連結正確且影片為公開狀態。'
            });
        }

        let mediaInput;
        let uploadMs = null;
        if (normalized.sourceType === 'apple_podcast') {
            try {
                const displayName = `${metadata.episode || normalized.episodeId}.mp3`;
                uploadedAudioFile = await uploadAudioToGeminiFileApi(
                    metadata.audioUrl,
                    metadata.audioMimeType,
                    displayName,
                    AUDIO_UPLOAD_TIMEOUT_MS
                );
                uploadMs = uploadedAudioFile.uploadMs;
                mediaInput = {
                    kind: 'audio_file',
                    fileUri: uploadedAudioFile.uri,
                    mimeType: uploadedAudioFile.mimeType
                };
            } catch (error) {
                return json(request, 502, {
                    error: 'podcast_audio_upload_failed',
                    message: error instanceof Error ? error.message : '無法下載或上傳 Podcast 音檔，請稍後重試或改貼 YouTube 連結。',
                    diagnostics: {
                        sourceType: normalized.sourceType,
                        metadataMs
                    }
                });
            }
        } else {
            mediaInput = {
                kind: 'youtube',
                fileUri: normalized.canonicalUrl
            };
        }

        const effectivePrompt = dbPrompt || customPrompt.value || DEFAULT_GOOAYE_PROMPT;
        const promptSource = dbPrompt ? 'database' : (customPrompt.value ? 'request' : 'default');

        const gemini = await startGeminiInteraction(mediaInput, metadata, effectivePrompt);
        if (!gemini.ok) {
            return json(request, gemini.status, {
                error: gemini.error,
                message: gemini.message,
                diagnostics: {
                    sourceType: normalized.sourceType,
                    metadataMs,
                    uploadMs,
                    timeDetected: Boolean(metadata.time),
                    timeSource: metadata.timeSource ?? 'none',
                    attempts: gemini.attempts ?? []
                }
            });
        }

        const interactionStatus = String(gemini.interaction?.status ?? 'in_progress').toLowerCase();
        const baseMeta = {
            sourceType: normalized.sourceType,
            videoId: normalized.videoId ?? null,
            podcastId: normalized.podcastId ?? null,
            episodeId: normalized.episodeId ?? null,
            canonicalUrl: normalized.canonicalUrl,
            title: metadata.title,
            author: metadata.author,
            durationSeconds: metadata.durationSeconds,
            model: gemini.model,
            thinkingLevel: gemini.thinkingLevel,
            mediaMode: gemini.mediaMode,
            elapsedMs: Date.now() - startedAt,
            metadataMs,
            uploadMs,
            timeDetected: Boolean(metadata.time),
            timeSource: metadata.timeSource ?? 'none',
            promptSource,
            promptLength: effectivePrompt.length,
            attempts: gemini.attempts ?? []
        };

        if (interactionStatus === 'completed') {
            try {
                const parsed = parseGeminiStructuredOutput(gemini.interaction);
                const usage = extractInteractionUsage(gemini.interaction);
                const episode = metadata.episode || parsed.episode || '';
                return json(request, 200, {
                    status: 'completed',
                    interactionId: gemini.interactionId,
                    time: metadata.time,
                    episode,
                    meta: {
                        ...baseMeta,
                        promptTokens: usage.promptTokens,
                        outputTokens: usage.outputTokens
                    },
                    generated: parsed.generated,
                    analysis: parsed.analysis
                });
            } catch (error) {
                return json(request, 502, {
                    error: 'gemini_parse_failed',
                    message: error instanceof Error ? error.message : 'Gemini 回傳格式無法解析。',
                    diagnostics: {
                        sourceType: normalized.sourceType,
                        metadataMs,
                        uploadMs,
                        attempts: gemini.attempts ?? []
                    }
                });
            }
        }

        if (interactionStatus === 'failed' || interactionStatus === 'cancelled') {
            const detail = extractGeminiErrorDetail(gemini.interaction).slice(0, 200);
            return json(request, 502, {
                error: 'gemini_interaction_failed',
                message: `Gemini 背景分析未完成（${interactionStatus}${detail ? `：${detail}` : ''}）。`,
                diagnostics: {
                    sourceType: normalized.sourceType,
                    metadataMs,
                    uploadMs,
                    attempts: gemini.attempts ?? []
                }
            });
        }

        // 背景任務進行中：保留 Gemini 暫存音檔直到 poll 收到終止狀態或 cancel 時再刪除。
        keepUploadedAudioFile = true;
        return json(request, 202, {
            status: 'in_progress',
            interactionId: gemini.interactionId,
            uploadedFileName: uploadedAudioFile?.name ?? null,
            time: metadata.time,
            episode: metadata.episode,
            meta: baseMeta
        });
    } catch (error) {
        console.error('podcast-youtube-analyze failed', error?.name ?? 'Error');
        return json(request, 503, {
            error: 'analyze_temporarily_unavailable',
            message: 'Podcast／YouTube AI 分析暫時無法使用，請稍後重試。'
        });
    } finally {
        if (uploadedAudioFile?.name && !keepUploadedAudioFile) {
            await deleteGeminiFile(uploadedAudioFile.name);
        }
    }
});
