using System.Globalization;
using System.Text;
using System.Text.Json;
using Invest.Web.Domain.Stocks;

namespace Invest.Web.Infrastructure.MarketData.Turnover;

public sealed record TurnoverLeaderBar(DateOnly Date, decimal? Open, decimal? High, decimal? Low, decimal Close, decimal Volume);

/// <summary>
/// 海外成交排行上榜股的日 K（data 分支 imports-turnover-bars/{市場}/{代號}.json）。
///
/// 以前網站每次匯出都從空目錄開始，把歷來上榜的五百多檔重新向 Yahoo 抓兩年日 K，佔掉發布大半時間。
/// 改由美股、日韓每日流程收盤後更新這裡，匯出只讀檔。
///
/// 每檔一個檔案、每個交易日一行：新上榜只多一個檔案，平常每檔只多一行，git 幾乎不長大。
/// </summary>
public sealed class TurnoverLeaderBarStore(string directory)
{
    public TurnoverLeaderBarStore(IHostEnvironment environment)
        : this(Path.GetFullPath(Path.Combine(environment.ContentRootPath, "../../data/imports-turnover-bars")))
    {
    }

    public async Task<IReadOnlyList<TurnoverLeaderBar>> LoadAsync(
        string market, string symbol, CancellationToken cancellationToken = default)
    {
        var path = GetPath(market, symbol);
        if (!File.Exists(path))
        {
            return [];
        }

        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return [.. document.RootElement.GetProperty("bars").EnumerateArray().Select(row => new TurnoverLeaderBar(
            DateOnly.ParseExact(row[0].GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Number(row[1]), Number(row[2]), Number(row[3]), row[4].GetDecimal(), row[5].GetDecimal()))];

        static decimal? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : null;
    }

    /// <summary>內容沒變就不重寫。回傳是否有寫入。</summary>
    public async Task<bool> SaveAsync(
        string market, string symbol, IEnumerable<TurnoverLeaderBar> bars, CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder("{\"symbol\":").Append(JsonSerializer.Serialize(symbol)).Append(",\"bars\":[");
        var separator = "\n";
        foreach (var bar in bars.OrderBy(bar => bar.Date))
        {
            text.Append(separator)
                .Append(CultureInfo.InvariantCulture, $"[\"{bar.Date:yyyy-MM-dd}\",{Text(bar.Open)},{Text(bar.High)},{Text(bar.Low)},{Text(bar.Close)},{Text(bar.Volume)}]");
            separator = ",\n";
        }

        var content = text.Append("\n]}\n").ToString();
        var path = GetPath(market, symbol);
        if (File.Exists(path) && await File.ReadAllTextAsync(path, cancellationToken) == content)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, content, cancellationToken);
        File.Move(temporary, path, overwrite: true);
        return true;

        // 來源是單精度浮點（136.19999694…），六位小數已遠多於畫面顯示的位數。
        static string Text(decimal? value) => value is { } number
            ? decimal.Round(number, 6).ToString("0.######", CultureInfo.InvariantCulture)
            : "null";
    }

    /// <summary>
    /// 把新抓到的日 K 併進既有歷史：同一天以新的為準，既有的日期一天都不會少。
    /// 新舊重疊的收盤價對不上代表分割後 Yahoo 重算了整段歷史，或兩段之間接不起來時，
    /// 回傳 null，由呼叫端改抓整段（<paramref name="complete"/>）；那時更早的舊資料按同一比例換算。
    /// </summary>
    public static IReadOnlyList<TurnoverLeaderBar>? Merge(
        IReadOnlyList<TurnoverLeaderBar> stored, IReadOnlyList<TurnoverLeaderBar> fetched, bool complete)
    {
        if (stored.Count == 0 || fetched.Count == 0)
        {
            return complete ? (fetched.Count > 0 ? fetched : stored) : null;
        }

        var byDate = stored.ToDictionary(bar => bar.Date);
        var overlap = fetched.Where(bar => byDate.ContainsKey(bar.Date)).ToArray();
        if (!complete && (overlap.Length == 0
            || overlap.Any(bar => Math.Abs(bar.Close - byDate[bar.Date].Close) > bar.Close * 0.005m)))
        {
            return null;
        }

        if (complete && overlap.Length > 0)
        {
            var ratio = overlap[0].Close / byDate[overlap[0].Date].Close;
            if (Math.Abs(ratio - 1m) > 0.005m)
            {
                foreach (var bar in stored.Where(bar => bar.Date < overlap[0].Date))
                {
                    byDate[bar.Date] = bar with
                    {
                        Open = bar.Open * ratio, High = bar.High * ratio, Low = bar.Low * ratio, Close = bar.Close * ratio,
                        Volume = decimal.Round(bar.Volume / ratio, 0)
                    };
                }
            }
        }

        foreach (var bar in fetched)
        {
            byDate[bar.Date] = bar;
        }

        return [.. byDate.Values.OrderBy(bar => bar.Date)];
    }

    public static IReadOnlyList<TurnoverLeaderBar> From(IEnumerable<KeyValuePair<DateOnly, DailyQuote>> series)
        => [.. series.Where(pair => pair.Value.ClosePrice is > 0m).OrderBy(pair => pair.Key).Select(pair => new TurnoverLeaderBar(
            pair.Key, pair.Value.OpenPrice, pair.Value.HighPrice, pair.Value.LowPrice,
            pair.Value.ClosePrice!.Value, pair.Value.TradingVolume))];

    private string GetPath(string market, string symbol)
    {
        if (symbol.Length == 0 || symbol.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '^' or '=')))
        {
            throw new ArgumentException($"不支援的代號：{symbol}", nameof(symbol));
        }

        return Path.Combine(directory, market.ToLowerInvariant(), symbol + ".json");
    }
}
