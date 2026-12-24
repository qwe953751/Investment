using System.Net;
using Invest.Web.Domain.Stocks;
using Invest.Web.Infrastructure.MarketData;
using Invest.Web.Infrastructure.MarketData.Intraday;

namespace Invest.Web.Tests;

/// <summary>
/// 2026-12-23：盤中換棒時櫃買的 ETF 名冊回 HTTP 525，舊寫法連上市 ETF 一起停收，
/// 25 分鐘的快照沒有任何 ETF，收工時整場還被標成紅燈。
/// </summary>
public sealed class IntradayEtfRosterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 11, 32, 0, TimeSpan.FromHours(8));

    [Fact]
    public async Task 櫃買失敗時上市用官方名冊_上櫃用備援清單_恢復後換回官方()
    {
        var source = new RosterSource { TpexFails = true };
        var roster = NewRoster();

        await roster.ReadAsync(source.ReadAsync, T0);

        Assert.True(roster.NeedsBackup);
        Assert.Equal("上櫃名冊讀取失敗（HTTP 525）", roster.FailureSummary);

        roster.UseBackup([(Market.Tpex, "006201"), (Market.Twse, "0099")], [(Market.Tpex, "00679B"), (Market.Tpex, "006201")]);

        // 上市已有官方名冊，備援裡的上市代號不採用；上櫃是快照與前一交易日的聯集。
        Assert.Equal(
            [(Market.Twse, "0050"), (Market.Twse, "0056"), (Market.Tpex, "006201"), (Market.Tpex, "00679B")],
            roster.Universe!);
        Assert.Equal(["006201", "00679B"], roster.BackupTickers.Order(StringComparer.Ordinal));
        Assert.False(roster.HasMissingMarket);

        // 兩分鐘內不重試；到點只重讀失敗的那邊，成功就換回官方名冊。
        Assert.False(roster.ShouldRead(T0.AddSeconds(119)));
        Assert.True(roster.ShouldRead(T0.AddMinutes(2)));
        source.TpexFails = false;
        source.Calls.Clear();
        await roster.ReadAsync(source.ReadAsync, T0.AddMinutes(2));

        Assert.Equal([Market.Tpex], source.Calls);
        Assert.Equal([(Market.Twse, "0050"), (Market.Twse, "0056"), (Market.Tpex, "006201"), (Market.Tpex, "00990B")], roster.Universe!);
        Assert.Empty(roster.BackupTickers);
        Assert.Null(roster.FailureSummary);
        Assert.False(roster.ShouldRead(T0.AddHours(5)));
    }

    [Fact]
    public async Task 第一次失敗會當場再試一次_之後每次只試一次()
    {
        var source = new RosterSource { TpexFails = true };
        var roster = NewRoster();

        await roster.ReadAsync(source.ReadAsync, T0);
        Assert.Equal(2, source.Calls.Count(market => market == Market.Tpex));
        Assert.Equal(1, source.Calls.Count(market => market == Market.Twse));

        source.Calls.Clear();
        await roster.ReadAsync(source.ReadAsync, T0.AddMinutes(2));
        Assert.Equal([Market.Tpex], source.Calls);
    }

    [Fact]
    public async Task 沒有任何備援時只收讀得到的市場_而且一定算缺漏()
    {
        var roster = NewRoster();
        await roster.ReadAsync(new RosterSource { TpexFails = true }.ReadAsync, T0);
        roster.UseBackup([], []);

        Assert.Equal(2, roster.Universe!.Count);
        Assert.True(roster.HasMissingMarket);

        var empty = NewRoster();
        await empty.ReadAsync((_, _) => throw new HttpRequestException("x"), T0);
        Assert.Null(empty.Universe);
        Assert.Equal("上市名冊讀取失敗（連線失敗）、上櫃名冊讀取失敗（連線失敗）", empty.FailureSummary);
    }

    [Fact]
    public async Task 名冊卡住不回時會逾時放棄_不拖住熱門股()
    {
        var roster = new IntradayEtfRoster { AttemptTimeout = TimeSpan.FromMilliseconds(30), RetryDelay = TimeSpan.Zero };

        await roster.ReadAsync(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        }, T0).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("逾時", roster.FailureSummary, StringComparison.Ordinal);
    }

    /// <summary>12/23 的實際順序：7 輪沒有 ETF、之後恢復。當下就亮黃色警報，恢復後自動消掉，收工不再紅燈。</summary>
    [Fact]
    public void 缺漏超過兩成輪次就通知_恢復後消掉()
    {
        var gaps = new IntradayEtfGapMonitor();

        var (update, warning) = gaps.Record("上櫃名冊讀取失敗（HTTP 525）", T0);
        Assert.True(update);
        Assert.Contains("在 1/1 輪缺漏：上櫃名冊讀取失敗（HTTP 525）", warning, StringComparison.Ordinal);

        Assert.Equal((true, (string?)null), gaps.Record(null, T0));

        // 一整天只有零星一輪缺漏不通知，也不去動已經存在的警報。
        for (var round = 0; round < 20; round++)
        {
            gaps.Record(null, T0);
        }

        Assert.Equal((false, (string?)null), gaps.Record("ETF 報價整批查詢失敗", T0));
        Assert.Equal(2, gaps.DegradedRounds);
    }

    [Fact]
    public async Task 警報只在狀態改變時寫入_寫失敗不影響收集()
    {
        var log = new List<string>();
        var alert = new IntradayCollectorAlert(
            "ETF 盤中報價",
            (message, _) => { log.Add(message); return Task.CompletedTask; },
            _ => { log.Add("resolved"); return Task.CompletedTask; });

        await alert.UpdateAsync("缺漏", default);
        await alert.UpdateAsync("還是缺漏", default);
        await alert.UpdateAsync(null, default);
        await alert.UpdateAsync(null, default);
        await alert.UpdateAsync("又缺漏", default);
        await alert.UpdateAsync("又缺漏", default);
        // 內容變了要更新同一則（舊版只發第一次，訊息停在幾小時前），內容一樣就不再寫資料庫。
        Assert.Equal(["缺漏", "還是缺漏", "resolved", "又缺漏"], log);

        var broken = new IntradayCollectorAlert("x", (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        await broken.UpdateAsync("缺漏", default);
    }

    private static IntradayEtfRoster NewRoster() => new() { RetryDelay = TimeSpan.Zero };

    private sealed class RosterSource
    {
        public bool TpexFails { get; set; }

        public List<Market> Calls { get; } = [];

        public Task<IReadOnlyList<TaiwanEtf>> ReadAsync(Market market, CancellationToken cancellationToken)
        {
            Calls.Add(market);

            return market == Market.Tpex && TpexFails
                ? throw new HttpRequestException("ssl", null, (HttpStatusCode)525)
                : Task.FromResult<IReadOnlyList<TaiwanEtf>>(market == Market.Twse
                    ? [new(market, "0056", ""), new(market, "0050", ""), new(market, "00625K", "外幣線")]
                    : [new(market, "00990B", ""), new(market, "006201", "")]);
        }
    }
}
