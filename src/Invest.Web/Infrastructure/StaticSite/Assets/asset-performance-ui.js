// 正式資產資料接頭。淨值與金流對齊後交由 C# 產生的 AssetPerformance 計算。
function assetPerformanceViews(view) {
    return view.annualScope === 'owner' ? view.accountViews : [view];
}

function assetPerformanceFlow(flow, view) {
    const sign = flow.direction === 'withdrawal' ? -1 : 1;
    return {
        date: flow.flowDate,
        amount: flow.amount == null ? null : sign * flow.amount,
        currency: flow.currency || (view.market === '美股' ? 'USD' : 'TWD'),
        valued: true,
        amountTwd: flow.amountTwd == null ? null : sign * flow.amountTwd
    };
}

function assetPerformanceCompute(views, windows, adjusted = true, available = assetCashFlowAvailable) {
    return AssetPerformance.calculate({
        windows,
        adjusted,
        available,
        flows: views.flatMap(view => view.cashFlows.map(flow => assetPerformanceFlow(flow, view)))
    });
}

function assetPerformanceWindow(first, last) {
    return { start: first.date, end: last.date, initial: first.value, final: last.value };
}

function assetPerformanceMeta(result) {
    return { delta: result?.gain ?? null, percent: result?.percent ?? null,
        tone: result?.gain > 0 ? 'up' : result?.gain < 0 ? 'down' : 'neutral' };
}

function assetPerformanceScope(options) {
    const [scope, id] = options.periodKey.split(':');
    return scope === 'account' ? [assetFindAccount(id)] : assetAccountsOf(id);
}

function assetPerformanceValuations(views) {
    const accountIds = new Set(views.map(view => view.id));
    const byDate = new Map();
    for (const row of assetPerformanceValuationRows ?? []) {
        if (!accountIds.has(row.account_id)) continue;
        const value = assetNumber(row.net_value_twd);
        if (value === null) continue;
        const values = byDate.get(row.valuation_date) ?? new Map();
        values.set(row.account_id, value);
        byDate.set(row.valuation_date, values);
    }
    return [...byDate]
        .filter(([, values]) => values.size === accountIds.size)
        .map(([date, values]) => ({ date, value: AssetPerformance.sum([...values.values()]) }))
        .sort((left, right) => left.date.localeCompare(right.date));
}

function assetPerformanceAnnualWindow(valuations, row) {
    const start = (Number(row.date.slice(0, 4)) - 1) + '-12-31';
    return assetPerformanceWindow(valuations.find(point => point.date === start) ?? { date: start, value: null }, row);
}

// 這天起每日快照由背景工作替同一使用者的全部帳戶寫入（美股晚約半天），可以用來判斷帳戶當時是否存在。
const ASSET_COMPLETE_SNAPSHOTS_SINCE = '2026-12-31';

// 美股帳戶只有美國交易日才有快照。12/31 若是週末就取最後一個平日；美股在平日的 12/31 不休市。
function assetPerformanceYearEndDate(view, year) {
    const date = new Date(Date.UTC(year, 11, 31));
    while (view.market === '美股' && [0, 6].includes(date.getUTCDay())) date.setUTCDate(date.getUTCDate() - 1);
    return date.toISOString().slice(0, 10);
}

