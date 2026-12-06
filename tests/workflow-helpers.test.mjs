// tests/helpers/workflow-steps.mjs 與 workflow-expression.mjs 本身的測試（與 Skill/gha-workflow-tests 同一份）。
import assert from 'node:assert/strict';
import test from 'node:test';
import { evaluate, interpolate, stepRuns } from './helpers/workflow-expression.mjs';
import {
    jobBlock, jobNames, runStep, stepBlock, stepBlocks, stepById, stepEnv, stepHeader, stepIf, stepName, stepRun, stepUses, stepWith
} from './helpers/workflow-steps.mjs';

const TWO_SPACES = `name: demo
on:
  workflow_dispatch:
    inputs:
      publish-only:
        type: boolean
        default: true

jobs:
  # 第一個 job 前面的註解
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          ref: data
          path: data

      # 夾在步驟之間的註解
      - name: 單元測試
        id: unit_tests
        continue-on-error: true
        run: dotnet test

      - name: 發布
        if: \${{ !cancelled() && steps.unit_tests.outcome == 'success' }}
        env:
          MODE: "\${{ inputs.publish-only && 'publish' || 'full' }}"
          PLAIN: hello # 行尾註解
        run: |
          echo "mode=$MODE" >> "$GITHUB_OUTPUT"
          if [ "$MODE" = publish ]; then
              echo 只發布
          fi

  alert:
    needs: build
    runs-on: ubuntu-latest
    steps:
      - name: 警報
        if: >-
          always() &&
          needs.build.result == 'failure'
        run: echo alert
`;

const FOUR_SPACES = `jobs:
    test:
        runs-on: ubuntu-latest
        steps:
        -   name: 第一步
            run: |-
                echo one
                echo two
        -   name: 第二步
            if: github.event_name == 'schedule'
            shell: bash
            run: echo "\${{ github.event_name }}"
        outputs:
            done: \${{ steps.x.outputs.done }}
`;

test('jobNames／jobBlock：自動偵測縮排，註解不算 job', () => {
    assert.deepEqual(jobNames(TWO_SPACES), ['build', 'alert']);
    assert.deepEqual(jobNames(FOUR_SPACES), ['test']);
    const build = jobBlock(TWO_SPACES, 'build');
    assert.match(build, /^ {2}build:\n/);
    assert.doesNotMatch(build, /alert:/);
    assert.throws(() => jobBlock(TWO_SPACES, 'missing'), /找不到 job/);
});

test('stepBlocks：uses 步驟、步驟之間的註解、2 格與 4 格', () => {
    const steps = stepBlocks(jobBlock(TWO_SPACES, 'build'));
    assert.equal(steps.length, 3);
    assert.equal(stepUses(steps[0]), 'actions/checkout@v4');
    assert.deepEqual(stepWith(steps[0]), { ref: 'data', path: 'data' });
    assert.equal(stepName(steps[1]), '單元測試');

    const four = stepBlocks(jobBlock(FOUR_SPACES, 'test'));
    assert.equal(four.length, 2, 'steps 後面的 outputs: 不能被當成步驟');
    assert.equal(stepName(four[1]), '第二步');
    assert.doesNotMatch(four[1], /outputs/, 'steps 後面的 job 欄位不能被併進最後一步');
});

test('stepIf：去掉 ${{ }}、沒有包的寫法、摺疊的多行 if', () => {
    const build = jobBlock(TWO_SPACES, 'build');
    assert.equal(stepIf(stepBlock(build, '發布')), "!cancelled() && steps.unit_tests.outcome == 'success'");
    assert.equal(stepIf(stepBlock(build, '單元測試')), null);
    assert.equal(stepIf(stepBlock(jobBlock(TWO_SPACES, 'alert'), '警報')), "always() && needs.build.result == 'failure'");
    assert.equal(stepIf(stepBlock(jobBlock(FOUR_SPACES, 'test'), '第二步')), "github.event_name == 'schedule'");
});

test('stepRun：| 保留內部縮排並以換行結尾、|- 不帶結尾換行、單行 run', () => {
    const build = jobBlock(TWO_SPACES, 'build');
    assert.equal(stepRun(stepBlock(build, '發布')),
        'echo "mode=$MODE" >> "$GITHUB_OUTPUT"\nif [ "$MODE" = publish ]; then\n    echo 只發布\nfi\n');
    assert.equal(stepRun(stepBlock(build, '單元測試')), 'dotnet test');
    assert.equal(stepRun(stepBlock(jobBlock(FOUR_SPACES, 'test'), '第一步')), 'echo one\necho two');
    assert.throws(() => stepRun(stepBlocks(build)[0]), /沒有 run/);
});

test('stepHeader／stepById／stepEnv：引號、行尾註解', () => {
    const build = jobBlock(TWO_SPACES, 'build');
    assert.match(stepHeader(stepById(build, 'unit_tests')), /^continue-on-error: true$/m);
    assert.deepEqual(stepEnv(stepBlock(build, '發布')), {
        MODE: "${{ inputs.publish-only && 'publish' || 'full' }}",
        PLAIN: 'hello'
    });
});

