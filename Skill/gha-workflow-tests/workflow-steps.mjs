// 從 GitHub Actions workflow 原文取出 job、步驟、條件、env 與 run 腳本，讓測試能「真的執行」YAML 裡的 shell，
// 或對 if 條件做語意求值（見 workflow-expression.mjs）。只用 node 內建模組，不需要 YAML 套件。
//
// 縮排自動偵測（2 格、4 格、steps 項目與 steps: 同一欄都可以）。支援 `run: |`、`|-`、`|+`、`>`、`>-`（摺疊為簡化版）與單行 run。
// 只處理一般 workflow 的寫法；遇到認不得的結構會丟錯，不會默默回傳錯的內容。
//
// 回傳的「步驟原文」已正規化：步驟的欄位（name、id、if、run…）都在第 0 欄，方便用 /^if:/m 這類正規表示式檢查。
// 來源：Invest 專案 tests/helpers/workflow-steps.mjs（2026-10，原本寫死 2/6/8/10 格縮排），2026-12-06 改寫成通用版。
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { interpolate } from './workflow-expression.mjs';

export async function readWorkflow(path) {
    return (await readFile(path, 'utf8')).replaceAll('\r\n', '\n');
}

export function escapeRegex(text) {
    return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

const indentOf = line => line.length - line.trimStart().length;
const isBlank = line => line.trim() === '';
const isComment = line => line.trimStart().startsWith('#');

/** workflow 裡所有 job 的名稱（依出現順序）。 */
export function jobNames(workflow) {
    const { lines, jobsAt, jobIndent } = locateJobs(workflow);
    return lines
        .filter((line, index) => index > jobsAt && !isBlank(line) && !isComment(line) && indentOf(line) === jobIndent)
        .map(line => /^\s*([^:\s]+):/.exec(line)?.[1])
        .filter(Boolean);
}

function locateJobs(workflow) {
    const lines = workflow.split('\n');
    const jobsAt = lines.findIndex(line => /^jobs:\s*(#.*)?$/.test(line));
    if (jobsAt < 0) throw new Error('找不到 jobs:');
    const first = lines.findIndex((line, index) => index > jobsAt && !isBlank(line) && !isComment(line));
    if (first < 0) throw new Error('jobs: 底下沒有 job');
    return { lines, jobsAt, jobIndent: indentOf(lines[first]) };
}

/** 取出 `<jobName>:` 這個 job 的原文（到下一個同層 job 或檔尾）。 */
export function jobBlock(workflow, jobName) {
    const { lines, jobsAt, jobIndent } = locateJobs(workflow);
    const key = new RegExp(`^ {${jobIndent}}${escapeRegex(jobName)}:\\s*(#.*)?$`);
    const start = lines.findIndex((line, index) => index > jobsAt && key.test(line));
    if (start < 0) throw new Error(`找不到 job：${jobName}`);
    let end = start + 1;
    while (end < lines.length && (isBlank(lines[end]) || indentOf(lines[end]) > jobIndent)) end++;
    while (end > start + 1 && isBlank(lines[end - 1])) end--;
    return lines.slice(start, end).join('\n') + '\n';
}

/** 一個 job 裡所有步驟的原文（依出現順序，已正規化成欄位在第 0 欄）。 */
export function stepBlocks(job) {
    const lines = job.split('\n');
    const stepsAt = lines.findIndex(line => /^\s+steps:\s*(#.*)?$/.test(line));
    if (stepsAt < 0) return [];
    const firstItem = lines.findIndex((line, index) => index > stepsAt && !isBlank(line) && !isComment(line));
    if (firstItem < 0 || !/^\s*-(\s|$)/.test(lines[firstItem])) return [];
    const itemIndent = indentOf(lines[firstItem]);

    const steps = [];
    let current = null;
    for (let index = firstItem; index < lines.length; index++) {
        const line = lines[index];
        if (!isBlank(line) && indentOf(line) < itemIndent) break;
        if (!isBlank(line) && indentOf(line) === itemIndent) {
            if (/^\s*-(\s|$)/.test(line)) {
                current = [line];
                steps.push(current);
                continue;
            }
            if (!isComment(line)) break; // steps 項目與 steps: 同一欄時，下一個 job 欄位會落在這一欄
        }
        current?.push(line);
    }
    return steps.map(normalizeStep);
}

function normalizeStep(lines) {
    const match = /^( *)-( +|$)/.exec(lines[0]);
    const fieldIndent = match[1].length + 1 + match[2].length;
    const all = [' '.repeat(fieldIndent) + lines[0].slice(fieldIndent), ...lines.slice(1)];
    while (all.length > 1 && isBlank(all.at(-1))) all.pop();
    // 夾在步驟之間、縮排較淺的註解行一律歸到上一步，正規化後落在第 0 欄，不會被當成欄位。
    return all.map(line => line.slice(Math.min(indentOf(line), fieldIndent))).join('\n') + '\n';
}

/** 依步驟名稱（`name:` 的值，完全相符）找步驟原文。 */
export function stepBlock(job, name) {
    const found = stepBlocks(job).find(step => stepName(step) === name);
    if (!found) throw new Error(`找不到步驟：${name}`);
    return found;
}

/** 依步驟 id 找步驟原文。 */
export function stepById(job, id) {
    const found = stepBlocks(job).find(step => stepId(step) === id);
    if (!found) throw new Error(`找不到步驟 id：${id}`);
    return found;
}

function plainValue(text) {
    const value = text.trim();
    if (value.startsWith("'")) {
        const match = /^'((?:[^']|'')*)'/.exec(value);
        if (!match) throw new Error(`單引號字串沒有結尾：${value}`);
        return match[1].replaceAll("''", "'");
    }
    if (value.startsWith('"')) {
        const match = /^"((?:[^"\\]|\\.)*)"/.exec(value);
        if (!match) throw new Error(`雙引號字串沒有結尾：${value}`);
        return match[1].replace(/\\(["\\/nt])/g, (_, char) => ({ n: '\n', t: '\t' }[char] ?? char));
    }
    return value.replace(/\s+#.*$/, '');
}

/** 讀步驟的一個欄位（單行、引號或 block scalar）。沒有這個欄位回傳 null。 */
export function stepField(step, key) {
    const lines = step.split('\n');
    const keyPattern = new RegExp(`^${escapeRegex(key)}:(?:[ \\t]+(.*))?$`);
    const at = lines.findIndex(line => keyPattern.test(line));
    if (at < 0) return null;
    const rest = (keyPattern.exec(lines[at])[1] ?? '').trim();
    const block = /^([|>])([+-]?)(\d*)\s*(#.*)?$/.exec(rest);
    if (!block) return plainValue(rest);

    const body = [];
    for (let index = at + 1; index < lines.length; index++) {
        if (!isBlank(lines[index]) && indentOf(lines[index]) === 0) break;
        body.push(lines[index]);
    }
    const trailing = [];
    while (body.length && isBlank(body.at(-1))) trailing.unshift(body.pop());
    const contentLines = body.filter(line => !isBlank(line));
    if (!contentLines.length) return '';
    const indent = block[3] ? Number(block[3]) : Math.min(...contentLines.map(indentOf));
    const content = body.map(line => line.slice(Math.min(indentOf(line), indent)));

    const [, style, chomping] = block;
    let text;
    if (style === '|') {
        text = content.join('\n');
    } else {
        // 摺疊（>）的簡化版：連續的非空行用空白接起來，空行變換行。
        const paragraphs = [];
        let current = [];
        for (const line of content) {
            if (isBlank(line)) {
                if (current.length) paragraphs.push(current.join(' '));
                current = [];
            } else {
                current.push(line.trim());
            }
        }
        if (current.length) paragraphs.push(current.join(' '));
        text = paragraphs.join('\n');
    }
    if (chomping === '-') return text;
    if (chomping === '+') return text + '\n' + trailing.map(() => '\n').join('');
    return text + '\n';
}

export const stepName = step => stepField(step, 'name');
export const stepId = step => stepField(step, 'id');
export const stepShell = step => stepField(step, 'shell');
export const stepUses = step => stepField(step, 'uses');

/** `if:` 的運算式（去掉外層的 `${{ }}`）；沒有 if 回傳 null。 */
export function stepIf(step) {
    const raw = stepField(step, 'if');
    if (raw === null) return null;
    const text = raw.trim();
    const wrapped = /^\$\{\{([\s\S]*)\}\}$/.exec(text);
    return (wrapped ? wrapped[1] : text).trim();
}

/** `run:` 的腳本內容；沒有 run 就丟錯（uses 步驟沒有 run）。 */
export function stepRun(step) {
    const run = stepField(step, 'run');
    if (run === null) throw new Error(`這個步驟沒有 run：${stepName(step) ?? stepUses(step) ?? '(無名稱)'}`);
    return run;
}

/** 步驟 header（`run:` 之前）的原文，用來檢查 id、if、continue-on-error、env 等欄位。 */
export function stepHeader(step) {
    const index = step.search(/^run:/m);
    return index < 0 ? step : step.slice(0, index);
}

/** 讀步驟的單層 mapping（env、with）。值是原文字串，裡面的 `${{ }}` 不代換。 */
export function stepMapping(step, key) {
    const lines = step.split('\n');
    const at = lines.findIndex(line => new RegExp(`^${escapeRegex(key)}:\\s*(#.*)?$`).test(line));
    if (at < 0) return {};
    const result = {};
    let childIndent = null;
    for (let index = at + 1; index < lines.length; index++) {
        const line = lines[index];
        if (isBlank(line) || isComment(line)) continue;
        const indent = indentOf(line);
        if (indent === 0) break;
        childIndent ??= indent;
        if (indent !== childIndent) continue;
        const match = /^\s*([^:#\s][^:]*?):(?:\s+(.*))?$/.exec(line);
        if (!match) continue;
        const value = (match[2] ?? '').trim();
        if (/^[|>]/.test(value)) throw new Error(`${key}.${match[1]} 是多行值，這個輔助程式不支援`);
        result[match[1].trim()] = plainValue(value);
    }
    return result;
}

export const stepEnv = step => stepMapping(step, 'env');
export const stepWith = step => stepMapping(step, 'with');

function parseCommandFile(text) {
    const result = {};
    const lines = text.split('\n');
    for (let index = 0; index < lines.length; index++) {
        const line = lines[index];
        if (!line) continue;
        const heredoc = /^([^=<]+)<<(.+)$/.exec(line);
        if (heredoc) {
            const [, name, delimiter] = heredoc;
            const value = [];
            index++;
            while (index < lines.length && lines[index] !== delimiter) value.push(lines[index++]);
            if (index >= lines.length) throw new Error(`${name} 的 heredoc 沒有結尾 ${delimiter}`);
            result[name] = value.join('\n');
            continue;
        }
        const equal = line.indexOf('=');
        if (equal > 0) result[line.slice(0, equal)] = line.slice(equal + 1);
    }
    return result;
}

function shellCommand(shell, scriptPath) {
    // 預設值照 GitHub 文件：沒寫 shell 是 `bash -e {0}`；寫 `shell: bash` 是 `bash --noprofile --norc -eo pipefail {0}`。
    if (shell === null) return ['bash', '-e', scriptPath];
    if (shell === 'bash') return ['bash', '--noprofile', '--norc', '-eo', 'pipefail', scriptPath];
    if (shell === 'sh') return ['sh', '-e', scriptPath];
    if (shell.includes('{0}')) return shell.split(/\s+/).map(part => part === '{0}' ? scriptPath : part);
    throw new Error(`不支援的 shell：${shell}（只支援 bash、sh 或含 {0} 的自訂 shell）`);
}

/**
 * 用跟 Actions 相同的 shell 參數真的執行一個步驟的 run 腳本。
 * - run 與 env 裡的 `${{ }}` 先用 context 代換（GitHub 在執行前做的就是文字代換）。
 * - 提供 GITHUB_OUTPUT／GITHUB_ENV／GITHUB_STEP_SUMMARY 暫存檔，回傳解析後的 outputs 與 env。
 * - 子程序繼承 process.env；用 options.env 覆寫（例如把放了假 dotnet、假 date 的資料夾接到 PATH 最前面）。
 * @returns {{ status: number|null, stdout: string, stderr: string, outputs: object, env: object, summary: string }}
 */
export function runStep(step, { context = {}, env = {}, cwd = process.cwd(), timeout = 60_000 } = {}) {
    const directory = mkdtempSync(join(tmpdir(), 'workflow-step-'));
    try {
        const files = {
            GITHUB_OUTPUT: join(directory, 'output'),
            GITHUB_ENV: join(directory, 'env'),
            GITHUB_STEP_SUMMARY: join(directory, 'summary')
        };
        for (const file of Object.values(files)) writeFileSync(file, '');
        const script = join(directory, 'step.sh');
        writeFileSync(script, interpolate(stepRun(step), context));
        const stepVariables = Object.fromEntries(Object.entries(stepEnv(step)).map(([name, value]) => [name, interpolate(value, context)]));
        const [command, ...args] = shellCommand(stepShell(step), script);
        const result = spawnSync(command, args, {
            cwd,
            encoding: 'utf8',
            timeout,
            env: { ...process.env, ...stepVariables, ...env, ...files }
        });
        if (result.error) throw result.error;
        return {
            status: result.status,
            stdout: result.stdout,
            stderr: result.stderr,
            outputs: parseCommandFile(readFileSync(files.GITHUB_OUTPUT, 'utf8')),
            env: parseCommandFile(readFileSync(files.GITHUB_ENV, 'utf8')),
            summary: readFileSync(files.GITHUB_STEP_SUMMARY, 'utf8')
        };
    } finally {
        rmSync(directory, { recursive: true, force: true });
    }
}