// 年底總資產：每個帳戶先取手動年度資料，沒有才取 12/31 每日快照。
// 有帳戶缺值就回 null 並列出是哪幾個，不給部分合計。
function assetPerformanceYearEnd(views, year) {
    const date = year + '-12-31';
    const ids = new Set(views.map(view => view.id));
    const snapshots = assetAccountValueSnapshotRows.filter(row => ids.has(row.accountId));
    const missing = [];
    const values = views.map(view => {
        const annual = assetAnnualSnapshotRows.filter(row => row.accountId === view.id && !row.ownerId);
        const own = snapshots.filter(row => row.accountId === view.id);
        const manual = annual.find(row => Number(row.snapshotYear) === year);
        const yearEnd = assetPerformanceYearEndDate(view, year);
        const value = assetNumber(manual ? manual.totalAssets : own.find(row => row.snapshotDate === yearEnd)?.totalValue);
        if (value !== null) return value;
        // 台北已經跨年、美國還沒：美股的新年度尚未開始，期初就是目前的金額（今年損益 0）。
        if (!view.incomplete && Number(assetMarketToday(view.market).slice(0, 4)) === year) {
            const current = assetNumber(view.twdTotalValue) ?? assetNumber(view.totalValue);
            if (current !== null) return current;
        }
        // 年底之後還有「別的帳戶有快照、這個帳戶完全沒有資料」的日子，代表帳戶是後來才新增，年底以 0 計。
        const firstSeen = [
            ...own.map(row => row.snapshotDate),
            ...annual.map(row => row.snapshotYear + '-12-31'),
            ...view.cashFlows.map(flow => flow.flowDate)
        ].sort()[0] ?? '9999-12-31';
        const addedLater = snapshots.some(row => row.snapshotDate >= date
            && row.snapshotDate >= ASSET_COMPLETE_SNAPSHOTS_SINCE && row.snapshotDate < firstSeen);
        if (!addedLater) missing.push(view);
        return 0;
    });
    return {
        value: views.length === 0 || missing.length > 0 ? null : Math.round(AssetPerformance.sum(values)),
        missing
    };
}

// 要列出的歷史年度：有每日快照的年度，加上去年。去年缺資料也要列出來說明，不能整列消失。
function assetPerformanceHistoryYears(views, rows, currentYear) {
    const ids = new Set(views.map(view => view.id));
    const years = new Set(assetAccountValueSnapshotRows
        .filter(row => ids.has(row.accountId))
        .map(row => Number(row.snapshotDate.slice(0, 4)))
        .filter(year => year < currentYear));
    const started = rows.some(row => !row.auto) || views.some(view =>
        view.cashFlows.some(flow => Number(flow.flowDate.slice(0, 4)) < currentYear));
    if (started) years.add(currentYear - 1);
    return years;
}

function assetAccountTablePeriods(owner, views) {
    const activeIds = new Set(views.map(view => view.id));
    const archived = (assetArchivedAccounts ?? []).filter(view => view.ownerId === owner.id && !activeIds.has(view.id));
    return [...views, ...archived].map(view => {
        const deleted = Boolean(view.deletedAt);
        const createdAt = deleted ? view.createdAt : assetAccountCreatedDates.get(view.id);
        const openedDate = createdAt ? TAIPEI_DATE.format(new Date(createdAt)) : '';
        const closedDate = deleted ? TAIPEI_DATE.format(new Date(view.deletedAt)) : '';
        const snapshots = deleted ? view.snapshots : assetAccountValueSnapshotRows.filter(row => row.accountId === view.id);
        const annualSnapshots = deleted ? view.annualSnapshots
            : assetAnnualSnapshotRows.filter(row => row.accountId === view.id && !row.ownerId);
        const valuations = deleted ? view.valuations
            : (assetPerformanceValuationRows ?? []).filter(row => row.account_id === view.id);
        const firstKnownDate = openedDate || [
            closedDate,
            view.updatedAt ? TAIPEI_DATE.format(new Date(view.updatedAt)) : '',
            ...snapshots.map(row => row.snapshotDate),
            ...annualSnapshots.map(row => `${row.snapshotYear}-12-31`),
            ...valuations.map(row => row.valuation_date),
            ...view.cashFlows.map(flow => flow.flowDate)
        ].filter(date => /^\d{4}-\d{2}-\d{2}$/.test(date)).sort()[0] || assetMarketToday();

        return { view, deleted, openedDate, closedDate, firstKnownDate, snapshots, annualSnapshots, valuations };
    }).sort((left, right) => (left.view.sortOrder ?? 0) - (right.view.sortOrder ?? 0));
}

