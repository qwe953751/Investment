// GitHub Actions 運算式（`${{ }}` 與 `if:`）的最小求值器，讓測試能回答「在這組步驟結果下，這一步到底會不會執行」。
// 一長串 && 與 || 的括號分組錯了，字串比對看不出來，求值一次就現形。
//
// 支援：字面值（'字串'、true、false、null、數字）、context 取值（steps.x.outcome、inputs.publish-only、a['b']、x[0]）、
//   ! < <= > >= == != && || 括號，success() failure() cancelled() always()，
//   contains() startsWith() endsWith() format() join() toJSON() fromJSON()。
// 不支援：物件篩選（steps.*.outcome）、hashFiles()；遇到會丟 SyntaxError，不會默默算錯。
//
// 語意照 GitHub 文件：字串比較不分大小寫；型別不同時先轉成數字（null→0、true→1、false→0、字串→數字）；
// && 與 || 短路並回傳運算元本身；沒有狀態函式的 if 會被隱含地加上 success() &&。
// 來源：Invest 專案 tests/helpers/workflow-expression.mjs（2026-10），2026-12-06 擴充函式、索引與比較運算子。

const TOKEN = /\s*(?:('(?:[^']|'')*')|(&&|\|\||==|!=|<=|>=|<|>|!|\(|\)|\[|\]|,|\.)|(-?\d+(?:\.\d+)?)|([A-Za-z_][\w-]*(?:\.[A-Za-z_][\w-]*)*))/y;

function tokenize(text) {
    const tokens = [];
    TOKEN.lastIndex = 0;
    while (TOKEN.lastIndex < text.length) {
        if (/^\s*$/.test(text.slice(TOKEN.lastIndex))) break;
        const match = TOKEN.exec(text);
        if (!match) throw new SyntaxError(`無法解析運算式：${text.slice(TOKEN.lastIndex)}`);
        if (match[1] !== undefined) tokens.push({ type: 'string', value: match[1].slice(1, -1).replaceAll("''", "'") });
        else if (match[2] !== undefined) tokens.push({ type: 'op', value: match[2] });
        else if (match[3] !== undefined) tokens.push({ type: 'number', value: Number(match[3]) });
        else tokens.push({ type: 'name', value: match[4] });
    }
    return tokens;
}

function toNumber(value) {
    if (value === null || value === undefined) return 0;
    if (typeof value === 'boolean') return value ? 1 : 0;
    if (typeof value === 'number') return value;
    if (typeof value === 'string') return value.trim() === '' ? 0 : Number(value);
    return NaN;
}

function looselyEqual(left, right) {
    const bothNull = (left === null || left === undefined) && (right === null || right === undefined);
    if (bothNull) return true;
    if (typeof left === 'string' && typeof right === 'string') return left.toLowerCase() === right.toLowerCase();
    if (typeof left === typeof right && left !== null && right !== null) return left === right;
    return toNumber(left) === toNumber(right);
}

function compare(left, right) {
    if (typeof left === 'string' && typeof right === 'string') {
        const a = left.toLowerCase();
        const b = right.toLowerCase();
        return a < b ? -1 : a > b ? 1 : 0;
    }
    const a = toNumber(left);
    const b = toNumber(right);
    if (Number.isNaN(a) || Number.isNaN(b)) return NaN;
    return a < b ? -1 : a > b ? 1 : 0;
}

export const truthy = value => !(value === null || value === undefined || value === false || value === 0 || value === '' || Number.isNaN(value));

/** GitHub 把運算式結果放進字串（run、env、with）時的轉法。 */
export function toActionsString(value) {
    if (value === null || value === undefined) return '';
    if (typeof value === 'boolean' || typeof value === 'number') return String(value);
    if (typeof value === 'string') return value;
    return JSON.stringify(value);
}

const STRING_FUNCTIONS = {
    contains: (search, item) => Array.isArray(search)
        ? search.some(element => looselyEqual(element, item))
        : toActionsString(search).toLowerCase().includes(toActionsString(item).toLowerCase()),
    startsWith: (text, prefix) => toActionsString(text).toLowerCase().startsWith(toActionsString(prefix).toLowerCase()),
    endsWith: (text, suffix) => toActionsString(text).toLowerCase().endsWith(toActionsString(suffix).toLowerCase()),
    format: (template, ...values) => toActionsString(template)
        .replace(/\{\{|\}\}|\{(\d+)\}/g, (token, index) => token === '{{' ? '{' : token === '}}' ? '}' : toActionsString(values[Number(index)])),
    join: (values, separator = ',') => Array.isArray(values) ? values.map(toActionsString).join(toActionsString(separator)) : toActionsString(values),
    toJSON: value => JSON.stringify(value, null, 2),
    fromJSON: text => JSON.parse(toActionsString(text))
};

/**
 * @param expression `${{ }}` 裡面的運算式
 * @param context    { steps, inputs, github, needs, env, matrix, ... } 加上 status：{ cancelled: boolean, failed: boolean }
 *                   failed＝前面是否有步驟失敗（success() 為 false）
 */
