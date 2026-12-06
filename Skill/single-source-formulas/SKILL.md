---
name: single-source-formulas
description: 讓金融或業務公式只在一個地方定義：用 C# Expression Tree 寫公式，同一份表示式在後端編譯執行、產生瀏覽器 JS 模組、產生 SQL（例如 generated column），並用一致性測試讓 C#／JS／SQL 對同一組案例算出相同結果。用在同一個公式需要在後端、前端、資料庫三處計算，或發現前端與後端算出不同數字時（只適用 .NET 專案；其他語言可比照「單一定義＋產生器＋一致性測試」的做法）。
---

# 公式只定義一次

同一個公式在 C#、JS、SQL 各手寫一份，遲早會不一致（四捨五入、空值、除以零的處理各不相同）。
做法：**公式只寫一次**，其他地方都從它產生，並用測試證明三邊結果相同。

適用前提：公式只用四則運算、比較、條件（`?:`）與常數。超出範圍時產生器丟 `NotSupportedException`，不會默默產生錯的程式。

## 1. 用 Expression 定義

```csharp
using System.Globalization;
using System.Linq.Expressions;

// 唯一的公式定義。C# 執行同一個 expression，前端與資料庫只使用產生出來的表示式。
public static class Formulas
{
    public static readonly Expression<Func<decimal, decimal, decimal, bool, decimal>> Gain =
        (initial, final, net, adjusted) => final - initial - (adjusted ? net : 0);
    public static readonly Expression<Func<decimal, decimal, decimal?>> Percent =
        (gain, capital) => capital > 0 ? gain / capital * 100 : null;
    public static readonly Expression<Func<decimal, decimal, decimal>> Exchange = (amount, rate) => amount * rate;

    // 後端直接編譯執行
    public static readonly Func<decimal, decimal, decimal, bool, decimal> CalculateGain = Gain.Compile();
    public static readonly Func<decimal, decimal, decimal?> CalculatePercent = Percent.Compile();

    // 給資料庫的 generated column：round(amount * fx_rate, 2)
    public static string ExchangeSql => $"round({Emit(Exchange.Body, sql: true).Replace("rate", "fx_rate", StringComparison.Ordinal)}, 2)";

    // 給瀏覽器的模組（靜態站輸出時寫成 formulas.js）
    public static string BrowserModule()
    {
        var functions = new (string Name, LambdaExpression Formula)[] { ("gain", Gain), ("percent", Percent), ("exchange", Exchange) };
        return "// Generated from Formulas.cs; do not hand-edit.\n"
            + "globalThis.Formulas = (() => {\n"
            + string.Join('\n', functions.Select(f =>
                $"const {f.Name}=({string.Join(',', f.Formula.Parameters.Select(p => p.Name))})=>{Emit(f.Formula.Body, sql: false)};"))
            + "\nreturn {" + string.Join(',', functions.Select(f => f.Name)) + "};\n})();\n";
    }

    private static string Emit(Expression expression, bool sql) => expression switch
    {
        ParameterExpression parameter => parameter.Name!,
        ConstantExpression constant => constant.Value is null ? "null" : Convert.ToString(constant.Value, CultureInfo.InvariantCulture)!,
        UnaryExpression unary when unary.NodeType == ExpressionType.Convert => Emit(unary.Operand, sql),
        ConditionalExpression conditional => sql
            ? $"(case when {Emit(conditional.Test, true)} then {Emit(conditional.IfTrue, true)} else {Emit(conditional.IfFalse, true)} end)"
            : $"({Emit(conditional.Test, false)}?{Emit(conditional.IfTrue, false)}:{Emit(conditional.IfFalse, false)})",
        BinaryExpression binary => $"({Emit(binary.Left, sql)}{Operator(binary.NodeType)}{Emit(binary.Right, sql)})",
        _ => throw new NotSupportedException($"公式不支援的表示式：{expression.NodeType}")
    };

    private static string Operator(ExpressionType type) => type switch
    {
        ExpressionType.Add => "+", ExpressionType.Subtract => "-", ExpressionType.Multiply => "*",
        ExpressionType.Divide => "/", ExpressionType.GreaterThan => ">",
        _ => throw new NotSupportedException($"公式不支援的運算：{type}")
    };
}
```