function assetAccountTableYears(periods) {
    const currentYear = Number(assetMarketToday().slice(0, 4));
    const firstYear = Math.max(2000, Math.min(currentYear, ...periods.map(period => Number(period.firstKnownDate.slice(0, 4)))));
    return Array.from({ length: currentYear - firstYear + 1 }, (_, index) => currentYear - index);
}

function assetAccountTableAnnualRows(periods, year) {
    const today = assetMarketToday();
    const yearPrefix = `${year}-`;
    const yearEnd = `${yearPrefix}12-31`;
    const asOf = today < yearEnd ? today : yearEnd;
    return periods.filter(period => period.firstKnownDate <= asOf
        && (!period.closedDate || period.closedDate > asOf)).map(period => {
        let latestSnapshot = null;
        const marketToday = assetMarketToday(period.view.market);
        for (const snapshot of period.snapshots) {
            if (snapshot.snapshotDate.startsWith(yearPrefix) && snapshot.snapshotDate <= marketToday
                && (!latestSnapshot || snapshot.snapshotDate > latestSnapshot.snapshotDate)) {
                latestSnapshot = snapshot;
            }
        }
        const useCurrentHoldings = latestSnapshot === null && !period.deleted && today.startsWith(yearPrefix);
        return { ...period, latestSnapshot, useCurrentHoldings };
    });
}

function assetAccountTableAnnualAmounts(period, year) {
    const { view, deleted, openedDate, snapshots, annualSnapshots, valuations } = period;
    const today = assetMarketToday(view.market);
    const marketYear = Number(today.slice(0, 4));
    const available = deleted || assetCashFlowAvailable;
    const funding = assetPerformanceFundingFor(view, year, today, available);
    if (year > marketYear) {
        return { cashTwd: null, cashNative: null, funding, gain: 0 };
    }

    const current = !deleted && year === marketYear;
    const start = `${year - 1}-12-31`;
    const end = current ? today : `${year}-12-31`;
    const yearEndSnapshot = year => snapshots.find(row => row.snapshotDate === assetPerformanceYearEndDate(view, year));
    const yearEnd = year => assetNumber(annualSnapshots.find(row => row.snapshotYear === year)?.totalAssets
        ?? yearEndSnapshot(year)?.totalValue ?? valuations.find(point => point.valuation_date === `${year}-12-31`)?.net_value_twd);
    const initial = openedDate.startsWith(`${year}-`) ? 0 : yearEnd(year - 1);
    const final = current ? (view.incomplete ? null : view.twdTotalValue) : yearEnd(year);
    const [performance] = assetPerformanceCompute([view], [{ start, end, initial, final }], true, available);

    return {
        cashTwd: current ? view.twdCash : assetNumber(yearEndSnapshot(year)?.cash),
        cashNative: current ? view.cash : null,
        funding,
        gain: performance.gain
    };
}

function assetAccountTableAnnualFundingText(market, funding) {
    const twd = assetAnnualPreviewSignedText(funding.twdNet);
    if (market !== '美股') return twd;

    const value = assetDualCurrencyValue(funding.twdNet, funding.nativeNet, true);
    value.firstElementChild.textContent = twd;
    return value;
}

function assetPerformanceMissingNote(view, year, missing) {
    if (!assetAccountValueSnapshotsAvailable) return '每日快照暫時無法讀取，' + year + ' 年底總資產無法帶入。';
    return view.annualScope === 'owner'
        ? '缺少' + missing.map(account => '「' + (account.name || '未命名帳戶') + '」').join('、') + '的 ' + year + ' 年底總資產，不顯示部分合計。'
        : '缺少 ' + year + '/12/31 的資產快照，可用「新增年度」補上。';
}