export function evaluate(expression, context = {}) {
    const tokens = tokenize(expression);
    let position = 0;
    const peek = () => tokens[position];
    const take = () => tokens[position++];
    const isOp = value => peek()?.type === 'op' && peek().value === value;
    const status = context.status ?? { cancelled: false, failed: false };

    const statusFunctions = {
        always: () => true,
        cancelled: () => status.cancelled,
        success: () => !status.cancelled && !status.failed,
        failure: () => !status.cancelled && status.failed
    };

    const member = (value, key) => {
        if (value === null || value === undefined) return null;
        if (Array.isArray(value) && typeof key === 'number') return value[key] ?? null;
        const name = toActionsString(key);
        if (typeof value !== 'object') return null;
        // GitHub 的屬性名稱不分大小寫；先找完全相同，再找大小寫不同的。
        if (Object.hasOwn(value, name)) return value[name] ?? null;
        const found = Object.keys(value).find(candidate => candidate.toLowerCase() === name.toLowerCase());
        return found === undefined ? null : value[found] ?? null;
    };

    function parseOr() {
        let left = parseAnd();
        while (isOp('||')) {
            take();
            const right = parseAnd();
            left = truthy(left) ? left : right;
        }
        return left;
    }

    function parseAnd() {
        let left = parseEquality();
        while (isOp('&&')) {
            take();
            const right = parseEquality();
            left = truthy(left) ? right : left;
        }
        return left;
    }

    function parseEquality() {
        let left = parseRelational();
        while (isOp('==') || isOp('!=')) {
            const operator = take().value;
            const right = parseRelational();
            left = operator === '==' ? looselyEqual(left, right) : !looselyEqual(left, right);
        }
        return left;
    }

    function parseRelational() {
        let left = parseUnary();
        while (isOp('<') || isOp('<=') || isOp('>') || isOp('>=')) {
            const operator = take().value;
            const result = compare(left, parseUnary());
            left = Number.isNaN(result) ? false
                : operator === '<' ? result < 0
                : operator === '<=' ? result <= 0
                : operator === '>' ? result > 0
                : result >= 0;
        }
        return left;
    }

    function parseUnary() {
        if (isOp('!')) {
            take();
            return !truthy(parseUnary());
        }
        return parsePostfix(parsePrimary());
    }

    function parsePostfix(value) {
        for (;;) {
            if (isOp('[')) {
                take();
                const key = parseOr();
                if (take()?.value !== ']') throw new SyntaxError('少了右中括號');
                value = member(value, key);
            } else if (isOp('.')) {
                take();
                const name = take();
                if (name?.type !== 'name') throw new SyntaxError('「.」後面要接屬性名稱');
                for (const part of name.value.split('.')) value = member(value, part);
            } else {
                return value;
            }
        }
    }

    function parseArguments() {
        const values = [];
        if (isOp(')')) {
            take();
            return values;
        }
        for (;;) {
            values.push(parseOr());
            const next = take();
            if (next?.value === ')') return values;
            if (next?.value !== ',') throw new SyntaxError('函式參數之間要用逗號分隔');
        }
    }

    function parsePrimary() {
        const token = take();
        if (!token) throw new SyntaxError('運算式提早結束');
        if (token.type === 'string' || token.type === 'number') return token.value;
        if (token.type === 'op' && token.value === '(') {
            const value = parseOr();
            if (take()?.value !== ')') throw new SyntaxError('少了右括號');
            return value;
        }
        if (token.type === 'name') {
            if (isOp('(')) {
                take();
                const args = parseArguments();
                if (Object.hasOwn(statusFunctions, token.value)) {
                    if (args.length) throw new SyntaxError(`${token.value}() 不接受參數`);
                    return statusFunctions[token.value]();
                }
                if (Object.hasOwn(STRING_FUNCTIONS, token.value)) return STRING_FUNCTIONS[token.value](...args);
                throw new SyntaxError(`未實作的函式：${token.value}()`);
            }
            if (token.value === 'true') return true;
            if (token.value === 'false') return false;
            if (token.value === 'null') return null;
            let value = context;
            for (const part of token.value.split('.')) value = member(value, part);
            return value;
        }
        throw new SyntaxError(`多餘的符號：${token.value}`);
    }

    const result = parseOr();
    if (position !== tokens.length) throw new SyntaxError(`運算式後面還有多的內容：${tokens[position].value}`);
    return result;
}

const STATUS_FUNCTION = /\b(?:success|failure|cancelled|always)\s*\(/;

/** 這個步驟在此情境下會不會執行。沒有狀態函式的 if 會被隱含加上 success() &&。 */
export function stepRuns(condition, context) {
    const expression = condition === null || condition === undefined ? 'success()'
        : STATUS_FUNCTION.test(condition) ? condition : `success() && (${condition})`;
    return truthy(evaluate(expression, context));
}

/** 把文字裡的 `${{ 運算式 }}` 換成值（GitHub 在執行 run 之前做的就是這種文字代換）。 */
export function interpolate(text, context) {
    return text.replace(/\$\{\{([\s\S]*?)\}\}/g, (_, expression) => toActionsString(evaluate(expression.trim(), context)));
}
