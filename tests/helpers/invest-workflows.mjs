// 只屬於這個 repo 的 workflow 測試輔助程式。通用的部分在 workflow-steps.mjs／workflow-expression.mjs
// （與 Skill/gha-workflow-tests 同一份，改那邊要一起改這裡）。
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { readWorkflow as readWorkflowFile } from './workflow-steps.mjs';

/** 依檔名讀 .github/workflows/ 底下的 workflow。 */
export function readWorkflow(name) {
    return readWorkflowFile(fileURLToPath(new URL(`../../.github/workflows/${name}`, import.meta.url)));
}

/** 取出 backup-bundle.py 的 PROTECTED 清單，讓測試的假備份跟正式的覆蓋範圍一致。 */
export async function protectedTables() {
    const source = await readFile(new URL('../../scripts/backup-bundle.py', import.meta.url), 'utf8');
    const block = /PROTECTED = \(([\s\S]*?)\)/.exec(source)[1];
    return [...block.matchAll(/'([a-z_0-9]+)'/g)].map(match => match[1]);
}