const assetPerformanceFormalTrend = makeAssetValueTrendCard;
makeAssetValueTrendCard = function (rows, options) {
    const period = assetTrendPeriodByKey.get(options.periodKey) ?? ASSET_DEFAULT_TREND_PERIOD;
    const year = assetMarketToday(options.market).slice(0, 4);
    const profit = assetTrendMode === 'profit';
    const inMode = points => profit ? points.filter(row => row.date.startsWith(year)) : points;
    const accounts = assetPerformanceScope(options);
    const valuations = assetCashFlowAdjusted ? assetPerformanceValuations(accounts) : [];
    const verified = assetTrendRowsForPeriod(inMode(valuations), period);
    const yearStart = (Number(year) - 1) + '-12-31';
    const verifiedStart = valuations.find(row => row.date === yearStart);
    const useVerified = profit ? verified.length > 0 && verifiedStart !== undefined : verified.length > 1;
    const visible = useVerified ? verified : assetTrendRowsForPeriod(inMode(rows), period);
    const trendOptions = useVerified ? { ...options, available: true } : options;
    if (!trendOptions.available || visible.length === 0) {
        return assetPerformanceFormalTrend(profit ? [] : rows, profit
            ? { ...trendOptions, available: false, unavailableHint: year + ' 年尚無可用的資產日快照。' }
            : trendOptions);
    }
    const views = accounts.map(assetAccountView);
    const annualStart = profit ? (useVerified ? verifiedStart : null) ?? {
        date: yearStart, value: assetPerformanceYearEnd(views, Number(year) - 1).value
    } : null;
    const windows = visible.flatMap((row, index) => [
        assetPerformanceWindow(annualStart ?? visible[0], row),
        assetPerformanceWindow(visible[index - 1] ?? row, row),
        assetPerformanceWindow(row, visible.at(-1))
    ]);
    const results = assetPerformanceCompute(views, windows, assetCashFlowAdjusted);
    const invalid = results.find(result => result.gain === null);
    let card;
    if (invalid) {
        card = assetPerformanceFormalTrend([], { ...trendOptions, available: false,
            unavailableHint: profit && annualStart.value === null
                ? '缺少 ' + (Number(year) - 1) + ' 年底完整總資產，無法計算當年損益。' : invalid.reason });
        const footer = assetPerformanceFormalTrend(rows, trendOptions).querySelector('.asset-value-trend-footer');
        if (footer) card.append(footer);
    } else {
        card = assetPerformanceFormalTrend(visible.map((row, index) => ({
            ...row, actualValue: row.value,
            value: profit ? results[index * 3].gain : results[index * 3].assetValue,
            assetPerformanceAnnualBase: profit ? windows[index * 3].initial : null,
            assetPerformanceAnnualFlow: profit ? results[index * 3].netFlow : null,
            assetPerformancePrevious: assetPerformanceMeta(index ? results[index * 3 + 1] : null),
            assetPerformanceCurrent: assetPerformanceMeta(results[index * 3 + 2])
        })), trendOptions);
    }
    const total = card.querySelector('.asset-value-trend-selection-item:nth-child(2) span');
    if (total) total.textContent = profit ? '當年損益' : assetCashFlowAdjusted ? '調整後資產' : '總資產';
    const footer = card.querySelector('.asset-value-trend-footer');
    if (footer) {
        footer.title = useVerified ? '按已確認日末淨值與同期出入金調整。'
            : assetCashFlowAdjusted ? '按舊資產快照與出入金試算，舊點未確認完整日末淨值。'
            : profit ? '當年損益＝當日資產－去年年底總資產。' : '總資產取已保存快照與今日即時估值。';
    }
    return card;
};

const assetPerformanceFormalTooltip = assetTrendTooltipText;
assetTrendTooltipText = row => {
    if (row.actualValue === undefined) return assetPerformanceFormalTooltip(row);
    const base = row.date.replaceAll('-', '/') + ' · 實際總資產 ' + assetCurrency(row.actualValue);
    return assetTrendMode === 'profit'
        ? base + ' · 去年底總資產 ' + assetCurrency(row.assetPerformanceAnnualBase)
            + ' · 當年損益 ' + assetSignedCurrency(row.value)
            + ' · 今年截至該日淨入金 ' + assetSignedCurrency(row.assetPerformanceAnnualFlow)
        : base + (assetCashFlowAdjusted ? ' · 調整後資產 ' + assetCurrency(row.value) : '');
};

