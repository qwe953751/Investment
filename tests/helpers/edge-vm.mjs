import { readFileSync } from 'node:fs';

const siteSession = readFileSync(new URL('../../supabase/functions/_shared/site-session.js', import.meta.url), 'utf8')
    .replace('export async function ', 'async function ');

// These fixtures execute the runtime in a classic VM context so Deno and its network boundaries can be replaced.
export function edgeVmSource(source) {
    return source.replace("import { siteSessionIsCurrent } from '../_shared/site-session.js';", () => siteSession);
}
