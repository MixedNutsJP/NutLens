using System;
using System.Threading;
using System.Threading.Tasks;

namespace NutLens.Core.Analysis;

/// <summary>
/// 配信先を調べる（F-29 / ADR-0040）。
///
/// <para>
/// プロンプトを作り、<see cref="IAnalysisEngine"/> で <c>claude -p --resume</c> を回し、
/// 結果を読む。<b>本体の解析（<see cref="AnalysisService"/>）とは別の呼び出し。</b>
/// </para>
/// </summary>
public sealed class AvailabilityService : IAvailabilityService
{
    /// <summary>
    /// 配信先を調べるのに使わせるツール（ADR-0040 決定 8）。
    /// <b>本体の <c>Read,WebSearch,WebFetch</c> から <c>Read</c> を外している。</b>
    /// 配信先を調べるのにファイルの読み取りは要らない。
    /// </summary>
    public const string Tools = "WebSearch,WebFetch";

    /// <summary>プロンプトに差し込む、セッションフォルダから見たスキーマの位置。</summary>
    public const string SchemaRelativePath = "schema/availability.schema.json";

    private readonly IAnalysisEngine engine;
    private readonly AvailabilityResultParser parser;

    public AvailabilityService(IAnalysisEngine engine, AvailabilityResultParser parser)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(parser);

        this.engine = engine;
        this.parser = parser;
    }

    public async Task<AvailabilityOutcome> LookUpAsync(
        AvailabilityRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        ClaudeInvocation invocation = BuildInvocation(request);

        ClaudeRunOutput output = await this.engine
            .RunAsync(invocation, cancellationToken)
            .ConfigureAwait(false);

        return this.parser.Parse(request.Region, output);
    }

    /// <summary>
    /// 起動の指示を組み立てる。<b>テストと CaptureProbe から見えるように public。</b>
    /// 「再開で走るか」「ツールが絞れているか」は、実際に組み立てたものを見ないと確かめられない。
    /// </summary>
    public static ClaudeInvocation BuildInvocation(AvailabilityRequest request)
    {
        AvailabilityPromptComposer composer = new(request.PromptTemplate);
        string prompt = composer.Compose(
            request.Title,
            request.Year,
            request.Region,
            SchemaRelativePath);

        return new ClaudeInvocation(
            request.WorkingDirectory,
            prompt,
            request.SchemaJson,
            request.SessionId,
            request.MaxTurns,
            request.LogFilePath,

            // **必ず再開。** 本体の解析で作品を特定した経緯を引き継ぐ（ADR-0007 / ADR-0043）。
            // 新しいセッションにすると、何を特定したのかを渡し直すことになる。
            Resume: true,

            // 利用者が実行ファイルの場所を設定していればそれを使う（D-05）。
            // ここを null で固定すると、本体の解析と別の実行ファイルを探しに行く。
            ExecutablePath: request.ExecutablePath,
            Tools: Tools,
            Provider: request.Provider,
            SchemaFilePath: request.SchemaFilePath,
            Model: request.Model,
            Timeout: request.Timeout,
            ConversationId: request.ConversationId,
            SettingsFilePath: request.SettingsFilePath);
    }
}