const assetPerformanceFormalAnnualRows = assetAnnualPreviewRowsFor;
assetAnnualPreviewRowsFor = function (view) {
    const views = assetPerformanceViews(view);
    const valuations = assetPerformanceValuations(views);
    const last = valuations.at(-1);
    const rows = assetPerformanceFormalAnnualRows(view);
    const marketToday = assetMarketToday(view.market);
    const currentYear = Number(marketToday.slice(0, 4));
    const confirmedYearEnds = new Map(valuations
        .filter(point => point.date.slice(5) === '12-31')
        .map(point => [Number(point.date.slice(0, 4)), point.value]));
    for (const year of new Set([...assetPerformanceHistoryYears(views, rows, currentYear), ...confirmedYearEnds.keys()])) {
        if (!rows.some(row => row.year === year)) {
            rows.push({ id: '', year, period: '全年', status: '年底快照', totalAssets: null, auto: false });
        }
    }
    for (const row of rows) {
        if (row.auto) continue;
        const yearEnd = assetPerformanceYearEnd(views, row.year);
        row.totalAssets = yearEnd.value;
        if (yearEnd.value !== null) continue;
        if (confirmedYearEnds.has(row.year)) {
            row.totalAssets = confirmedYearEnds.get(row.year);
            row.status = '日末淨值';
        } else {
            row.status = '資料不齊';
            row.missingNote = assetPerformanceMissingNote(view, row.year, yearEnd.missing);
        }
    }
    rows.sort((left, right) => right.year - left.year);
    const windows = rows.map(row => {
        const end = row.auto && last?.date.startsWith(String(row.year)) ? last.date : row.year + '-12-31';
        const point = valuations.find(valuation => valuation.date === end);
        const confirmed = point ? assetPerformanceAnnualWindow(valuations, point) : null;
        if (assetCashFlowAdjusted && confirmed?.initial != null) return confirmed;
        return {
            start: (row.year - 1) + '-12-31',
            end: row.auto ? marketToday : row.year + '-12-31',
            initial: assetPerformanceYearEnd(views, row.year - 1).value,
            final: row.auto ? views.every(account => !account.incomplete) ? row.totalAssets : null
                : assetPerformanceYearEnd(views, row.year).value
        };
    });
    const results = assetPerformanceCompute(views, windows, assetCashFlowAdjusted);
    return rows.map((row, index) => ({
        ...row,
        cost: assetPerformanceFundingFor(view, row.year)?.twdNet ?? null,
        performanceDate: windows[index].final === null ? null : windows[index].end,
        assetPerformanceResult: results[index]
    }));
};

const assetPerformanceFormalAnnualMetric = makeAssetAnnualPreviewMetric;
makeAssetAnnualPreviewMetric = function (rows) {
    const card = assetPerformanceFormalAnnualMetric(rows);
    card.querySelector('.asset-preview-metric-label').textContent = assetCashFlowAdjusted ? '今年報酬' : '今年資產增減率';
    card.title = rows[0]?.assetPerformanceResult?.reason ?? '計算截至 ' + rows[0]?.performanceDate
        + (assetCashFlowAdjusted ? ' · 年度投資損益 ÷ 去年底總資產' : ' · 資產增減率');
    return card;
};

const assetPerformanceFormalAnnualSection = makeAssetAnnualPreviewSection;
makeAssetAnnualPreviewSection = function (view, rows) {
    const section = assetPerformanceFormalAnnualSection(view, rows);
    section.querySelector('h2').textContent = '每年總資產與損益';
    section.querySelectorAll('.asset-annual-preview-value > span').forEach(label => {
        if (label.textContent === '試算淨值') label.textContent = assetCashFlowAdjusted ? '年度投資損益' : '年度資產增減';
    });
    section.querySelectorAll('.asset-annual-preview-row').forEach((element, index) => {
        const row = rows[index];
        element.title = row.assetPerformanceResult.reason ?? '績效截至 ' + row.performanceDate;
        if (row.missingNote) {
            const note = document.createElement('p');
            note.className = 'asset-data-warning';
            note.textContent = row.missingNote;
            element.querySelector('.asset-annual-preview-values').after(note);
        }
    });
    return section;
};

