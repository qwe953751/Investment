using Invest.Web.Infrastructure.Database;
using Npgsql;

namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 所有使用者資產持有的台股代號。分層抓取把它們一律放進每一輪的熱門層（使用者 2026-12-18 要求），
/// 持倉的盤中價格因此跟熱門股一樣新。
///
/// 只讀代號，不讀股數、成本或帳戶；日誌只印檔數，不印代號——Actions 日誌是公開的。
/// 美股帳戶的代號是英文字母，用格式排除（四到六碼數字，可帶一個英文字尾，例如 00981A）。
/// </summary>
public static class IntradayHoldingTickers
{
    internal const string Query = """
        select distinct upper(trim(h.ticker))
        from asset_holdings h
        where upper(trim(h.ticker)) ~ '^[0-9]{4,6}[A-Z]?$'
        """;

    public static async Task<IReadOnlySet<string>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await SupabaseConnection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Query, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var tickers = new HashSet<string>(StringComparer.Ordinal);

        while (await reader.ReadAsync(cancellationToken))
        {
            tickers.Add(reader.GetString(0));
        }

        return tickers;
    }
}