**驗證紀錄（2026-12-06）：** 上面這段原樣用 .NET 10.0.302 編譯執行，產生的 JS 交給 Node 執行：`gain(100,150,20,true)`、`percent(30,0)`、`percent(30,120)`
C# 得到 `30, null, 25.00`，JS 得到 `30, null, 25`；SQL 產生 `round((amount*fx_rate), 2)`。

要支援更多運算子（`<`、`>=`、`==`、`&&`）就在 `Operator` 加上對應，SQL 與 JS 的寫法不同時（例如 `&&` 對 `and`）依 `sql` 參數分開。

## 2. 分工

- **C#**：唯一的公式來源；後端計算直接呼叫編譯後的委派。
- **瀏覽器**：只載入產生的模組；前端程式只做篩選、日期窗口、資料編排、格式化，所有金額／百分比運算呼叫產生的函式。
  資料編排的 JS（不含公式）可以放在 C# 的字串常數裡跟模組一起輸出，但裡面**不准出現運算公式**。
- **SQL**：migration 裡的 generated column 用產生的字串；測試檢查 migration 檔案真的包含這個字串。

## 3. 一致性測試（必做）

下面的 `BuildCases`、`CalculateInCSharp`、`RepoRoot` 換成專案自己的案例產生、C# 計算與找 repo 根目錄的方法。

```csharp
[Fact]
public void 資料庫的換算欄與CSharp公式相同()
{
    var migration = File.ReadAllText(Path.Combine(RepoRoot(), "db", "075_fx.sql"));
    Assert.Contains("generated always as (" + Formulas.ExchangeSql + ") stored", migration);
}

[Fact]
public async Task 產生的瀏覽器模組與CSharp對同一批案例算出相同結果()
{
    // 1. 用 C# 算出一批案例（含 null、0、負數、除以零的邊界）的預期值
    var cases = BuildCases().Select(c => new { input = c, expected = CalculateInCSharp(c) });
    // 2. 把產生的模組＋案例＋斷言寫成一個 .cjs，交給 node 執行
    var script = Formulas.BrowserModule()
        + "\nconst assert=require('node:assert/strict');\n"
        + "for(const item of " + JsonSerializer.Serialize(cases, new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "){"
        + "const actual=Formulas.gain(item.input.initial,item.input.final,item.input.net,item.input.adjusted);"
        + "assert.ok(Math.abs(actual-item.expected)<1e-7, actual+' != '+item.expected);}";
    var path = Path.Combine(Path.GetTempPath(), $"formulas-{Guid.NewGuid():N}.cjs");
    try
    {
        await File.WriteAllTextAsync(path, script);
        var node = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe") : "node";
        var start = new ProcessStartInfo(node) { RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(path);
        using var process = Process.Start(start)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }
    finally { File.Delete(path); }
}
```

- 數字比較用容差（JS 是 double、C# 是 decimal），容差要小到抓得出公式錯誤（例如 1e-7）。
- 案例要涵蓋邊界：null、0、負數、分母 ≤ 0、旗標開關兩種。
- 反向檢查：故意改壞產生器（例如把 `-` 印成 `+`），測試要轉紅。

## 4. 規則

- 前端或 SQL 裡出現手寫的同一公式，就是 bug。
- 要加新的指標時，先問「它需要在幾個地方算」；只在後端算的不必走這套。
- 把「公式唯一來源」寫進 AGENTS.md，並註明這個例外適用的範圍，避免其他指標被順手改成前端手寫。

來源：Invest 專案 `AssetPerformanceFormulas.cs`（2026-11 上線，正式使用中）與 `AssetPerformanceBrowserTests`。
