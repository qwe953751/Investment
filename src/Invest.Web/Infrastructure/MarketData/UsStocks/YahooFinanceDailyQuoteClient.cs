using System.Net;
using System.Text.Json;
using Invest.Web.Domain.Stocks;

namespace Invest.Web.Infrastructure.MarketData.UsStocks;

/// <summary>
/// 讀取 Yahoo Finance 公開 chart API 的美股每日收盤行情，是
/// <see cref="UsMarketDataDownloader"/> 目前實際呼叫的美股資料源
/// （<see cref="AlphaVantageDailyQuoteClient"/> 保留在程式碼中作備援，沒有接線）。
///
/// 這支端點沒有官方文件、不需要 API key，也沒有公佈的配額限制——是 yfinance 套件
/// 底層用的同一支端點。用 range=2y 拿近兩年（約 500 個交易日）歷史，遠超過畫
/// K 線 MA240（240 個交易日）所需，又不像 range=max 那樣把幾十年歷史整批灌進
/// 逐日一檔的 data/imports-us 快照，徒增檔案數。因為沒有官方 SLA，可能改版或
/// 臨時擋掉，呼叫方要自行決定重試或降級策略。
/// </summary>
public sealed class YahooFinanceDailyQuoteClient(
    HttpClient httpClient,
    ILogger<YahooFinanceDailyQuoteClient> logger,
    TimeProvider? timeProvider = null)
{
    public const string FullRange = "2y";

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyDictionary<DateOnly, DailyQuote>> GetDailyTimeSeriesAsync(
        string ticker,
        string name,
        CancellationToken cancellationToken = default)
        => await GetDailyTimeSeriesAsync(ticker, name, FullRange, completedOnly: false, cancellationToken);

    /// <param name="completedOnly">只回傳已收盤的交易日；交易時段中執行時，今天那根還在變動的棒不會被當成收盤。</param>
    public async Task<IReadOnlyDictionary<DateOnly, DailyQuote>> GetDailyTimeSeriesAsync(
        string ticker,
        string name,
        string range,
        bool completedOnly,
        CancellationToken cancellationToken = default)
    {
        if (await FetchSeriesAsync(ticker, range, cancellationToken) is not { } series)
        {
            return new Dictionary<DateOnly, DailyQuote>();
        }

        var bars = ReadBars(series);

        // 日 K 有時只給開高低量、收盤是 null，而且一整天都不補（2026-12-22 美股全部如此，12-18 拖了四天）。
        // 收盤價在同一份回應的 meta 裡；已經隔了一個交易日的，則是 range=1d 回應的「前一日收盤」。
        // 隔天連開高低量都可能被清成 null（12-22 就是），那時由 30 分鐘線還原。
        FillLatestClose(ticker, series, bars);

        if (bars.Count >= 2 && (bars[^2].IsMissingClose || bars[^2].IsEmpty))
        {
            await FillPreviousCloseAsync(ticker, bars, cancellationToken);
        }

        if (completedOnly && bars.Count > 0 && !IsSessionCompleted(series, bars[^1].Date))
        {
            bars.RemoveAt(bars.Count - 1);
        }

        return ToQuotes(ticker, name, bars);
    }

    private async Task<JsonElement?> FetchSeriesAsync(
        string ticker, string range, CancellationToken cancellationToken, string interval = "1d")
    {
        var url = "https://query1.finance.yahoo.com/v8/finance/chart/"
            + Uri.EscapeDataString(ticker)
            + $"?range={range}&interval={interval}";

        using var response = await httpClient.GetAsync(url, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogWarning("Yahoo Finance 查無 {Ticker} 的資料（404）。", ticker);
            return null;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new YahooFinanceRateLimitedException(
                $"Yahoo Finance 回傳 429（{ticker}），呼叫過於頻繁，稍後再試。");
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var chart = document.RootElement.GetProperty("chart");

        if (chart.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            logger.LogWarning(
                "Yahoo Finance 回傳錯誤（{Ticker}）：{Description}",
                ticker,
                error.TryGetProperty("description", out var description)
                    ? description.GetString()
                    : error.ToString());
            return null;
        }

        if (!chart.TryGetProperty("result", out var result)
            || result.ValueKind != JsonValueKind.Array
            || result.GetArrayLength() == 0)
        {
            logger.LogWarning("Yahoo Finance 回應中找不到 result（{Ticker}）。", ticker);
            return null;
        }

        // document 在離開方法時釋放，要帶出去的節點先複製一份。
        return result[0].Clone();
    }

    private sealed record Bar(DateOnly Date, decimal? Open, decimal? High, decimal? Low, decimal? Close, decimal? Volume)
    {
        /// <summary>有成交、有高低價，只差收盤價。整根都是 null 的休市佔位棒不算。</summary>
        public bool IsMissingClose => Close is null && High is > 0m && Low is > 0m && Volume is > 0m;

        /// <summary>整列都是 null：休市佔位棒，或 Yahoo 把已收盤那天清空了。</summary>
        public bool IsEmpty => Open is null && High is null && Low is null && Close is null;
    }

    private static List<Bar> ReadBars(JsonElement series)
    {
        var bars = new List<Bar>();

        if (!series.TryGetProperty("timestamp", out var timestamps) || timestamps.ValueKind != JsonValueKind.Array)
        {
            return bars;
        }

        // 這支端點沒有官方文件，`indicators.quote` 這層形狀理論上可能改版或缺漏；
        // 用 TryGetProperty／長度檢查取代直接索引，缺這層時當成查無資料處理，
        // 不要讓單一檔股票的格式異常整批中止 UsMarketDataDownloader 的回補。
        if (!series.TryGetProperty("indicators", out var indicators)
            || !indicators.TryGetProperty("quote", out var quoteArray)
            || quoteArray.ValueKind != JsonValueKind.Array
            || quoteArray.GetArrayLength() == 0)
        {
            return bars;
        }

        var quote = quoteArray[0];
        var opens = ReadDecimalArray(quote, "open");
        var highs = ReadDecimalArray(quote, "high");
        var lows = ReadDecimalArray(quote, "low");
        var closes = ReadDecimalArray(quote, "close");
        var volumes = ReadDecimalArray(quote, "volume");
        var timeZone = ResolveExchangeTimeZone(series);
        var index = 0;

        foreach (var timestamp in timestamps.EnumerateArray())
        {
            bars.Add(new Bar(
                ToExchangeDate(timestamp.GetInt64(), timeZone),
                opens.ElementAtOrDefault(index),
                highs.ElementAtOrDefault(index),
                lows.ElementAtOrDefault(index),
                closes.ElementAtOrDefault(index),
                volumes.ElementAtOrDefault(index)));
            index++;
        }

        return bars;
    }

    private void FillLatestClose(string ticker, JsonElement series, List<Bar> bars)
    {
        if (bars.Count == 0 || !bars[^1].IsMissingClose
            || !IsSessionCompleted(series, bars[^1].Date)
            || ReadMetaNumber(series, "regularMarketTime") is not { } time
            || ToExchangeDate((long)time, ResolveExchangeTimeZone(series)) != bars[^1].Date)
        {
            return;
        }

        bars[^1] = WithClose(ticker, bars[^1], ReadMetaNumber(series, "regularMarketPrice"));
    }

    private async Task FillPreviousCloseAsync(string ticker, List<Bar> bars, CancellationToken cancellationToken)
    {
        // chartPreviousClose 是「這段區間開始之前」的收盤價，所以只有 range=1d 的那一份才等於前一個交易日。
        if (await FetchSeriesAsync(ticker, "1d", cancellationToken) is not { } today
            || ReadBars(today) is not [var only]
            || only.Date != bars[^1].Date)
        {
            return;
        }

        var previous = bars[^2];
        if (previous.IsEmpty)
        {
            // 休市日沒有 30 分鐘線，自然維持空的。成交量不含開收盤競價，會比正式值低；
            // Yahoo 之後補回正式日 K 時，下一次更新會整列蓋掉。
            if (await FetchSeriesAsync(ticker, "5d", cancellationToken, "30m") is not { } intraday
                || ReadBars(intraday).Where(bar => bar.Date == previous.Date && bar.Close is not null).ToArray() is not { Length: > 0 } slices)
            {
                return;
            }

            previous = previous with
            {
                Open = slices[0].Open,
                High = slices.Max(bar => bar.High),
                Low = slices.Min(bar => bar.Low),
                Volume = slices.Sum(bar => bar.Volume ?? 0m)
            };
            logger.LogInformation("Yahoo Finance 的 {Ticker} {Date} 日 K 整列空白，由 30 分鐘線還原開高低量。", ticker, previous.Date);
        }

        bars[^2] = WithClose(ticker, previous, ReadMetaNumber(today, "chartPreviousClose"));
    }

    /// <summary>補上的收盤價必須落在當天高低價之間，對不上就維持缺漏，不猜。</summary>
    private Bar WithClose(string ticker, Bar bar, decimal? close)
    {
        // 日 K 的高低價是單精度浮點（136.19999…），與 meta 的 136.2 會差在末位；容許萬分之一。
        const decimal tolerance = 0.0001m;

        if (close is not > 0m || close > bar.High * (1m + tolerance) || close < bar.Low * (1m - tolerance))
        {
            logger.LogWarning(
                "Yahoo Finance 的 {Ticker} {Date} 沒有收盤價，替代值 {Close} 也不在當天高低價內，略過。",
                ticker, bar.Date, close);
            return bar;
        }

        logger.LogInformation("Yahoo Finance 的 {Ticker} {Date} 日 K 沒有收盤價，改用正式收盤 {Close}。", ticker, bar.Date, close);
        return bar with
        {
            Close = close,
            High = Math.Max(bar.High!.Value, close.Value),
            Low = Math.Min(bar.Low!.Value, close.Value)
        };
    }

    /// <summary>
    /// 那一天的正常交易時段是否已結束。用回應自己的時段判斷，不寫死 16:00：
    /// 美股半日市（例如 12-24）13:00 就收盤，日韓的收盤時間也不同。
    /// </summary>
    private bool IsSessionCompleted(JsonElement series, DateOnly date)
    {
        var timeZone = ResolveExchangeTimeZone(series);

        if (!series.TryGetProperty("meta", out var meta)
            || !meta.TryGetProperty("currentTradingPeriod", out var periods)
            || !periods.TryGetProperty("regular", out var regular)
            || !regular.TryGetProperty("start", out var start)
            || !regular.TryGetProperty("end", out var end))
        {
            // 沒有時段資訊時，只有「交易所當地日期已經過了那一天」才算收盤。
            return ToExchangeDate(clock.GetUtcNow().ToUnixTimeSeconds(), timeZone) > date;
        }

        var sessionDate = ToExchangeDate(start.GetInt64(), timeZone);
        return sessionDate > date
            || (sessionDate == date && clock.GetUtcNow().ToUnixTimeSeconds() >= end.GetInt64());
    }

    private static decimal? ReadMetaNumber(JsonElement series, string name)
        => series.TryGetProperty("meta", out var meta)
            && meta.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
                ? value.GetDecimal()
                : null;

    private static Dictionary<DateOnly, DailyQuote> ToQuotes(string ticker, string name, IEnumerable<Bar> bars)
    {
        var quotes = new Dictionary<DateOnly, DailyQuote>();

        foreach (var bar in bars)
        {
            if (bar.Close is not { } close)
            {
                continue;
            }

            var volume = bar.Volume ?? 0m;
            quotes[bar.Date] = new DailyQuote
            {
                Market = Market.Us,
                Ticker = ticker,
                Name = name,
                OpenPrice = bar.Open,
                HighPrice = bar.High,
                LowPrice = bar.Low,
                ClosePrice = close,
                TradingVolume = volume,
                // Yahoo 不直接提供成交金額，做法跟 AlphaVantageDailyQuoteClient 一致：
                // 用收盤價 × 成交量估算，見 DailyQuote.TradingValue 註解。
                TradingValue = decimal.Round(close * volume, 0)
            };
        }

        return quotes;
    }

    private static decimal?[] ReadDecimalArray(JsonElement quote, string propertyName)
    {
        if (!quote.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Select(element => element.ValueKind == JsonValueKind.Number ? (decimal?)element.GetDecimal() : null)
            .ToArray();
    }

    private static TimeZoneInfo ResolveExchangeTimeZone(JsonElement series)
    {
        if (series.TryGetProperty("meta", out var meta)
            && meta.TryGetProperty("exchangeTimezoneName", out var timeZoneName)
            && timeZoneName.ValueKind == JsonValueKind.String)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(timeZoneName.GetString()!);
            }
            catch (TimeZoneNotFoundException)
            {
            }
        }

        // 找不到時區資訊時退回美東時間，目前的觀察清單全是美東交易時段的個股。
        return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    }

    private static DateOnly ToExchangeDate(long unixSeconds, TimeZoneInfo timeZone)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, timeZone);
        return DateOnly.FromDateTime(local);
    }
}

/// <summary>
/// Yahoo Finance 端點回了 429（呼叫過於頻繁）。這支端點沒有公佈的配額，
/// 429 純粹代表短期內打太快，呼叫端應該退避後重試，不用像
/// <see cref="AlphaVantageQuotaExceededException"/> 那樣整批中止。
/// </summary>
public sealed class YahooFinanceRateLimitedException(string message) : Exception(message);
