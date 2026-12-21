using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NutLens.Analysis;
using NutLens.Core.Analysis;
using NutLens.Core.Sessions;
using NutLens.Core.Settings;
using Xunit;

namespace NutLens.Core.Tests;

/// <summary>Antigravity CLI（agy）切り替え対応の単体テスト（ADR-0043）。</summary>
public sealed class AntigravitySettingsTests : IDisposable
{
    private readonly string root;
    private readonly AppDataPaths paths;
    private readonly JsonSettingsStore store;

    public AntigravitySettingsTests()
    {
        this.root = Path.Combine(Path.GetTempPath(), "NutLensTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this.root);
        this.paths = new AppDataPaths(this.root);
        this.store = new JsonSettingsStore(this.paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public void 既定の解析エンジンはClaudeでAntigravityの既定モデルはNeonHigh()
    {
        NutLensSettings settings = this.store.Load();

        Assert.Equal(AnalysisProvider.Claude, settings.AnalysisProvider);
        Assert.Equal(AntigravitySettings.DefaultModel, settings.Antigravity.Model);
        Assert.Equal("gemini-4-neon-high", settings.Antigravity.Model);
        Assert.Equal(300, settings.Antigravity.TimeoutSeconds);
        Assert.Equal(180, settings.Antigravity.AvailabilityTimeoutSeconds);
        Assert.Null(settings.Antigravity.ExecutablePath);
    }

    [Fact]
    public void Antigravity設定を保存して読み戻すと文字列のproviderで往復する()
    {
        NutLensSettings original = new()
        {
            AnalysisProvider = AnalysisProvider.Antigravity,
            Antigravity = new AntigravitySettings
            {
                ExecutablePath = @"C:\tools\agy.exe",
                Model = "gemini-4-neon-xhigh",
                TimeoutSeconds = 420,
                AvailabilityTimeoutSeconds = 240,
            },
        };

        this.store.Save(original);

        string json = File.ReadAllText(this.paths.SettingsFile);
        Assert.Contains("\"Antigravity\"", json, StringComparison.Ordinal);

        NutLensSettings loaded = this.store.Load();
        Assert.Equal(AnalysisProvider.Antigravity, loaded.AnalysisProvider);
        Assert.Equal(original.Antigravity, loaded.Antigravity);
    }

    [Fact]
    public void 範囲外や空欄のAntigravity設定は丸められる()
    {
        File.WriteAllText(
            this.paths.SettingsFile,
            """
            {
              "version": 2,
              "analysisProvider": "Antigravity",
              "antigravity": {
                "executablePath": "   ",
                "model": "   ",
                "timeoutSeconds": 1,
                "availabilityTimeoutSeconds": 99999
              }
            }
            """);

        NutLensSettings loaded = this.store.Load();

        Assert.Equal(AnalysisProvider.Antigravity, loaded.AnalysisProvider);
        Assert.Null(loaded.Antigravity.ExecutablePath);
        Assert.Equal(AntigravitySettings.DefaultModel, loaded.Antigravity.Model);
        Assert.Equal(AntigravitySettings.MinTimeoutSeconds, loaded.Antigravity.TimeoutSeconds);
        Assert.Equal(AntigravitySettings.MaxAvailabilityTimeoutSeconds, loaded.Antigravity.AvailabilityTimeoutSeconds);
    }

    [Fact]
    public void antigravityがnullと書かれていても既定値で読める()
    {
        File.WriteAllText(this.paths.SettingsFile, """{"version":2,"antigravity":null}""");

        NutLensSettings loaded = this.store.Load();

        Assert.NotNull(loaded.Antigravity);
        Assert.Equal(AntigravitySettings.DefaultModel, loaded.Antigravity.Model);
    }
}

public sealed class AntigravityInvocationTests
{
    private static ClaudeInvocation Invocation(
        bool resume = false,
        string? conversationId = null,
        string? tools = null) => new(
            WorkingDirectory: @"C:\work\session",
            Prompt: "プロンプト本文\n2行目 \"引用\" & calc",
            SchemaJson: """{"type":"object"}""",
            SessionId: SessionId.Parse("11111111-2222-3333-4444-555555555555"),
            MaxTurns: 30,
            LogFilePath: @"C:\work\session\agy.log",
            Resume: resume,
            ExecutablePath: null,
            Tools: tools,
            Provider: AnalysisProvider.Antigravity,
            SchemaFilePath: @"C:\work\session\schema\result.schema.json",
            Model: "gemini-4-neon-high",
            Timeout: TimeSpan.FromSeconds(300),
            ConversationId: conversationId,
            SettingsFilePath: @"C:\work\session\agy-settings.json");

    [Fact]
    public void 初回はstream_jsonとモデルとスキーマと権限設定を渡す()
    {
        List<string> arguments = [.. AntigravityCliAnalysisEngine.BuildArguments(
            Invocation(),
            @"C:\work\session\schema\result.schema.json",
            @"C:\work\session\agy-settings.json")];

        Assert.Equal("stream-json", arguments[arguments.IndexOf("--input-format") + 1]);
        Assert.Equal("stream-json", arguments[arguments.IndexOf("--output-format") + 1]);
        Assert.Equal("gemini-4-neon-high", arguments[arguments.IndexOf("--model") + 1]);
        Assert.Equal(@"C:\work\session\schema\result.schema.json", arguments[arguments.IndexOf("--json-schema") + 1]);
        Assert.Equal(@"C:\work\session\agy-settings.json", arguments[arguments.IndexOf("--settings") + 1]);
        Assert.Equal("300s", arguments[arguments.IndexOf("--print-timeout") + 1]);
        Assert.Contains("--disable-slash-commands", arguments);
        Assert.DoesNotContain("--conversation", arguments);
        Assert.DoesNotContain("--dangerously-skip-permissions", arguments);
    }

    [Fact]
    public void 再調査はconversation引数が付く()
    {
        List<string> arguments = [.. AntigravityCliAnalysisEngine.BuildArguments(
            Invocation(resume: true, conversationId: "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            @"C:\work\session\schema\result.schema.json",
            @"C:\work\session\agy-settings.json")];

        Assert.Contains("--conversation", arguments);
        Assert.Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", arguments[arguments.IndexOf("--conversation") + 1]);
    }

    [Fact]
    public void プロンプト本文と危険文字は引数に載らない()
    {
        // ADR-0038 準拠。プロンプトは標準入力の stream-json として渡す。
        List<string> arguments = [.. AntigravityCliAnalysisEngine.BuildArguments(
            Invocation(),
            @"C:\work\session\schema\result.schema.json",
            @"C:\work\session\agy-settings.json")];

        Assert.DoesNotContain(arguments, a => a.Contains("プロンプト本文", StringComparison.Ordinal));
        Assert.DoesNotContain(arguments, a => a.Contains("calc", StringComparison.Ordinal));
        Assert.DoesNotContain(arguments, a => a.Contains('&', StringComparison.Ordinal));
    }

    [Fact]
    public void 標準入力はUTF8で開きstream_jsonの1行JSONを生成する()
    {
        AntigravityExecutable executable = new(@"C:\Users\u\AppData\Local\agy\bin\agy.exe", false, "1.6.1");
        ProcessStartInfo info = AntigravityCliAnalysisEngine.BuildStartInfo(
            executable,
            Invocation(),
            @"C:\work\session\schema\result.schema.json",
            @"C:\work\session\agy-settings.json");

        Assert.True(info.RedirectStandardInput);
        Assert.Equal(Encoding.UTF8.CodePage, info.StandardInputEncoding?.CodePage);

        string line = AntigravityCliAnalysisEngine.BuildInputLine("1行目\n\"引用\" & calc");
        Assert.DoesNotContain('\n', line);

        using JsonDocument parsed = JsonDocument.Parse(line);
        Assert.Equal("user", parsed.RootElement.GetProperty("event").GetString());
        Assert.Equal("1行目\n\"引用\" & calc", parsed.RootElement.GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public void 本体の権限設定は書き込みとコマンド実行とブラウザとMCPを拒否する()
    {
        string json = AntigravityCliAnalysisEngine.BuildSettingsJson(tools: null);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        Assert.Equal(string.Empty, root.GetProperty("agentMode").GetString());
        Assert.Equal("request-review", root.GetProperty("toolPermission").GetString());
        Assert.False(root.GetProperty("allowNonWorkspaceAccess").GetBoolean());

        List<string> allow = ReadArray(root.GetProperty("permissions").GetProperty("allow"));
        List<string> deny = ReadArray(root.GetProperty("permissions").GetProperty("deny"));

        Assert.Contains("read_url(*)", allow);
        Assert.Contains("command(*)", deny);
        Assert.Contains("write_file(*)", deny);
        Assert.Contains("execute_url(*)", deny);
        Assert.Contains("mcp(*)", deny);
        Assert.DoesNotContain("read_file(*)", deny);
    }

    [Fact]
    public void 配信先調査の権限設定はファイル読み取りも拒否する()
    {
        string json = AntigravityCliAnalysisEngine.BuildSettingsJson(AvailabilityService.Tools);
        using JsonDocument doc = JsonDocument.Parse(json);

        List<string> deny = ReadArray(doc.RootElement.GetProperty("permissions").GetProperty("deny"));
        Assert.Contains("read_file(*)", deny);
        Assert.Contains("command(*)", deny);
        Assert.Contains("write_file(*)", deny);
    }

    [Fact]
    public void 疎通確認の権限設定はすべてのツールを拒否する()
    {
        string json = AntigravityCliAnalysisEngine.BuildProbeSettingsJson();
        using JsonDocument doc = JsonDocument.Parse(json);

        List<string> allow = ReadArray(doc.RootElement.GetProperty("permissions").GetProperty("allow"));
        List<string> deny = ReadArray(doc.RootElement.GetProperty("permissions").GetProperty("deny"));

        Assert.Empty(allow);
        Assert.Contains("read_file(*)", deny);
        Assert.Contains("write_file(*)", deny);
        Assert.Contains("command(*)", deny);
        Assert.Contains("read_url(*)", deny);
        Assert.Contains("execute_url(*)", deny);
        Assert.Contains("mcp(*)", deny);
    }

    private static List<string> ReadArray(JsonElement element)
    {
        List<string> items = [];
        foreach (JsonElement item in element.EnumerateArray())
        {
            items.Add(item.GetString() ?? string.Empty);
        }

        return items;
    }
}

public sealed class AntigravityParserAndRoutingTests : IDisposable
{
    private static readonly SessionId Session = SessionId.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string root;

    public AntigravityParserAndRoutingTests()
    {
        this.root = Path.Combine(Path.GetTempPath(), "NutLensTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this.root);
    }

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    [Fact]
    public void Antigravityのstream_jsonからstructured_outputとconversation_idを読む()
    {
        const string Ndjson = """
            {"event":"init","conversation_id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","init":{"model":"gemini-4-neon-high"}}
            {"event":"step_update","step_update":{"step_index":1,"state":"DONE","step_type":"agent_response","text_delta":"調査中"}}
            {"event":"result","result":{"conversation_id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","status":"SUCCESS","response":"調査中\n{\"candidates\":[]}","duration_seconds":12.3,"num_turns":4,"structured_output":{"candidates":[{"title_ja":"インサイド","title_original":"Inside","year":2023,"type":"movie","confidence":0.9,"evidence":["ペントハウス"],"mismatches":[],"sources":["https://example.com"]}],"observed_features":["実写"],"unverified_points":[],"search_queries_used":["inside movie"]}}}
            """;

        AnalysisOutcome outcome = new AnalysisResultParser().Parse(
            Session,
            new ClaudeRunOutput(0, Ndjson, string.Empty, TimeSpan.FromSeconds(12.3)));

        Assert.True(outcome.Succeeded);
        Assert.Equal("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", outcome.RunInfo.ConversationId);
        Assert.Equal(4, outcome.RunInfo.Turns);
        Assert.Null(outcome.RunInfo.CostUsd);
        Assert.Equal("インサイド", Assert.Single(outcome.Result!.Candidates).TitleJa);
    }

    [Fact]
    public void Antigravityのstructured_outputが無いときはresponse末尾JSONから読む()
    {
        const string Ndjson = """
            {"event":"init","conversation_id":"conv-1"}
            {"event":"result","result":{"conversation_id":"conv-1","status":"SUCCESS","response":"前置きテキスト\n{\"candidates\":[{\"title_ja\":\"予備結果\",\"type\":\"movie\",\"confidence\":0.7,\"evidence\":[],\"mismatches\":[],\"sources\":[]}],\"observed_features\":[],\"unverified_points\":[],\"search_queries_used\":[]}\n","num_turns":2}}
            """;

        AnalysisOutcome outcome = new AnalysisResultParser().Parse(
            Session,
            new ClaudeRunOutput(0, Ndjson, string.Empty, TimeSpan.FromSeconds(3)));

        Assert.True(outcome.Succeeded);
        Assert.Equal("予備結果", Assert.Single(outcome.Result!.Candidates).TitleJa);
    }

    [Fact]
    public void AntigravityのstatusがERRORなら失敗しエラー文言と生出力を残す()
    {
        const string Ndjson = """
            {"event":"result","result":{"conversation_id":"","status":"ERROR","response":"","error":"invalid model selection","num_turns":0}}
            """;

        AnalysisOutcome outcome = new AnalysisResultParser().Parse(
            Session,
            new ClaudeRunOutput(1, Ndjson, string.Empty, TimeSpan.FromSeconds(1)));

        Assert.False(outcome.Succeeded);
        Assert.Contains("invalid model selection", outcome.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal(Ndjson, outcome.RawOutput);
    }

    [Fact]
    public void 配信先パーサーもAntigravityのstream_jsonを読める()
    {
        const string Ndjson = """
            {"event":"init","conversation_id":"conv-2"}
            {"event":"result","result":{"conversation_id":"conv-2","status":"SUCCESS","structured_output":{"services":[{"name":"U-NEXT","kind":"subscription","confirmation":"verified","url":"https://video.unext.jp/title/x"}],"notes":["Netflix は未確認"]}}}
            """;

        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse(
            "JP",
            new ClaudeRunOutput(0, Ndjson, string.Empty, TimeSpan.FromSeconds(5)));

        Assert.True(outcome.Succeeded);
        StreamingService service = Assert.Single(outcome.Result!.Services);
        Assert.Equal("U-NEXT", service.Name);
        Assert.Equal(AvailabilityConfirmation.Verified, service.Confirmation);
    }

    [Fact]
    public async Task RoutingAnalysisEngineはProviderに応じて振り分ける()
    {
        RecordingEngine claude = new("claude");
        RecordingEngine antigravity = new("antigravity");
        RoutingAnalysisEngine router = new(claude, antigravity);

        ClaudeInvocation baseInvocation = new(
            this.root,
            "prompt",
            "{}",
            Session,
            10,
            Path.Combine(this.root, "log.txt"),
            false,
            null);

        ClaudeRunOutput claudeOut = await router.RunAsync(
            baseInvocation with { Provider = AnalysisProvider.Claude },
            TestContext.Current.CancellationToken);
        ClaudeRunOutput agyOut = await router.RunAsync(
            baseInvocation with { Provider = AnalysisProvider.Antigravity },
            TestContext.Current.CancellationToken);

        Assert.Equal("claude", claudeOut.StandardOutput);
        Assert.Equal("antigravity", agyOut.StandardOutput);
        Assert.Equal(1, claude.CallCount);
        Assert.Equal(1, antigravity.CallCount);
    }

    [Fact]
    public void 編集用analyzerにGEMINIが無くても同梱版から補完される()
    {
        string userRoot = Path.Combine(this.root, "appdata");
        string installedRoot = Path.Combine(this.root, "installed");
        AppDataPaths paths = new(userRoot);
        SessionLayout layout = new FileSystemSessionWorkspace(paths).Create(Session);

        // 編集用 analyzer には Claude 用ファイルだけ置く（更新前の利用者環境を再現）。
        WriteFile(Path.Combine(userRoot, "analyzer", "CLAUDE.md"), "user claude");
        WriteFile(Path.Combine(userRoot, "analyzer", "prompt-template.md"), "user template");
        WriteFile(Path.Combine(userRoot, "analyzer", "schema", "result.schema.json"), "{}");
        WriteFile(Path.Combine(userRoot, "analyzer", ".claude", "skills", "identify-movie", "SKILL.md"), "user skill");

        // 同梱版には Antigravity 用ファイルもある。
        WriteFile(Path.Combine(installedRoot, "analyzer", "GEMINI.md"), "bundled gemini");
        WriteFile(Path.Combine(installedRoot, "analyzer", ".agents", "skills", "identify-movie", "SKILL.md"), "bundled agy skill");

        AnalyzerTemplateDeployer deployer = new(paths, installedRoot);
        deployer.Deploy(layout);

        Assert.Equal("user claude", File.ReadAllText(Path.Combine(layout.Root, "CLAUDE.md")));
        Assert.Equal("bundled gemini", File.ReadAllText(Path.Combine(layout.Root, "GEMINI.md")));
        Assert.Equal(
            "bundled agy skill",
            File.ReadAllText(Path.Combine(layout.Root, ".agents", "skills", "identify-movie", "SKILL.md")));
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private sealed class RecordingEngine(string marker) : IAnalysisEngine
    {
        public int CallCount { get; private set; }

        public Task<ClaudeRunOutput> RunAsync(ClaudeInvocation invocation, CancellationToken cancellationToken)
        {
            this.CallCount++;
            return Task.FromResult(new ClaudeRunOutput(0, marker, string.Empty, TimeSpan.Zero));
        }
    }
}
