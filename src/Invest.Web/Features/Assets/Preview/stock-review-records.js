// Migrate the older browser-only journal and convert the official assets payload for the daily journal.
const StockReviewRecords = (() => {
    function holdings(rows) {
        return rows.flatMap(row => {
            const ticker = String(row.ticker ?? '').trim().toUpperCase();
            return /^(?=.*[A-Z0-9])[A-Z0-9.-]{1,16}$/.test(ticker) && !(typeof row.quantity === 'number' && row.quantity <= 0)
                ? [{ ticker, name: String(row.name || ticker).slice(0, 200), quantity: row.quantity ?? null, cost: row.cost ?? null }]
                : [];
        });
    }

    function legacy(raw) {
        const value = JSON.parse(raw ?? 'null');
        if (!value) return {};
        const rows = Array.isArray(value) ? value : value.rows ?? [];
        const names = new Map(rows.map(row => [row.ticker, row.name]));
        const reason = Array.isArray(value) ? rows.find(row => row.reason?.trim())?.reason : value.reason;
        return {
            legacyReason: typeof reason === 'string' ? reason.trim().slice(0, 120) : '',
            legacy: (value.days ?? []).map(day => ({
                date: day.date,
                capturedAt: null,
                reason: String(day.reason ?? '').slice(0, 120),
                holdings: holdings(day.tickers.map(ticker => ({ ticker, name: names.get(ticker) })))
            }))
        };
    }

    return { holdings, legacy };
})();