test('求值器：優先順序、短路、大小寫、型別轉換、隱含 success()', () => {
    const context = { a: { b: 'Success' }, inputs: { 'publish-only': null }, steps: {} };
    assert.equal(evaluate("a.b == 'success'", context), true, '字串比較不分大小寫');
    assert.equal(evaluate('true || false && false', context), true, '&& 優先於 ||');
    assert.equal(evaluate('(true || false) && false', context), false);
    assert.equal(evaluate('!false && !(1 == 2)', context), true);
    assert.equal(evaluate('inputs.publish-only != true', context), true, 'null 轉成 0，不等於 true');
    assert.equal(evaluate("steps.missing.outcome == 'success'", context), false, '不存在的 context 是 null');
    assert.equal(evaluate("'' || 'fallback'", context), 'fallback', '|| 回傳運算元本身');
    assert.equal(stepRuns('steps.x == 1', { steps: { x: 1 }, status: { failed: true } }), false, '沒有狀態函式時隱含 success()');
    assert.equal(stepRuns('!cancelled() && steps.x == 1', { steps: { x: 1 }, status: { failed: true } }), true);
    assert.equal(stepRuns(null, { status: { failed: true } }), false, '沒有 if 等於 success()');
    assert.throws(() => evaluate('(true', context), SyntaxError);
    assert.throws(() => evaluate('true false', context), SyntaxError);
    assert.throws(() => evaluate('hashFiles(\'x\')', context), /未實作/);
});

test('求值器：函式、索引、比較運算子', () => {
    const context = { github: { event: { labels: ['Bug', 'ui'] }, ref: 'refs/heads/main' }, matrix: { os: 'linux' }, n: '10' };
    assert.equal(evaluate("contains(github.event.labels, 'bug')", context), true);
    assert.equal(evaluate("contains('Hello', 'ELL')", context), true);
    assert.equal(evaluate("startsWith(github.ref, 'refs/heads/')", context), true);
    assert.equal(evaluate("endsWith(github.ref, '/MAIN')", context), true);
    assert.equal(evaluate("format('{0}-{1} {{x}}', 'a', 1)", context), 'a-1 {x}');
    assert.equal(evaluate("join(github.event.labels, '+')", context), 'Bug+ui');
    assert.equal(evaluate("fromJSON('{\"a\":[1,2]}').a[1]", context), 2);
    assert.equal(evaluate("matrix['os'] == 'Linux'", context), true);
    assert.equal(evaluate('github.event.labels[0]', context), 'Bug');
    assert.equal(evaluate('n > 9 && n <= 10', context), true, '字串轉數字比較');
    assert.equal(evaluate("'b' > 'A'", context), true, '字串比較不分大小寫');
});

test('interpolate：null 變空字串、布林變 true／false', () => {
    const context = { inputs: { flag: true, missing: null }, github: { event_name: 'schedule' } };
    assert.equal(interpolate('a=${{ inputs.flag }} b=${{ inputs.missing }} c=${{ github.event_name }}', context), 'a=true b= c=schedule');
});

const skipShell = process.platform === 'win32' ? '這些步驟是 bash，只在 macOS／Linux 驗證' : false;

test('runStep：代換 env、寫 GITHUB_OUTPUT（含 heredoc）', { skip: skipShell }, () => {
    const step = stepBlock(jobBlock(TWO_SPACES, 'build'), '發布');
    const result = runStep(step, { context: { inputs: { 'publish-only': true } } });
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.outputs.mode, 'publish');
    assert.match(result.stdout, /只發布/);

    const full = runStep(step, { context: { inputs: { 'publish-only': false } } });
    assert.equal(full.outputs.mode, 'full');

    const heredoc = stepBlocks(`jobs:
  j:
    steps:
      - run: |
          {
            echo "body<<EOF"
            echo "第一行"
            echo "第二行"
            echo "EOF"
          } >> "$GITHUB_OUTPUT"
          echo "FROM_STEP=1" >> "$GITHUB_ENV"
`)[0];
    const multi = runStep(heredoc);
    assert.equal(multi.outputs.body, '第一行\n第二行');
    assert.equal(multi.env.FROM_STEP, '1');
});

test('runStep：預設 shell 是 bash -e（沒有 pipefail）；shell: bash 才有 pipefail', { skip: skipShell }, () => {
    const make = shell => stepBlocks(`jobs:
  j:
    steps:
      - name: x
${shell ? `        shell: ${shell}\n` : ''}        run: |
          false | true
          echo 還在
`)[0];
    const plain = runStep(make(null));
    assert.equal(plain.status, 0);
    assert.match(plain.stdout, /還在/);
    const strict = runStep(make('bash'));
    assert.notEqual(strict.status, 0, 'pipefail 讓管線前段失敗也算失敗');

    const failing = stepBlocks('jobs:\n  j:\n    steps:\n      - run: |\n          false\n          echo 不該出現\n')[0];
    const failed = runStep(failing);
    assert.notEqual(failed.status, 0);
    assert.doesNotMatch(failed.stdout, /不該出現/);
});
