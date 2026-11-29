using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NutLens.Analysis;
using NutLens.Core.Analysis;
using NutLens.Core.Sessions;

namespace NutLens.CaptureProbe;

/// <summary>
/// 配信先の調査（F-29 / ADR-0040）の通し確認。
///
/// <para>
/// <b>単体テストでは守れない部分を確かめる。</b>
/// プロンプトの組み立てとパースはテストで固めてあるが、
/// 「実際に <c>claude -p --resume</c> を回して配信先が返るか」「いくらかかるか」は
/// 本物を呼ばないと分からない。
/// </para>
/// <para>
/// <b>利用者の Claude の利用枠を使う。</b>実測では 1 作品あたり $0.4 前後。
/// </para>
/// </summary>
internal static class AvailabilityProbe
{
    public static async Task<int> RunAsync(
        string sessionDirectory,
        string title,
        int? year,
        int maxTurns)
    {
        if (!Directory.Exists(sessionDirectory))
        {
            Console.Error.WriteLine($"セッションフォルダが見つかりません: {sessionDirectory}");
            return 5;
        }

        string? workRoot = Path.GetDirectoryName(sessionDirectory);
        string folderName = Path.GetFileName(sessionDirectory);

        if (workRoot is null || !SessionId.TryParse(folderName, out SessionId sessionId))
        {
            Console.Error.WriteLine($"セッションフォルダの名前が UUID ではありません: {folderName}");
            return 5;
        }

        SessionLayout layout = new(workRoot, sessionId);

        string promptPath = Path.Combine(layout.Root, "availability-prompt.md");
        string schemaPath = Path.Combine(layout.Root, "schema", "availability.schema.json");

        if (!File.Exists(promptPath) || !File.Exists(schemaPath))
        {
            Console.Error.WriteLine("配信先のテンプレートがセッションフォルダにありません。");
            Console.Error.WriteLine($"  期待した場所: {promptPath}");
            Console.Error.WriteLine($"  期待した場所: {schemaPath}");
            Console.Error.WriteLine("先に --analyze を走らせて analyzer/ を配置してください。");
            return 5;
        }

        string region = RegionResolver.Resolve(null);

        Console.WriteLine($"セッション   : {sessionId}");
        Console.WriteLine($"作業ディレクトリ : {layout.Root}");
        Console.WriteLine($"作品         : {title}{(year is int y ? $" ({y})" : string.Empty)}");
        Console.WriteLine($"地域         : {region}（OS の設定から）");
        Console.WriteLine($"最大ターン   : {maxTurns}");
        Console.WriteLine();

        AvailabilityRequest request = new(
            sessionId,
            layout.Root,
            title,
            year,
            region,
            File.ReadAllText(schemaPath),
            File.ReadAllText(promptPath),
            maxTurns,
            layout.ClaudeLogFile,
            ExecutablePath: null);

        Console.WriteLine("--- 起動する引数（プロンプトは標準入力） ---");
        ClaudeInvocation invocation = AvailabilityService.BuildInvocation(request);
        Console.WriteLine($"  再開         : {invocation.Resume}");
        Console.WriteLine($"  許可ツール   : {invocation.Tools}");
        Console.WriteLine($"  プロンプト長 : {invocation.Prompt.Length} 文字");
        Console.WriteLine();

        AvailabilityService service = new(
            new ClaudeCliAnalysisEngine(new ClaudeCliLocator()),
            new AvailabilityResultParser());

        Console.WriteLine("--- claude -p --resume を起動します ---");
        DateTimeOffset startedAt = DateTimeOffset.Now;

        AvailabilityOutcome outcome = await service
            .LookUpAsync(request, CancellationToken.None)
            .ConfigureAwait(false);

        TimeSpan elapsed = DateTimeOffset.Now - startedAt;
        Console.WriteLine($"  所要: {elapsed.TotalSeconds:0.0} 秒");
        Console.WriteLine();

        if (!outcome.Succeeded)
        {
            Console.Error.WriteLine($"失敗: {outcome.ErrorMessage}");
            Console.Error.WriteLine("--- 生の出力（先頭 800 文字）---");
            Console.Error.WriteLine(Head(outcome.RawOutput, 800));
            return 1;
        }

        AvailabilityResult result = outcome.Result!;

        Console.WriteLine($"配信サービス : {result.Services.Count} 件");
        foreach (StreamingService service1 in result.Services)
        {
            string mark = service1.Confirmation == AvailabilityConfirmation.Verified ? "確認済み" : "未確認";
            Console.WriteLine($"  [{mark}] {service1.Name} / {service1.Kind}");
            if (service1.SafeUrl is string url)
            {
                Console.WriteLine($"           {url}");
            }
        }

        if (result.Services.Count == 0)
        {
            // **「配信なし」とは言わない**（ADR-0040 決定 4）。
            Console.WriteLine("  （確認できませんでした。配信されていないとは限りません）");
        }

        Console.WriteLine();
        Console.WriteLine($"補足         : {result.Notes.Count} 件");
        foreach (string note in result.Notes)
        {
            Console.WriteLine($"  - {note}");
        }

        Console.WriteLine();
        Console.WriteLine("--- 費用とターン数（生の出力から）---");
        foreach (string line in ExtractCostLines(outcome.RawOutput))
        {
            Console.WriteLine($"  {line}");
        }

        return 0;
    }

    /// <summary>
    /// 費用とターン数だけを拾う。
    /// 生の出力は数 KB あるので、全部出すと読めない。
    /// </summary>
    private static IReadOnlyList<string> ExtractCostLines(string raw)
    {
        List<string> found = [];

        foreach (string key in (string[])["total_cost_usd", "num_turns", "stop_reason", "duration_api_ms"])
        {
            int index = raw.IndexOf($"\"{key}\"", StringComparison.Ordinal);
            if (index < 0)
            {
                continue;
            }

            int end = raw.IndexOfAny([',', '}'], index);
            if (end > index)
            {
                found.Add(raw[index..end].Trim());
            }
        }

        return found.Count > 0 ? found : ["（見つかりませんでした）"];
    }

    private static string Head(string value, int length) =>
        value.Length <= length ? value : value[..length];
}