const assetPerformanceFormalMonths = assetAnnualPreviewMonthRowsFor;
assetAnnualPreviewMonthRowsFor = function (view, year) {
    const data = assetPerformanceFormalMonths(view, year);
    const views = assetPerformanceViews(view);
    const valuations = assetPerformanceValuations(views);
    const checkpoints = new Map(valuations.map(row => [row.date.slice(0, 7), row]));
    const previousDecember = assetPerformanceFormalMonths(view, Number(year) - 1).months.at(-1);
    const windows = data.months.map(month => {
        const previousKey = month.month === 1 ? (Number(year) - 1) + '-12'
            : year + '-' + String(month.month - 1).padStart(2, '0');
        const key = year + '-' + String(month.month).padStart(2, '0');
        const first = checkpoints.get(previousKey);
        const last = checkpoints.get(key);
        if (assetCashFlowAdjusted && first && last) return assetPerformanceWindow(first, last);
        const previous = month.month === 1 ? previousDecember : data.months[month.month - 2];
        return assetPerformanceWindow(
            { date: previous?.date || previousKey + '-01', value: previous?.value ?? null },
            { date: month.date || key + '-01', value: month.value });
    });
    const results = assetPerformanceCompute(views, windows, assetCashFlowAdjusted);
    return {
        available: data.available || valuations.length > 0,
        months: data.months.map((month, index) => ({
            ...month,
            date: windows[index].final === null ? '' : windows[index].end,
            value: windows[index].final,
            mom: results[index].percent,
            assetPerformanceResult: results[index]
        }))
    };
};

const assetPerformanceFormalMonthChart = makeAssetAnnualPreviewMonthChart;
makeAssetAnnualPreviewMonthChart = function (view, row) {
    const chart = assetPerformanceFormalMonthChart(view, row);
    chart.querySelector('.asset-annual-preview-month-heading strong').textContent =
        assetCashFlowAdjusted ? '每月報酬（%）' : '每月 MOM（%）';
    const empty = chart.querySelector('.asset-annual-preview-month-empty');
    if (empty) empty.textContent = '日末淨值暫時無法讀取。';
    return chart;
};

async function saveAssetPerformanceValuation(accountId, date, value, retryAuthentication = true) {
    if (authAccessToken === null && !await refreshAuthAccessToken()) {
        throw new Error('請重新登入最高權限帳號');
    }
    const url = supabase.url + '/rest/v1/asset_performance_valuations';
    const deleting = value === null;
    const query = deleting ? '?account_id=eq.' + encodeURIComponent(accountId) + '&valuation_date=eq.' + encodeURIComponent(date)
        : '?on_conflict=account_id,valuation_date';
    const response = await fetch(url + query, {
        method: deleting ? 'DELETE' : 'POST',
        headers: {
            apikey: supabase.anonKey,
            Authorization: 'Bearer ' + authAccessToken,
            'Content-Type': 'application/json',
            Prefer: deleting ? 'return=representation' : 'resolution=merge-duplicates,return=representation'
        },
        body: deleting ? undefined : JSON.stringify({
            account_id: accountId, valuation_date: date, net_value_twd: value, updated_at: new Date().toISOString()
        })
    });
    if (response.status === 401 && retryAuthentication && await refreshAuthAccessToken()) {
        return saveAssetPerformanceValuation(accountId, date, value, false);
    }
    if (!response.ok) throw new Error('日末淨值寫入失敗（HTTP ' + response.status + '）');
    if ((await response.json()).length !== 1) throw new Error('日末淨值未更新，請重新整理');
}

