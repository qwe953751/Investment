using Invest.Web.Infrastructure.MarketData.UsStocks;

namespace Invest.Web.Infrastructure.MarketData.Turnover;

/// <summary>
/// 更新歷來上過成交排行的海外個股日 K（<see cref="TurnoverLeaderBarStore"/>）。
/// 新上榜的抓兩年，其餘只抓最近一個月；接不起來或遇到分割才重抓整段。
/// </summary>
public sealed class TurnoverLeaderBarBackfiller(
    MarketTurnoverStore turnover,
    TurnoverLeaderBarStore store,
    YahooFinanceDailyQuoteClient client,
    ILogger<TurnoverLeaderBarBackfiller> logger)
{
    private const int RequestDelayMilliseconds = 250;
    private const int MaxConsecutiveRateLimits = 3;

    public sealed record Report(int Symbols, int Updated, int Full, IReadOnlyList<string> Failed, bool Stopped);

    public async Task<Report> RunAsync(
        IReadOnlyCollection<string> markets, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var symbols = (await turnover.LoadAllAsync(cancellationToken))
            .Where(snapshot => markets.Contains(snapshot.Market, StringComparer.OrdinalIgnoreCase))
            .SelectMany(snapshot => snapshot.Rows.Select(row => (Market: snapshot.Market.ToLowerInvariant(), row.Symbol, row.Name)))
            .DistinctBy(item => item.Symbol, StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item.Market, StringComparer.Ordinal).ThenBy(item => item.Symbol, StringComparer.Ordinal)
            .ToArray();

        var failed = new List<string>();
        int updated = 0, full = 0, rateLimits = 0, done = 0;

        foreach (var (market, symbol, name) in symbols)
        {
            try
            {
                var stored = await store.LoadAsync(market, symbol, cancellationToken);
                var merged = stored.Count == 0 ? null
                    : TurnoverLeaderBarStore.Merge(stored, await FetchAsync(symbol, name, "1mo", cancellationToken), complete: false);

                if (merged is null)
                {
                    merged = TurnoverLeaderBarStore.Merge(
                        stored, await FetchAsync(symbol, name, YahooFinanceDailyQuoteClient.FullRange, cancellationToken), complete: true)!;
                    full++;
                }

                if (merged.Count == 0)
                {
                    failed.Add(symbol);
                }
                else if (await store.SaveAsync(market, symbol, merged, cancellationToken))
                {
                    updated++;
                }

                rateLimits = 0;
            }
            catch (YahooFinanceRateLimitedException exception)
            {
                failed.Add(symbol);
                logger.LogWarning(exception, "{Symbol} 日 K 被限流。", symbol);

                // 不做重試風暴：連續被擋就停，已完成的照常保存，下一次從一個月內的重疊接回來。
                if (++rateLimits >= MaxConsecutiveRateLimits)
                {
                    return new Report(symbols.Length, updated, full, failed, Stopped: true);
                }

                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                failed.Add(symbol);
                logger.LogWarning(exception, "{Symbol} 日 K 更新失敗，保留原有資料。", symbol);
            }

            if (++done % 50 == 0)
            {
                progress?.Report($"海外上榜股日 K：{done}/{symbols.Length}");
            }
        }

        return new Report(symbols.Length, updated, full, failed, Stopped: false);
    }

    private async Task<IReadOnlyList<TurnoverLeaderBar>> FetchAsync(
        string symbol, string name, string range, CancellationToken cancellationToken)
    {
        var series = await client.GetDailyTimeSeriesAsync(symbol, name, range, completedOnly: true, cancellationToken);
        await Task.Delay(RequestDelayMilliseconds, cancellationToken);
        return TurnoverLeaderBarStore.From(series);
    }
}
