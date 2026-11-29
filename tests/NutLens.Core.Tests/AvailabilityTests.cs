using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NutLens.Core.Analysis;
using NutLens.Core.Sessions;
using NutLens.Core.Settings;
using Xunit;

namespace NutLens.Core.Tests;

/// <summary>配信先の調査（F-29 / ADR-0040）。</summary>
public sealed class RegionResolverTests
{
    [Fact]
    public void 設定にあればそれを使う()
    {
        Assert.Equal("US", RegionResolver.Resolve("US"));
    }

    [Theory]

    // 設定ファイルは利用者が手で書き換えられる。前後の空白と小文字が来る。
    [InlineData(" jp ", "JP")]
    [InlineData("us", "US")]
    [InlineData("Gb", "GB")]
    public void 前後の空白を落として大文字に揃える(string configured, string expected)
    {
        Assert.Equal(expected, RegionResolver.Resolve(configured));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 設定が空なら_OS_の地域を使う(string? configured)
    {
        // OS の地域はこの PC の設定に依存するので、値そのものは固定しない。
        // **2 文字が返ること**と、例外が出ないことを確かめる。
        string resolved = RegionResolver.Resolve(configured);

        Assert.Equal(2, resolved.Length);
        Assert.Equal(resolved.ToUpperInvariant(), resolved);
    }

    [Fact]
    public void 既定値は日本()
    {
        // OS の地域も読めなかったときの最後の砦。
        Assert.Equal("JP", RegionResolver.Fallback);
    }
}

public sealed class AvailabilitySettingsTests
{
    [Fact]
    public void 既定のターン数は本体と別に持つ()
    {
        // ADR-0040 決定 7。共有すると片方を増やしたときに両方の費用が増える。
        AvailabilitySettings availability = new();
        ClaudeSettings claude = new();

        Assert.Equal(10, availability.MaxTurns);
        Assert.Equal(30, claude.MaxTurns);
    }

    [Fact]
    public void 既定の地域は空_OS_に委ねる()
    {
        // 日本固定にしない（ADR-0040 決定 6）。
        Assert.Null(new AvailabilitySettings().Region);
    }

    [Theory]
    [InlineData(0, AvailabilitySettings.MinMaxTurns)]
    [InlineData(-5, AvailabilitySettings.MinMaxTurns)]
    [InlineData(9999, AvailabilitySettings.MaxMaxTurns)]
    public void 範囲外のターン数は丸める(int given, int expected)
    {
        Assert.Equal(expected, (new AvailabilitySettings { MaxTurns = given }).Normalize().MaxTurns);
    }

    [Fact]
    public void 空白だけの地域は何も入っていない扱いにする()
    {
        Assert.Null((new AvailabilitySettings { Region = "   " }).Normalize().Region);
    }

    [Fact]
    public void 設定が_null_でも落ちない()
    {
        // 利用者が "availability": null と書いた場合。
        NutLensSettings settings = (new NutLensSettings { Availability = null! }).Normalize();

        Assert.NotNull(settings.Availability);
        Assert.Equal(10, settings.Availability.MaxTurns);
    }
}

public sealed class AvailabilityPromptComposerTests
{
    private const string Template =
        "作品: {{title}}\n{{year}}\n地域: {{region}}\nスキーマ: {{schema}}\n";

