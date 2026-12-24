namespace Invest.Web.Infrastructure.MarketData.Intraday;

/// <summary>
/// 收集器執行中發出的黃色警報：狀態或內容改變才寫資料庫，寫失敗 10 分鐘後再試，
/// 任何錯誤都不影響收集（只有外層要求停止時才往外丟）。
/// </summary>
internal sealed class IntradayCollectorAlert(
    string source,
    Func<string, CancellationToken, Task> raise,
    Func<CancellationToken, Task> resolve)
{
    private bool known;
    private string? current;
    private DateTimeOffset retryAt = DateTimeOffset.MinValue;

    /// <summary><paramref name="warning"/> 有內容就發出警報（內容變了就更新同一則），null 就把它消掉。</summary>
    public async Task UpdateAsync(string? warning, CancellationToken cancellationToken)
    {
        if ((known && current == warning) || DateTimeOffset.UtcNow < retryAt)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            await (warning is null ? resolve(timeout.Token) : raise(warning, timeout.Token));
            known = true;
            current = warning;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            retryAt = DateTimeOffset.UtcNow.AddMinutes(10);
            Console.WriteLine($"{source}通知更新失敗（{exception.GetType().Name}），收集繼續。");
        }
    }
}
