globalThis.assetStockReviewPreview = (() => {
    const query = new URLSearchParams(location.search);
    const localHost = ['127.0.0.1', 'localhost'].includes(location.hostname);
    const localPreview = localHost && query.get('preview') === 'stock-review-v1';
    const basic = new Intl.NumberFormat('zh-TW', { maximumFractionDigits: 4 });
    const decimals = new Intl.NumberFormat('zh-TW', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const imported = new Set();
    let accountId = '';
    let reviewRoutePending = query.get('section') === 'stock-review';
    let panel;

    function el(tag, text = '', classes = '') {
        const element = document.createElement(tag);
        element.textContent = text;
        element.className = classes;
        return element;
    }

    function reviewAccess() {
        return localPreview || (!localHost && canAccessPrivateNotes());
    }

    const reviewTable = 'asset_stock_review';
    const pendingReviewOutcome = { status: 'pending', nextDate: null, heat: null, excess: null };
    const holdingChangeLabels = { added: '新增', removed: '移出', adjusted: '股數變動' };

    async function reviewRows(filter, columns) {
        return fetchAuthenticatedAllRows(reviewTable, columns, filter, 15000);
    }

    async function updateReview(row, fields) {
        const filter = 'account_id=eq.' + encodeURIComponent(row.accountId)
            + '&snapshot_date=eq.' + encodeURIComponent(row.date);
        for (const allowRetry of [true, false]) {
            if (!reviewAccess() || !authAccessToken || !supabase) break;
            const response = await fetch(supabase.url + '/rest/v1/' + reviewTable + '?' + filter, {
                method: 'PATCH', headers: {
                    apikey: supabase.anonKey, Authorization: 'Bearer ' + authAccessToken,
                    'Content-Type': 'application/json', Prefer: 'return=representation'
                },
                body: JSON.stringify(fields)
            });
            if (response.status === 401 && allowRetry && await refreshAuthAccessToken()) continue;
            if (response.ok && (await response.json()).length === 1) return;
            break;
        }
        throw new Error('暫時無法儲存持倉紀錄，請確認登入後再試。');
    }

    async function productionReport(payload) {
        if (!reviewAccess()) throw new Error('請以最高權限登入選股復盤。');
        const filter = '&account_id=eq.' + encodeURIComponent(payload.accountId);
        const [latest] = await reviewRows(filter + '&captured_at=not.is.null&order=snapshot_date.desc&limit=1',
            'snapshot_date,reason');
        const marketToday = new Intl.DateTimeFormat('sv-SE', {
            timeZone: payload.market === '美股' ? 'America/New_York' : 'Asia/Taipei'
        }).format(new Date());
        // 2027-01 以前的美股補登記的是台北日期，可能比美國日期早一天，仍要看得到。
        const today = latest?.snapshot_date > marketToday ? latest.snapshot_date : marketToday;
        const through = payload.through && payload.through < today ? payload.through : today;
        const first = new Date(through + 'T00:00:00Z');
        first.setUTCDate(first.getUTCDate() + 1 - payload.range);
        const from = first.toISOString().slice(0, 10);
        const rows = await reviewRows(
            filter + '&snapshot_date=gte.' + from + '&snapshot_date=lte.' + through + '&order=snapshot_date.desc',
            'snapshot_date,captured_at,holdings,reason,note,comparison,summaries,ocr_applied');
        const facts = rows.find(row => row.snapshot_date === through)?.summaries?.[payload.range];
        const days = rows.filter(row => row.captured_at).map(row => ({
            day: { date: row.snapshot_date, capturedAt: row.captured_at, holdings: row.holdings, reason: row.reason, note: row.note },
            comparisonPending: row.ocr_applied && row.comparison == null,
            previousDate: row.comparison?.previousDate ?? null,
            added: row.comparison?.added ?? [], removed: row.comparison?.removed ?? [],
            adjusted: row.comparison?.adjusted ?? [], outcome: row.comparison?.outcome ?? pendingReviewOutcome
        }));
        const baselineDate = days.at(-1)?.previousDate;
        let baseline = null;
        if (baselineDate && baselineDate < from) {
            const [prior] = await reviewRows(filter + '&snapshot_date=eq.' + baselineDate
                + '&captured_at=not.is.null', 'holdings');
            if (prior) baseline = { date: baselineDate, holdings: prior.holdings };
        }
        return { from, through, days, baseline, summary: facts?.summary ?? null, strategies: facts?.strategies ?? [],
            reason: latest?.reason ?? '', reasonDate: latest?.snapshot_date ?? null };
    }

    async function api(payload, signal) {
        if (!localPreview) {
            if (payload.action === 'report') return productionReport(payload);
            const fields = payload.action === 'note' ? { note: payload.note || null } : { reason: payload.reason };
            return updateReview(payload, fields);
        }
        const response = await fetch('/preview/stock-review', {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload), signal
        });
        if (!response.ok) throw new Error('暫時無法存取本機持倉紀錄，請稍後再試。');
        return response.status === 204 ? null : response.json();
    }

    async function sync(accounts, holdings, at) {
        if (!reviewAccess()) return;
        if (!localPreview) {
            if (open && panel?.element.isConnected) panel.synced(holdings.filter(row => row.accountId === accountId));
            return;
        }
        try {
            const batches = accounts.filter(account => ['台股', '美股'].includes(account.market)).map(account => {
                const positions = StockReviewRecords.holdings(holdings.filter(row => row.accountId === account.id));
                let legacy = {};
                if (!imported.has(account.id)) {
                    const old = localStorage.getItem('invest:stock-review:v1:' + account.id);
                    try { legacy = StockReviewRecords.legacy(old); } catch { /* The original browser data remains intact. */ }
                }
                return { id: account.id, market: account.market, holdings: positions, ...legacy };
            });
            if (!batches.length) return;
            await api({ action: 'capture', accounts: batches, at: new Date(at).toISOString() });
            for (const batch of batches) imported.add(batch.id);
            const current = batches.find(batch => batch.id === accountId);
            if (current && open && panel?.element.isConnected)
                panel.synced(current.holdings);
        } catch (error) {
            if (open && panel?.element.isConnected) panel.showStatus('本次持倉同步未完成，下一輪會再讀取。');
        }
    }

    function table(headers, rows, label, columns = []) {
        const region = el('div', '', 'stock-review-scroll');
        region.tabIndex = 0;
        region.setAttribute('role', 'region');
        region.setAttribute('aria-label', label);
        const grid = el('table', '', 'asset-preview-table stock-review-table');
        const header = grid.createTHead().insertRow();
        for (const [index, content] of headers.entries()) {
            const cell = el('th', '', columns[index] ?? '');
            cell.scope = 'col';
            cell.append(content);
            header.append(cell);
        }
        const body = grid.createTBody();
        for (const row of rows) {
            const line = body.insertRow();
            for (const [index, item] of row.entries()) {
                const cell = line.insertCell();
                cell.className = columns[index] ?? '';
                if (typeof item === 'string') cell.textContent = item;
                else cell.append(item);
            }
        }
        region.append(grid);
        return region;
    }

    function percent(value, unit = '%') {
        return value == null ? '—' : (value > 0 ? '+' : '') + decimals.format(value) + unit;
    }

    function outcomeText(outcome) {
        return {
            pending: '待下一交易日行情', missing: '行情不足', unavailable: '當日無交易行情', empty: '空倉'
        }[outcome.status] ?? percent(outcome.excess, ' 個百分點');
    }

    function signed(value, unit) {
        return el('span', percent(value, unit), assetSignClass(value));
    }

    function holdingDetailRows(row, previousHoldings) {
        const previous = new Map(previousHoldings.map(holding => [holding.ticker, holding]));
        const current = new Map(row.day.holdings.map(holding => [holding.ticker, holding]));
        const rows = [];
        for (const kind of Object.keys(holdingChangeLabels)) {
            for (const ticker of row[kind]) {
                const holding = kind === 'removed' ? previous.get(ticker) : current.get(ticker);
                const before = kind === 'added' ? 0 : previous.get(ticker)?.quantity;
                const after = kind === 'removed' ? 0 : holding?.quantity;
                rows.push({ ticker, name: holding?.name || ticker, kind, before, after, cost: holding?.cost });
                current.delete(ticker);
            }
        }
        for (const holding of current.values()) {
            rows.push({ ticker: holding.ticker, name: holding.name || holding.ticker, kind: '',
                before: previous.get(holding.ticker)?.quantity, after: holding.quantity, cost: holding.cost });
        }
        return rows;
    }

    function compareHoldingDetails(a, b, key, descending) {
        const value = row => key === 'cost' ? row.cost
            : row.before == null || row.after == null ? null : row.after - row.before;
        const left = value(a);
        const right = value(b);
        if (left == null) return right == null ? 0 : 1;
        if (right == null) return -1;
        return descending ? right - left : left - right;
    }

    function shareText(quantity) {
        return quantity == null ? '—' : basic.format(quantity);
    }

    function holdingDetailCells(row, market) {
        const symbol = el('div', row.name, 'stock-review-symbol');
        if (row.name !== row.ticker) symbol.append(el('small', row.ticker));
        const cost = el('span', row.cost == null ? '—' : assetCurrencyForMarket(row.cost, market), 'stock-review-holding-value');
        if (row.kind === 'removed') cost.append(el('small', '原成本'));
        const change = el('span', '—', 'stock-review-holding-value');
        if (row.kind) {
            change.replaceChildren(el('strong', holdingChangeLabels[row.kind], 'stock-review-change-' + row.kind),
                el('small', shareText(row.before) + ' → ' + shareText(row.after)));
        }
        return [symbol, shareText(row.after), cost, change];
    }

    function makePanel(view) {
        const card = el('section', '', 'asset-dashboard-config-card stock-review-card');
        const heading = el('header', '', 'stock-review-header');
        const headingText = el('div');
        const subtitle = el('p', '各帳戶每日保存整份持股與股數，依日期比較換股與市場表現。', 'stock-review-copy');
        headingText.append(el('h2', '每日持倉復盤'), subtitle);
        const controls = el('div', '', 'stock-review-controls');
        const ranges = el('div', '', 'stock-review-ranges');
        ranges.setAttribute('role', 'group');
        ranges.setAttribute('aria-label', '分析期間');
        const rangeButtons = new Map();
        for (const days of [7, 30, 60]) {
            const button = assetButton('近 ' + days + ' 天', 'asset-secondary-button', () => {
                range = days;
                void load();
            });
            rangeButtons.set(days, button);
            ranges.append(button);
        }
        const exampleButton = assetButton('加入 30 天模擬', 'asset-secondary-button', () => {
            example = !example;
            if (example) range = 60;
            selected = '';
            void load();
        });
        const through = el('input', '', 'stock-review-through');
        through.type = 'date';
        through.setAttribute('aria-label', '分析截至日期');
        through.title = '分析截至日期';
        const dateLabel = el('label', '截至', 'stock-review-date-control');
        dateLabel.append(through);
        through.addEventListener('change', () => { selected = ''; void load(); });
        controls.append(ranges, dateLabel);
        if (localPreview) controls.append(exampleButton);
        heading.append(headingText, controls);

        const status = el('p', '', 'stock-review-status');
        status.setAttribute('role', 'status');
        const metrics = el('section', '', 'stock-review-metrics');
        metrics.setAttribute('aria-label', '期間綜合分析');
        const split = el('div', '', 'stock-review-split');
        const timeline = el('section', '', 'stock-review-block');
        const timelineBody = el('div');
        const timelineHead = el('div', '', 'stock-review-block-heading');
        const period = el('small', '', 'stock-review-copy');
        timelineHead.append(el('h3', '每日持倉紀錄'), period);
        timeline.append(timelineHead, timelineBody);
        const detail = el('section', '', 'stock-review-block stock-review-details');
        split.append(timeline, detail);
        const strategy = el('section', '', 'stock-review-block');
        strategy.hidden = true;
        const memo = el('details', '', 'stock-review-memo');
        const memoForm = el('form', '', 'stock-review-memo-form');
        const label = el('label', '沿用理由');
        const reason = el('input');
        reason.maxLength = 120;
        reason.placeholder = '例如 營收好、技術線型好';
        label.append(reason);
        const save = assetButton('儲存理由', 'asset-primary-button');
        save.type = 'submit';
        memoForm.append(label, save);
        memo.append(el('summary', '帳戶策略備註'), memoForm);
        const noteDialog = el('dialog', '', 'stock-review-note-dialog');
        const noteForm = el('form', '', 'stock-review-note-form');
        const noteHeading = el('h3');
        noteHeading.id = 'stock-review-note-heading';
        noteDialog.setAttribute('aria-labelledby', noteHeading.id);
        const noteLabel = el('label', '備註');
        const noteInput = el('textarea');
        noteInput.rows = 4;
        noteInput.maxLength = 1000;
        noteInput.placeholder = '記下當天的換股原因或觀察';
        noteInput.autofocus = true;
        noteLabel.append(noteInput);
        const noteStatus = el('p', '', 'stock-review-copy');
        noteStatus.setAttribute('role', 'status');
        const noteActions = el('div', '', 'stock-review-note-actions');
        const cancelNote = assetButton('取消', 'asset-secondary-button', () => noteDialog.close());
        const saveNote = assetButton('儲存備註', 'asset-primary-button');
        saveNote.type = 'submit';
        noteActions.append(cancelNote, saveNote);
        noteForm.append(noteHeading, noteLabel, noteStatus, noteActions);
        noteDialog.append(noteForm);
        const basis = view.market === '台股'
            ? '台股用還原收盤價，依各股的上市或上櫃市場對照報酬指數。'
            : '美股用網站收盤價，比較 S&P 500 價格指數。';
        card.append(heading, status, metrics, split, strategy, memo, noteDialog,
            el('p', '每個日期用當日名單等權計算下一交易日表現。' + basis, 'stock-review-copy'));

        let example = localPreview && query.get('history') === 'demo';
        let range = example ? 60 : 30;
        let report;
        let selected = '';
        let holdingFilter = '';
        let holdingSortKey = '';
        let holdingSortDescending = true;
        let editingDay;
        let request;
        let pollTimer;
        let pollUntil = 0;
        let refreshingAt = 0;
        let snapshotFingerprint = '';
        let draft = false;

        function showStatus(text) { status.textContent = text; }

        reason.addEventListener('input', () => { draft = true; });
        memoForm.addEventListener('submit', async event => {
            event.preventDefault();
            save.disabled = true;
            try {
                await api({ action: 'reason', accountId: view.id, market: view.market, date: report.reasonDate, reason: reason.value.trim() });
                draft = false;
                await load();
            } catch (error) { showStatus(error.message); }
            finally { save.disabled = false; }
        });


        const simulationNoteKey = date => 'invest:stock-review:simulated-note:' + view.id + ':' + date;

        function noteText(day) {
            return day.simulated ? localStorage.getItem(simulationNoteKey(day.date)) ?? '' : day.note ?? '';
        }

        function editNote(day) {
            editingDay = day;
            noteHeading.textContent = day.date + (day.simulated ? ' 模擬備註' : ' 備註');
            noteInput.value = noteText(day);
            noteStatus.textContent = '';
            noteDialog.showModal();
        }

        noteForm.addEventListener('submit', async event => {
            event.preventDefault();
            const day = editingDay;
            const value = noteInput.value;
            saveNote.disabled = true;
            try {
                if (day.simulated) {
                    const key = simulationNoteKey(day.date);
                    if (value) localStorage.setItem(key, value);
                    else localStorage.removeItem(key);
                } else {
                    await api({ action: 'note', accountId: view.id, market: view.market, date: day.date, note: value });
                    const currentDay = report.days.find(row => row.day.date === day.date)?.day;
                    if (currentDay) currentDay.note = value;
                }
                noteDialog.close();
                render();
                timelineBody.querySelector('[data-note-date="' + day.date + '"]')?.focus({ preventScroll: true });
            } catch (error) {
                noteStatus.textContent = error.message;
            } finally {
                saveNote.disabled = false;
            }
        });
        function metric(title, value, note, style = '') {
            const tile = el('div', '', 'stock-review-metric');
            tile.append(el('h3', title), el('strong', value, style), el('small', note));
            return tile;
        }

        function renderDetail() {
            const row = report.days.find(item => item.day.date === selected);
            if (!row) {
                detail.replaceChildren(el('h3', '當日持股'), el('p', '有每日紀錄後可在這裡查看完整持股。', 'stock-review-empty'));
                return;
            }
            const { day, outcome } = row;
            const time = day.capturedAt ? new Intl.DateTimeFormat('zh-TW', {
                timeZone: view.market === '美股' ? 'America/New_York' : 'Asia/Taipei',
                hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
            }).format(new Date(day.capturedAt)) : '';
            const copy = el('div', '', 'stock-review-detail-copy');
            copy.append(el('h3', day.date + ' 持股'), el('p', day.holdings.length + ' 檔' + (day.simulated ? ' · 模擬持倉' : '')
                + (time ? ' · 同步 ' + time : '') + (day.reason ? ' · ' + day.reason : ''), 'stock-review-copy'));
            const meta = el('div', '', 'stock-review-detail-meta');
            meta.append(el('span', outcome.nextDate ? outcome.nextDate + ' 相對市場' : '次日超額報酬'),
                signed(outcome.excess, ' 個百分點'));
            if (outcome.heat != null) meta.append(el('span', '市場熱絡 ' + basic.format(outcome.heat) + ' 分'));
            if (outcome.status === 'missing') meta.append(el('span', '行情 ' + outcome.covered + '／' + day.holdings.length + ' 檔'));
            if (outcome.status === 'complete') meta.append(el('span',
                '持股 ' + percent(outcome.basket) + ' ／ 基準 ' + percent(outcome.benchmark)));
            const savedNote = noteText(day);
            const notes = savedNote ? [el('p', '備註 '+savedNote, 'stock-review-copy stock-review-day-note')] : [];
            detail.replaceChildren(copy, meta, ...notes, renderHoldingDetails(row));
        }

        function renderHoldingDetails(row) {
            const section = el('div');
            const body = el('div', '', 'stock-review-holdings');
            const caption = el('p', row.comparisonPending ? '持倉已更新，異動計算中'
                : row.previousDate ? '與 ' + row.previousDate + ' 持股比較' : '首份持股紀錄', 'stock-review-copy');
            const previous = report.days.find(entry => entry.day.date === row.previousDate)?.day
                ?? (report.baseline?.date === row.previousDate ? report.baseline : null);
            const rows = holdingDetailRows(row, previous?.holdings ?? []);
            const hasChanges = rows.some(entry => entry.kind);
            const filters = new Map();
            const toolbar = el('div', '', 'stock-review-holding-toolbar');
            toolbar.append(caption);
            section.append(toolbar);
            if (row.previousDate) {
                const group = el('div', '', 'stock-review-holding-filters');
                group.setAttribute('role', 'group');
                group.setAttribute('aria-label', '異動篩選');
                const options = [
                    ['holdings', '當日持股'],
                    ['changes', '全部異動'],
                    ...Object.entries(holdingChangeLabels).map(([kind, label]) => [kind, label + ' ' + row[kind].length])
                ];
                for (const [key, label] of options) {
                    const button = assetButton(label, 'stock-review-holding-filter', () => {
                        holdingFilter = key;
                        renderTable();
                    });
                    button.dataset.filter = key;
                    filters.set(key, button);
                    (key === 'holdings' ? toolbar : group).append(button);
                }
                section.append(group);
            }
            section.append(body);

            function renderTable(focusKey) {
                const defaultFilter = hasChanges ? 'changes' : 'holdings';
                const filter = (row.previousDate && holdingFilter) || defaultFilter;
                for (const [key, button] of filters) button.setAttribute('aria-pressed', String(key === filter));
                const visible = rows.filter(entry => filter === 'holdings' ? entry.kind !== 'removed'
                    : filter === 'changes' ? Boolean(entry.kind) : entry.kind === filter);
                if (holdingSortKey) visible.sort((a, b) => compareHoldingDetails(a, b, holdingSortKey, holdingSortDescending));
                if (!visible.length) {
                    const text = filter === 'holdings' ? '這天的紀錄是空倉。' : filter === 'changes'
                        ? '這天沒有持股異動。' : '這天沒有' + holdingChangeLabels[filter] + '的標的。';
                    body.replaceChildren(el('p', text, 'stock-review-empty'));
                    return;
                }
                const sortButtons = [
                    ['cost', '成本', '依投資總成本排序，移出標的使用原成本'],
                    ['change', '變動', '依增減股數排序']
                ].map(([key, label, description]) => {
                    const active = key === holdingSortKey;
                    const button = assetButton(label, 'asset-table-sort-button', () => {
                        holdingSortDescending = !active || !holdingSortDescending;
                        holdingSortKey = key;
                        renderTable(key);
                    });
                    button.title = description;
                    const arrow = el('span', active ? (holdingSortDescending ? '↓' : '↑') : '↕', 'stock-review-sort-arrow');
                    arrow.setAttribute('aria-hidden', 'true');
                    button.append(arrow);
                    return { key, button };
                });
                const region = table(['標的', '股數', ...sortButtons.map(({ button }) => button)],
                    visible.map(entry => holdingDetailCells(entry, view.market)), '持股明細');
                for (const { key, button } of sortButtons) {
                    if (key === holdingSortKey) button.parentElement.setAttribute('aria-sort', holdingSortDescending ? 'descending' : 'ascending');
                }
                const scrollLeft = focusKey ? body.firstElementChild?.scrollLeft : 0;
                body.replaceChildren(region);
                region.scrollLeft = scrollLeft ?? 0;
                sortButtons.find(({ key }) => key === focusKey)?.button.focus({ preventScroll: true });
            }

            renderTable();
            return section;
        }

        function render() {
            period.textContent = report.from + ' ～ ' + report.through;
            const data = report.summary;
            if (data === null) {
                metrics.replaceChildren(metric('已記錄', report.days.length + ' 天', '區間統計會在下一次同步後提供'));
            } else {
            metrics.replaceChildren(
                metric('已記錄', data.days + ' 天', '以每個帳戶的當日最後一次同步為準'),
                metric('換股日', data.changedDays + ' 天', '共 ' + data.comparedDays + ' 天有前一份紀錄可比'),
                metric('持股變動', '+' + data.added + ' ／ −' + data.removed, '新增／移出檔次，另有 ' + data.adjusted + ' 筆股數變動'),
                metric('平均超額報酬', percent(data.averageExcess, ' 個百分點'), data.pricedDays > 0
                    ? data.pricedDays + ' 天行情齊全 · 跑贏 ' + decimals.format(data.beatRate) + '%'
                    : '等次日行情齊全後納入', assetSignClass(data.averageExcess)));
            }
            if (!report.days.some(row => row.day.date === selected)) {
                selected = report.days[0]?.day.date ?? '';
                holdingFilter = '';
            }

            const scroll = timelineBody.firstElementChild?.scrollTop ?? 0;
            if (report.days.length) {
                const entries = report.days.map(row => {
                    const button = assetButton(row.day.date, 'stock-review-date-button', () => {
                        if (selected !== row.day.date) holdingFilter = '';
                        selected = row.day.date;
                        render();
                        if (window.matchMedia('(max-width: 840px)').matches)
                            detail.scrollIntoView({ block: 'start', behavior: 'smooth' });
                        else timelineBody.querySelector('[aria-pressed="true"]')?.focus({ preventScroll: true });
                    });
                    button.setAttribute('aria-pressed', String(selected === row.day.date));
                    const movement = row.comparisonPending ? '計算中'
                        : row.previousDate ? '+' + row.added.length + ' ／ −' + row.removed.length : '首份紀錄';
                    const outcome = el('span', '', assetSignClass(row.outcome.excess));
                    outcome.append(el('span', row.comparisonPending ? '計算中' : outcomeText(row.outcome), 'stock-review-return-full'),
                        el('span', row.comparisonPending ? '計算中' : row.outcome.excess != null ? percent(row.outcome.excess, '')
                            : row.outcome.status === 'pending' ? '待行情'
                                : row.outcome.status === 'missing' ? '資料不足'
                                    : row.outcome.status === 'empty' ? '空倉' : '無交易', 'stock-review-return-compact'));
                    const dateCell = el('div', '', 'stock-review-date-cell');
                    dateCell.append(button);
                    if (row.day.simulated) dateCell.append(el('small', '模擬', 'stock-review-simulated'));
                    const savedNote = noteText(row.day);
                    const noteButton = assetButton(savedNote || '新增', 'stock-review-note-button', () => editNote(row.day));
                    noteButton.dataset.noteDate = row.day.date;
                    noteButton.setAttribute('aria-label', row.day.date + (savedNote ? ' 編輯備註' : ' 新增備註'));
                    if (savedNote) noteButton.title = savedNote;
                    return [dateCell, row.day.holdings.length + ' 檔', movement,
                        row.previousDate ? String(row.adjusted.length) : '—', outcome, noteButton];
                });
                timelineBody.replaceChildren(table(['日期', '持股', '新增／移出', '股數變動', '次日超額', '備註'],
                    entries, '每日持倉總表', ['stock-review-cell-date', 'stock-review-cell-count',
                        'stock-review-cell-move', 'stock-review-cell-quantity', 'stock-review-cell-return', 'stock-review-cell-note']));
            } else {
                timelineBody.replaceChildren(el('p', '這段期間還沒有持倉紀錄。正式持倉同步成功後會顯示在這裡。', 'stock-review-empty'));
            }
            if (timelineBody.firstElementChild) timelineBody.firstElementChild.scrollTop = scroll;
            renderDetail();
            strategy.hidden = report.strategies.length < 2;
            if (!strategy.hidden) {
                strategy.replaceChildren(el('h3', '依策略比較'), table(
                    ['帳戶理由', '紀錄天數', '換股日', '有行情天數', '平均超額'],
                    report.strategies.map(row => [row.reason || '未設定', String(row.summary.days),
                        String(row.summary.changedDays), String(row.summary.pricedDays),
                        signed(row.summary.averageExcess, ' 個百分點')]), '策略綜合分析'));
            }
        }

        function pollWhenPending() {
            if (localPreview || !report.days.some(row => row.comparisonPending)) {
                pollUntil = 0;
                return;
            }

            if (!pollUntil) pollUntil = Date.now() + 6 * 60_000;
            if (Date.now() >= pollUntil) {
                showStatus('異動仍待重算，定期復盤會繼續處理。');
                return;
            }

            showStatus('持倉已儲存，正在等待異動與統計更新。');
            pollTimer = setTimeout(() => {
                if (card.isConnected && reviewAccess()) void load(true);
            }, 10_000);
        }

        async function load(silent = false) {
            clearTimeout(pollTimer);
            for (const [value, button] of rangeButtons) button.setAttribute('aria-pressed', String(value === range));
            exampleButton.textContent = example ? '隱藏模擬資料' : '加入 30 天模擬';
            request?.abort();
            const current = new AbortController();
            request = current;
            if (!silent) showStatus('讀取每日持倉與市場行情…');
            try {
                const data = await api({ action: 'report', accountId: view.id, market: view.market, range, example,
                    through: through.value || null }, current.signal);
                if (request !== current) return;
                report = data;
                if (!draft) reason.value = report.reason;
                save.disabled = !localPreview && !report.reasonDate;
                render();
                refreshingAt = Date.now();
                showStatus(example ? '已加入 30 天模擬紀錄。標示「模擬」的名單與股數為測試資料，報酬使用正式行情。' : '');
            } catch (error) {
                if (request === current && !current.signal.aborted) showStatus(error.message);
            } finally {
                if (request === current && report) pollWhenPending();
            }
        }

        function synced(rows) {
            const current = new Date().toDateString() + JSON.stringify(rows);
            if (snapshotFingerprint === current && Date.now() - refreshingAt < 5 * 60_000) return;
            snapshotFingerprint = current;
            void load(true);
        }

        void load();
        return { element: card, synced, showStatus };
    }

    function mount(container, view) {
        if (!reviewAccess() || !['台股', '美股'].includes(view.market)) return false;

        if (reviewRoutePending) {
            state.assetSubtab = 'stock-review';
            writeSettings();
            reviewRoutePending = false;
        }

        if (accountId !== view.id) {
            accountId = view.id;
            panel = undefined;
        }
        const open = state.assetSubtab === 'stock-review';
        const tabs = el('nav', '', 'section-tabs');
        tabs.setAttribute('aria-label', '帳戶內容');
        for (const [title, section] of [['資產與持倉', 'holdings'], ['選股復盤', 'stock-review']]) {
            const button = el('button', title, 'section-tab');
            button.type = 'button';
            button.dataset.assetSection = section;
            button.addEventListener('click', () => {
                update({ assetSubtab: section });
                document.querySelector('#assets-page .section-tab[aria-current="page"]')?.focus({ preventScroll: true });
            });
            if (state.assetSubtab === section) button.setAttribute('aria-current', 'page');
            tabs.append(button);
        }
        container.append(tabs);
        if (open) {
            if (!panel?.element.isConnected) panel = makePanel(view);
            container.append(panel.element);
        } else {
            panel = undefined;
        }
        return open;
    }

    return { mount, sync };
})();