    [Fact]
    public void 題名と地域とスキーマが置換される()
    {
        AvailabilityPromptComposer composer = new(Template);

        string prompt = composer.Compose("ドリーム", 2016, "JP", "schema/availability.schema.json");

        Assert.Contains("作品: ドリーム", prompt, StringComparison.Ordinal);
        Assert.Contains("公開年: 2016", prompt, StringComparison.Ordinal);
        Assert.Contains("地域: JP", prompt, StringComparison.Ordinal);
        Assert.Contains("スキーマ: schema/availability.schema.json", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void 年が無ければ特定できていないと書く()
    {
        // 空文字にしない。空にすると、相手には行が抜けた理由が分からない。
        string prompt = new AvailabilityPromptComposer(Template)
            .Compose("謎の短編", null, "JP", "schema/availability.schema.json");

        Assert.Contains(AvailabilityPromptComposer.NoYear, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("公開年:", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void 未知のプレースホルダは残す()
    {
        // 打ち間違いが黙って消えると、生成されたプロンプトを見ても気づけない。
        string prompt = new AvailabilityPromptComposer("{{title}} と {{typo}}")
            .Compose("A", null, "JP", "s.json");

        Assert.Contains("{{typo}}", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void 題名が空なら受け付けない()
    {
        AvailabilityPromptComposer composer = new(Template);

        Assert.Throws<ArgumentException>(() => composer.Compose("  ", 2016, "JP", "s.json"));
    }
}

public sealed class AvailabilityResultParserTests
{
    private static ClaudeRunOutput Output(string standardOutput, int exitCode = 0) =>
        new(exitCode, standardOutput, string.Empty, TimeSpan.FromSeconds(3));

    private static string Envelope(string structured) =>
        $$"""{"is_error":false,"subtype":"success","structured_output":{{structured}}}""";

    [Fact]
    public void structured_output_から読める()
    {
        string json = Envelope("""
            {"services":[
              {"name":"U-NEXT","kind":"subscription","confirmation":"verified","url":"https://video.unext.jp/title/x"},
              {"name":"Hulu","kind":"rental","confirmation":"reported"}
            ],"notes":["Netflix は確認できていない"]}
            """);

        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse("JP", Output(json));

        Assert.True(outcome.Succeeded);
        Assert.Equal("JP", outcome.Result!.Region);
        Assert.Equal(2, outcome.Result.Services.Count);

        StreamingService unext = outcome.Result.Services[0];
        Assert.Equal("U-NEXT", unext.Name);
        Assert.Equal(StreamingKind.Subscription, unext.Kind);
        Assert.Equal(AvailabilityConfirmation.Verified, unext.Confirmation);
        Assert.Equal("https://video.unext.jp/title/x", unext.SafeUrl);

        Assert.Equal(AvailabilityConfirmation.Reported, outcome.Result.Services[1].Confirmation);
        Assert.Null(outcome.Result.Services[1].SafeUrl);
        Assert.Single(outcome.Result.Notes);
    }

    [Fact]
    public void structured_output_が無ければ_result_から読める()
    {
        string json = """
            {"is_error":false,"subtype":"success",
             "result":"{\"services\":[{\"name\":\"Netflix\",\"kind\":\"subscription\",\"confirmation\":\"verified\"}],\"notes\":[]}"}
            """;

        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse("JP", Output(json));

        Assert.True(outcome.Succeeded);
        Assert.Equal("Netflix", outcome.Result!.Services[0].Name);
    }

    [Theory]
    [InlineData("subscription", StreamingKind.Subscription)]
    [InlineData("rental", StreamingKind.Rental)]
    [InlineData("purchase", StreamingKind.Purchase)]
    [InlineData("free_ads", StreamingKind.FreeWithAds)]
    [InlineData("unknown", StreamingKind.Unknown)]

    // 知らない語を勝手に「見放題」へ寄せない。課金の形を誤解させる。
    [InlineData("SUBSCRIPTION", StreamingKind.Unknown)]
    [InlineData("見放題", StreamingKind.Unknown)]
    [InlineData("", StreamingKind.Unknown)]
    [InlineData(null, StreamingKind.Unknown)]
    public void 知らない視聴形態は_Unknown_に倒す(string? given, StreamingKind expected)
    {
        Assert.Equal(expected, AvailabilityResultParser.ParseKind(given));
    }

    [Theory]
    [InlineData("verified", AvailabilityConfirmation.Verified)]
    [InlineData("reported", AvailabilityConfirmation.Reported)]

    // **読み取れない値を「確認済み」へ寄せない。**
    // 確かめていないものを確かめたように見せるのが、この機能で一番まずい壊れ方。
    [InlineData("VERIFIED", AvailabilityConfirmation.Reported)]
    [InlineData("確認済み", AvailabilityConfirmation.Reported)]
    [InlineData("", AvailabilityConfirmation.Reported)]
    [InlineData(null, AvailabilityConfirmation.Reported)]
    public void 知らない確認度合いは_Reported_に倒す(string? given, AvailabilityConfirmation expected)
    {
        Assert.Equal(expected, AvailabilityResultParser.ParseConfirmation(given));
    }

    [Fact]
    public void 見つからなくても成功扱い()
    {
        // 「配信されていない」とは言わない。見つからなかっただけ（ADR-0040 決定 4）。
        AvailabilityOutcome outcome = new AvailabilityResultParser()
            .Parse("JP", Output(Envelope("""{"services":[],"notes":["どのサービスでも確認できなかった"]}""")));

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.Result!.HasServices);
        Assert.Single(outcome.Result.Notes);
    }

    [Fact]
    public void 名前の無い項目は捨てる()
    {
        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse(
            "JP",
            Output(Envelope("""{"services":[{"name":"  ","kind":"rental","confirmation":"verified"}],"notes":[]}""")));

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Result!.Services);
    }

    [Fact]
    public void 空白だけのメモは落とす()
    {
        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse(
            "JP",
            Output(Envelope("""{"services":[],"notes":["  ","本物のメモ"]}""")));

        Assert.Equal(["本物のメモ"], outcome.Result!.Notes);
    }

    [Fact]
    public void 壊れた_JSON_で失敗し生の出力が残る()
    {
        const string Broken = "{これは JSON ではない";

        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse("JP", Output(Broken));

        Assert.False(outcome.Succeeded);
        Assert.Null(outcome.Result);
        Assert.Equal(Broken, outcome.RawOutput);
        Assert.NotNull(outcome.ErrorMessage);
    }

    [Fact]
    public void 何も出力されなければ失敗()
    {
        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse("JP", Output(string.Empty));

        Assert.False(outcome.Succeeded);
    }

    [Fact]
    public void 終了コードが_0_以外なら失敗()
    {
        AvailabilityOutcome outcome = new AvailabilityResultParser()
            .Parse("JP", Output(Envelope("""{"services":[],"notes":[]}"""), exitCode: 1));

        Assert.False(outcome.Succeeded);
        Assert.Contains("終了コード 1", outcome.ErrorMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public void 打ち切りはターン数を増やす案内にする()
    {
        AvailabilityOutcome outcome = new AvailabilityResultParser().Parse(
            "JP",
            Output("""{"is_error":false,"subtype":"error_max_turns"}"""));

        Assert.False(outcome.Succeeded);
        Assert.Contains("ターン数", outcome.ErrorMessage!, StringComparison.Ordinal);
    }

    [Theory]

    // モデルが書いた文字列をそのまま既定のアプリへ渡さない。
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.com/x")]
    [InlineData("not a url")]
    public void http_以外のスキームは画面に出さない(string url)
    {
        StreamingService service = new("X", StreamingKind.Unknown, AvailabilityConfirmation.Reported, url);

        Assert.Null(service.SafeUrl);
    }
}

public sealed class AvailabilityServiceTests
{
    private const string Template = "作品: {{title}}\n{{year}}\n地域: {{region}}\n{{schema}}\n";

    private static AvailabilityRequest Request(string? executablePath = null) => new(
        SessionId.Parse("11111111-2222-3333-4444-555555555555"),
        @"C:\work\session",
        "ドリーム",
        2016,
        "JP",
        """{"type":"object"}""",
        Template,
        MaxTurns: 10,
        LogFilePath: @"C:\work\session\claude.log",
        ExecutablePath: executablePath);

    [Fact]
    public void 必ず再開として起動する()
    {
        // 本体の解析で作品を特定した経緯を引き継ぐ（ADR-0007 / ADR-0040 決定 1）。
        ClaudeInvocation invocation = AvailabilityService.BuildInvocation(Request());

        Assert.True(invocation.Resume);
        Assert.Equal("11111111-2222-3333-4444-555555555555", invocation.SessionId.ToString());
    }

    [Fact]
    public void ファイルの読み取りを許可しない()
    {
        // ADR-0040 決定 8。配信先を調べるのに Read は要らない。
        ClaudeInvocation invocation = AvailabilityService.BuildInvocation(Request());

        Assert.Equal("WebSearch,WebFetch", invocation.Tools);
        Assert.DoesNotContain("Read", invocation.Tools!, StringComparison.Ordinal);
    }

    [Fact]
    public void 本体とは別のターン数を使う()
    {
        Assert.Equal(10, AvailabilityService.BuildInvocation(Request()).MaxTurns);
    }

    [Fact]
    public void 利用者が設定した_claude_の場所を使う()
    {
        // null で固定すると、本体の解析と別の claude を探しに行く。
        ClaudeInvocation invocation = AvailabilityService.BuildInvocation(Request(@"D:\bin\claude.exe"));

        Assert.Equal(@"D:\bin\claude.exe", invocation.ExecutablePath);
    }

    [Fact]
    public void プロンプトに題名と地域が入る()
    {
        ClaudeInvocation invocation = AvailabilityService.BuildInvocation(Request());

        Assert.Contains("ドリーム", invocation.Prompt, StringComparison.Ordinal);
        Assert.Contains("JP", invocation.Prompt, StringComparison.Ordinal);
        Assert.Contains(AvailabilityService.SchemaRelativePath, invocation.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 偽のエンジンで通しが動く()
    {
        FakeEngine engine = new("""
            {"is_error":false,"subtype":"success",
             "structured_output":{"services":[{"name":"U-NEXT","kind":"subscription","confirmation":"verified"}],"notes":[]}}
            """);

        AvailabilityService service = new(engine, new AvailabilityResultParser());

        AvailabilityOutcome outcome = await service.LookUpAsync(
            Request(),
            TestContext.Current.CancellationToken);

        Assert.True(outcome.Succeeded);
        Assert.Equal("U-NEXT", outcome.Result!.Services[0].Name);
        Assert.Equal("JP", outcome.Result.Region);
        Assert.True(engine.LastInvocation!.Resume);
    }

    private sealed class FakeEngine(string standardOutput) : IAnalysisEngine
    {
        public ClaudeInvocation? LastInvocation { get; private set; }

        public Task<ClaudeRunOutput> RunAsync(
            ClaudeInvocation invocation,
            CancellationToken cancellationToken)
        {
            this.LastInvocation = invocation;
            return Task.FromResult(new ClaudeRunOutput(0, standardOutput, string.Empty, TimeSpan.Zero));
        }
    }
}

public sealed class AvailabilityMarkdownTests
{
    private static AnalysisOutcome Outcome() => new(
        true,
        new AnalysisResult(
            [new MovieCandidate("ドリーム", "Hidden Figures", 2016, "movie", 0.85, [], [], [])],
            [],
            [],
            []),
        new AnalysisRunInfo(
            SessionId.Parse("11111111-2222-3333-4444-555555555555"),
            2,
            0.13m,
            "end_turn",
            0,
            TimeSpan.FromSeconds(7)),
        "{}",
        null);

    private static string Write(IReadOnlyList<CandidateAvailability>? availability) =>
        new ResultMarkdownWriter().Write(
            Outcome(),
            sourceUrl: null,
            timestamp: new DateTimeOffset(2026, 11, 29, 14, 32, 0, TimeSpan.FromHours(9)),
            availability: availability);

    [Fact]
    public void 調べていなければ配信先の節を書かない()
    {
        // 空の節を出すと「調べたが無かった」と読める。
        Assert.DoesNotContain("配信先", Write(null), StringComparison.Ordinal);
        Assert.DoesNotContain("配信先", Write([]), StringComparison.Ordinal);
    }

    [Fact]
    public void 確認の度合いと時点を書く()
    {
        AvailabilityResult result = new(
            [
                new StreamingService("U-NEXT", StreamingKind.Subscription, AvailabilityConfirmation.Verified, "https://video.unext.jp/x"),
                new StreamingService("Hulu", StreamingKind.Rental, AvailabilityConfirmation.Reported, null),
            ],
            ["Netflix は確認できていない"],
            "JP");

        string markdown = Write([new CandidateAvailability(1, result, "2026-11-29 14:32")]);

        Assert.Contains("配信先（2026-11-29 14:32 時点で確認）", markdown, StringComparison.Ordinal);
        Assert.Contains("**U-NEXT** — 見放題 / 確認済み — https://video.unext.jp/x", markdown, StringComparison.Ordinal);
        Assert.Contains("**Hulu** — レンタル / 未確認（記載のみ）", markdown, StringComparison.Ordinal);
        Assert.Contains("Netflix は確認できていない", markdown, StringComparison.Ordinal);
        Assert.Contains("配信状況と価格は変わります", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void 見つからなくても配信なしと書かない()
    {
        string markdown = Write([
            new CandidateAvailability(1, new AvailabilityResult([], [], "JP"), "2026-11-29 14:32"),
        ]);

        Assert.Contains("確認できませんでした", markdown, StringComparison.Ordinal);
        Assert.Contains("配信されていないとは限りません", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("配信なし", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void 別の候補の結果は混ぜない()
    {
        // 候補 2 を調べた結果を、候補 1 の下に出してはいけない。
        string markdown = Write([
            new CandidateAvailability(2, new AvailabilityResult(
                [new StreamingService("Netflix", StreamingKind.Subscription, AvailabilityConfirmation.Verified, null)],
                [],
                "JP"), "2026-11-29 14:32"),
        ]);

        Assert.DoesNotContain("Netflix", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void http_以外の_URL_は書かない()
    {
        AvailabilityResult result = new(
            [new StreamingService("X", StreamingKind.Unknown, AvailabilityConfirmation.Reported, "file:///C:/x.exe")],
            [],
            "JP");

        string markdown = Write([new CandidateAvailability(1, result, "2026-11-29 14:32")]);

        Assert.DoesNotContain("file:", markdown, StringComparison.Ordinal);
    }
}
