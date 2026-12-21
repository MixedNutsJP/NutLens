using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NutLens.Core.Analysis;
using NutLens.Core.Diagnostics;
using NutLens.Core.Settings;

namespace NutLens.Analysis;

/// <summary>
/// <c>agy</c>（Antigravity CLI）を <c>stream-json</c> モードで起動して結果を受け取る（ADR-0043）。
///
/// <b>プロンプトはコマンドラインに載せず、標準入力から 1 行の JSON として渡す</b>（ADR-0038 準拠）。
/// ツール権限は <c>--dangerously-skip-permissions</c> を使わず、
/// セッション限定の <c>--settings</c> で書き込み・コマンド実行・ブラウザ・MCP を拒否する（ADR-0006 相当）。
/// </summary>
public sealed class AntigravityCliAnalysisEngine : IAnalysisEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding LogEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private readonly IAntigravityCliLocator locator;

    public AntigravityCliAnalysisEngine(IAntigravityCliLocator locator)
    {
        ArgumentNullException.ThrowIfNull(locator);
        this.locator = locator;
    }

    public async Task<ClaudeRunOutput> RunAsync(
        ClaudeInvocation invocation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        AntigravityExecutable executable = this.locator.Locate(invocation.ExecutablePath);

        string settingsFilePath = ResolveSettingsFilePath(invocation);
        string schemaFilePath = ResolveSchemaFilePath(invocation);

        // セッション限定の権限設定を書き出す。セッションフォルダ内なので終了時に自動で消える（5.5）。
        string settingsJson = BuildSettingsJson(invocation.Tools);
        File.WriteAllText(settingsFilePath, settingsJson, Utf8NoBom);

        if (!File.Exists(schemaFilePath))
        {
            File.WriteAllText(schemaFilePath, invocation.SchemaJson, Utf8NoBom);
        }

        ProcessStartInfo info = BuildStartInfo(executable, invocation, schemaFilePath, settingsFilePath);
        WriteLogHeader(invocation, executable, schemaFilePath, settingsFilePath);

        Stopwatch stopwatch = Stopwatch.StartNew();
        using Process process = new() { StartInfo = info };

        StringBuilder standardOutput = new();
        StringBuilder standardError = new();

        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                standardOutput.AppendLine(args.Data);
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                standardError.AppendLine(args.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                throw new AntigravityExecutionException("Antigravity CLI（agy）の起動に失敗しました。");
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new AntigravityExecutionException(
                $"Antigravity CLI（agy）を起動できませんでした: {executable.Path}",
                exception);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await WritePromptAsync(process, invocation.Prompt, cancellationToken).ConfigureAwait(false);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            AppendLog(invocation.LogFilePath, "--- 利用者がキャンセルしました ---");
            throw;
        }

        stopwatch.Stop();

        ClaudeRunOutput output = new(
            process.ExitCode,
            standardOutput.ToString(),
            standardError.ToString(),
            stopwatch.Elapsed);

        WriteLogBody(invocation.LogFilePath, output);
        return output;
    }

    /// <summary>
    /// <c>--input-format stream-json</c> へ流し込む 1 行 JSON を組み立てる（ADR-0043 決定 2）。
    /// </summary>
    internal static string BuildInputLine(string prompt)
    {
        StreamUserEvent payload = new("user", new StreamUserMessage(prompt));
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    /// <summary>
    /// <c>--settings</c> に渡すセッション限定の権限設定 JSON を組み立てる（ADR-0043 決定 3）。
    ///
    /// <para>
    /// Antigravity の権限エンジンでは <b>Deny &gt; Ask &gt; Allow</b> があらゆるモードより優先される。
    /// <c>command(*)</c>・<c>write_file(*)</c>・<c>execute_url(*)</c>・<c>mcp(*)</c> を拒否し、
    /// 配信先の調査（<c>Read</c> を含まないツール指定）では <c>read_file(*)</c> も拒否する。
    /// </para>
    /// </summary>
    internal static string BuildSettingsJson(string? tools)
    {
        bool allowFileRead = ShouldAllowFileRead(tools);

        List<string> deny =
        [
            "command(*)",
            "write_file(*)",
            "execute_url(*)",
            "mcp(*)",
        ];

        if (!allowFileRead)
        {
            deny.Insert(0, "read_file(*)");
        }

        AntigravitySessionSettings payload = new(
            AgentMode: string.Empty,
            ToolPermission: "request-review",
            AllowNonWorkspaceAccess: false,
            Permissions: new AntigravityPermissionRules(
                Allow: ["read_url(*)"],
                Deny: deny));

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    /// <summary>疎通確認用。すべてのツールを拒否する設定。</summary>
    internal static string BuildProbeSettingsJson()
    {
        AntigravitySessionSettings payload = new(
            AgentMode: string.Empty,
            ToolPermission: "request-review",
            AllowNonWorkspaceAccess: false,
            Permissions: new AntigravityPermissionRules(
                Allow: [],
                Deny:
                [
                    "read_file(*)",
                    "write_file(*)",
                    "command(*)",
                    "read_url(*)",
                    "execute_url(*)",
                    "mcp(*)",
                ]));

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    internal static ProcessStartInfo BuildStartInfo(
        AntigravityExecutable executable,
        ClaudeInvocation invocation,
        string schemaFilePath,
        string settingsFilePath)
    {
        ProcessStartInfo info = new()
        {
            FileName = executable.RequiresCmdShell ? "cmd.exe" : executable.Path,
            WorkingDirectory = invocation.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,

            // 既定は現在のコードページ。指定しないと日本語のプロンプトが化ける（ADR-0038）。
            StandardInputEncoding = Utf8NoBom,
        };

        if (executable.RequiresCmdShell)
        {
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(executable.Path);
        }

        foreach (string argument in BuildArguments(invocation, schemaFilePath, settingsFilePath))
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    internal static IReadOnlyList<string> BuildArguments(
        ClaudeInvocation invocation,
        string schemaFilePath,
        string settingsFilePath)
    {
        string model = string.IsNullOrWhiteSpace(invocation.Model)
            ? AntigravitySettings.DefaultModel
            : invocation.Model.Trim();

        int timeoutSeconds = invocation.Timeout is TimeSpan timeout && timeout.TotalSeconds >= 1
            ? (int)Math.Ceiling(timeout.TotalSeconds)
            : AntigravitySettings.DefaultTimeoutSeconds;

        List<string> arguments =
        [
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--model", model,
            "--json-schema", schemaFilePath,
            "--settings", settingsFilePath,
            "--disable-slash-commands",
            "--print-timeout", string.Format(CultureInfo.InvariantCulture, "{0}s", timeoutSeconds),
        ];

        // 再調査・配信先調査は、前回の応答から回収した conversation_id を渡す（ADR-0043 決定 4）。
        if (invocation.Resume && !string.IsNullOrWhiteSpace(invocation.ConversationId))
        {
            arguments.Add("--conversation");
            arguments.Add(invocation.ConversationId.Trim());
        }

        // プロンプト本文はここに積まない。標準入力から stream-json として渡す（ADR-0038）。
        return arguments;
    }

    private static bool ShouldAllowFileRead(string? tools)
    {
        if (string.IsNullOrWhiteSpace(tools))
        {
            return true;
        }

        string[] parts = tools.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (string.Equals(part, "Read", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveSettingsFilePath(ClaudeInvocation invocation) =>
        !string.IsNullOrWhiteSpace(invocation.SettingsFilePath)
            ? invocation.SettingsFilePath
            : Path.Combine(invocation.WorkingDirectory, Core.Sessions.SessionLayout.AntigravitySettingsFileName);

    private static string ResolveSchemaFilePath(ClaudeInvocation invocation) =>
        !string.IsNullOrWhiteSpace(invocation.SchemaFilePath)
            ? invocation.SchemaFilePath
            : Path.Combine(invocation.WorkingDirectory, "schema", "active.schema.json");

    private static async Task WritePromptAsync(
        Process process,
        string prompt,
        CancellationToken cancellationToken)
    {
        try
        {
            string line = BuildInputLine(prompt) + "\n";
            await process.StandardInput.WriteAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // 相手が先に落ちた場合は終了コードと標準エラーで判断する。
        }
        finally
        {
            // 閉じるまで stream-json セッションは次の入力を待ち続ける。
            process.StandardInput.Close();
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static void WriteLogHeader(
        ClaudeInvocation invocation,
        AntigravityExecutable executable,
        string schemaFilePath,
        string settingsFilePath)
    {
        StringBuilder builder = new();
        builder.AppendLine("=== NutLens / agy --input-format stream-json ===");
        builder.AppendLine(CultureInfo.InvariantCulture, $"実行ファイル : {executable.Path}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"版           : {executable.Version}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"cmd 経由     : {executable.RequiresCmdShell}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"モデル       : {(string.IsNullOrWhiteSpace(invocation.Model) ? AntigravitySettings.DefaultModel : invocation.Model)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"作業ディレクトリ : {invocation.WorkingDirectory}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"セッション ID : {invocation.SessionId}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"会話 ID      : {invocation.ConversationId ?? "(新規)"}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"再調査       : {invocation.Resume}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"ファイル読取 : {(ShouldAllowFileRead(invocation.Tools) ? "作業フォルダ内のみ許可" : "拒否")}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"スキーマ     : {schemaFilePath}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"権限設定     : {settingsFilePath}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"プロンプト長 : {invocation.Prompt.Length} 文字");
        builder.AppendLine();

        TryWrite(invocation.LogFilePath, builder.ToString(), append: false);
    }

    private static void WriteLogBody(string path, ClaudeRunOutput output)
    {
        StringBuilder builder = new();
        builder.AppendLine(CultureInfo.InvariantCulture, $"--- 終了コード: {output.ExitCode} / 所要 {output.Duration.TotalSeconds:0.0} 秒 ---");
        builder.AppendLine("--- 標準出力 ---");
        builder.AppendLine(output.StandardOutput);
        builder.AppendLine("--- 標準エラー ---");
        builder.AppendLine(output.StandardError);

        TryWrite(path, builder.ToString(), append: true);
    }

    private static void AppendLog(string path, string message) =>
        TryWrite(path, message + Environment.NewLine, append: true);

    private static void TryWrite(string path, string content, bool append)
    {
        try
        {
            if (append)
            {
                File.AppendAllText(path, content, LogEncoding);
            }
            else
            {
                File.WriteAllText(path, content, LogEncoding);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record StreamUserEvent(
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("message")] StreamUserMessage Message);

    private sealed record StreamUserMessage(
        [property: JsonPropertyName("content")] string Content);

    private sealed record AntigravitySessionSettings(
        [property: JsonPropertyName("agentMode")] string AgentMode,
        [property: JsonPropertyName("toolPermission")] string ToolPermission,
        [property: JsonPropertyName("allowNonWorkspaceAccess")] bool AllowNonWorkspaceAccess,
        [property: JsonPropertyName("permissions")] AntigravityPermissionRules Permissions);

    private sealed record AntigravityPermissionRules(
        [property: JsonPropertyName("allow")] IReadOnlyList<string> Allow,
        [property: JsonPropertyName("deny")] IReadOnlyList<string> Deny);
}