const assetPerformanceFormalCashFlowSection = makeAssetCashFlowSection;
makeAssetCashFlowSection = function (view) {
    const section = assetPerformanceFormalCashFlowSection(view);
    if (loginTier !== 'admin') return section;
    const details = document.createElement('details');
    const summary = document.createElement('summary');
    summary.textContent = '績效用日末淨值';
    const note = document.createElement('p');
    note.className = 'asset-local-only-note';
    const valuations = assetPerformanceValuations([view]);
    const latest = valuations.at(-1);
    note.textContent = assetPerformanceValuationRows === null ? '日末淨值暫時無法讀取。'
        : '依券商資料輸入已結束的' + (view.market === '美股' ? '美國' : '台北') + '日期的台幣帳戶淨值，包含持倉、現金及淨交割款。出入金日期請填實際入帳日。'
            + (latest ? ' 最近一筆 ' + latest.date + ' · ' + assetCurrency(latest.value) : '');
    details.append(summary, note);
    section.append(details);
    if (assetPerformanceValuationRows === null) return section;

    const form = document.createElement('form');
    form.className = 'asset-editor-form';
    const previousDay = new Date(assetMarketToday(view.market) + 'T00:00:00Z');
    previousDay.setUTCDate(previousDay.getUTCDate() - 1);
    const yesterday = previousDay.toISOString().slice(0, 10);
    const date = assetField(form, 'date', '估值日期', yesterday, { required: true });
    date.max = yesterday;
    const value = assetAmountField(form, '帳戶淨值（TWD）', '', { required: true });
    const fill = () => {
        const point = valuations.find(row => row.date === date.value);
        value.value = point ? String(point.value) : '';
        remove.disabled = assetsBusy || !point;
    };
    const actions = assetActions(form, '儲存日末淨值', () => { date.value = yesterday; fill(); });
    const remove = assetButton('刪除此日淨值', 'asset-secondary-button', () => {
        if (!window.confirm('確定刪除 ' + date.value + ' 的日末淨值？')) return;
        void runAssetAction('刪除日末淨值中…',
            () => saveAssetPerformanceValuation(view.id, date.value, null), '已刪除日末淨值。', false);
    });
    actions.append(remove);
    date.addEventListener('change', fill);
    fill();
    form.addEventListener('submit', async event => {
        event.preventDefault();
        const amount = assetNumber(value.value);
        if (amount === null || !date.value || date.value > yesterday) return;
        await runAssetAction('儲存日末淨值中…',
            () => saveAssetPerformanceValuation(view.id, date.value, amount), '已儲存日末淨值。', false);
    });
    details.append(form);
    return section;
};

const assetPerformanceFormalRender=renderAssetsDashboard;
renderAssetsDashboard=function(){
    assetPerformanceFormalRender();
    const page=el('assets-page'); if(!page || !assetsLoaded || assetsLoadError)return;
    const content=page.querySelector('.asset-account-content,.asset-dashboard-content');if(!content)return;

    for(const label of page.querySelectorAll('.asset-preview-metric-label'))if(label.textContent==='入金成本'){
        const card=label.closest('.asset-preview-metric');
        card.querySelector('.asset-preview-metric-value')?.classList.remove('positive','negative','unchanged');
        if(card.textContent.includes('—'))card.title='至少一筆金流缺少歷史匯率；原幣金額保留，台幣總額不使用目前匯率回推。';
    }
};

function assetPerformanceFundingFor(view,year=null,asOf=TAIPEI_DATE.format(new Date()),available=assetCashFlowAvailable) {
    return AssetPerformance.funding(assetPerformanceViews(view).flatMap(v=>v.cashFlows.map(flow=>assetPerformanceFlow(flow,v))),
        asOf,year,available);
}
const assetPerformanceFormalAccountView=assetAccountView;
assetAccountView=function(account){
    const view=assetPerformanceFormalAccountView(account),funding=assetPerformanceFundingFor(view);
    return {...view,fundingCost:funding?.nativeNet ?? null,twdFundingCost:funding?.twdNet ?? null};
};
assetAnnualPreviewFundingCostNativeFor=(view,year)=>assetPerformanceFundingFor(view,year)?.nativeNet ?? null;
assetAnnualPreviewFundingCostFor=(view,year)=>assetPerformanceFundingFor(view,year)?.twdNet ?? null;
