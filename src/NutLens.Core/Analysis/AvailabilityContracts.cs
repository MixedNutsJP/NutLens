using System;
using System.Collections.Generic;

namespace NutLens.Core.Analysis;

/// <summary>視聴の形（<c>availability.schema.json</c> の <c>kind</c> と 1 対 1）。</summary>
public enum StreamingKind
{
    /// <summary>分からない。<b>推測で埋めない</b>ための値。</summary>
    Unknown = 0,

    /// <summary>定額見放題。</summary>
    Subscription,

    /// <summary>レンタル（期間制）。</summary>
    Rental,

    /// <summary>購入（買い切り）。</summary>
    Purchase,

    /// <summary>広告つき無料。</summary>
    FreeWithAds,
}

/// <summary>
/// 確認の度合い（ADR-0040 決定 4）。
///
/// <para>
/// <b>「配信されていない」を表す値を作らない。</b>
/// 調べて見つからなかったことは、配信されていないことを意味しない。
/// 配信状況は月単位で変わるので、断定できる立場に無い。
/// </para>
/// </summary>
public enum AvailabilityConfirmation
{
    /// <summary>
    /// 検索結果やまとめ記事に載っていただけ。<b>サービス側のページでは確認できていない。</b>
    /// <b>既定値をこちらにする。</b>読み取れない値を「確認済み」へ寄せない。
    /// </summary>
    Reported = 0,

    /// <summary>そのサービスの配信ページを開いて、その作品が載っていることを確認した。</summary>
    Verified,
}

/// <summary>配信サービス 1 件。</summary>
public sealed record StreamingService(
    string Name,
    StreamingKind Kind,
    AvailabilityConfirmation Confirmation,
    string? Url)
{
    /// <summary>
    /// 画面に出す URL。<b>http / https 以外は返さない。</b>
    /// モデルが書いた文字列をそのまま既定のアプリへ渡さないため。
    /// </summary>
    public string? SafeUrl =>
        Uri.TryCreate(this.Url, UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;
}

/// <summary>配信先の調査結果（F-29）。</summary>
public sealed record AvailabilityResult(
    IReadOnlyList<StreamingService> Services,
    IReadOnlyList<string> Notes,
    string Region)
{
    public bool HasServices => this.Services.Count > 0;
}

/// <summary>調査の成否（本体の解析と同じ形。生の出力を捨てない）。</summary>
public sealed record AvailabilityOutcome(
    bool Succeeded,
    AvailabilityResult? Result,
    string? ErrorMessage,
    string RawOutput)
{
    public static AvailabilityOutcome Ok(AvailabilityResult result, string raw) =>
        new(true, result, null, raw);

    public static AvailabilityOutcome Failed(string message, string raw) =>
        new(false, null, message, raw);
}

/// <summary>
/// 候補 1 件について調べた結果と、<b>アプリが記録した「確認した時点」</b>
/// （ADR-0040 決定 5）。Markdown に書き出すときに使う。
/// </summary>
public sealed record CandidateAvailability(
    int CandidateOrdinal,
    AvailabilityResult Result,
    string AsOf);

/// <summary>調べる対象（どの候補か）。</summary>
public sealed record AvailabilityRequest(
    Sessions.SessionId SessionId,
    string WorkingDirectory,
    string Title,
    int? Year,
    string Region,
    string SchemaJson,
    string PromptTemplate,
    int MaxTurns,
    string LogFilePath,
    string? ExecutablePath,
    Settings.AnalysisProvider Provider = Settings.AnalysisProvider.Claude,
    string? SchemaFilePath = null,
    string? Model = null,
    TimeSpan? Timeout = null,
    string? ConversationId = null,
    string? SettingsFilePath = null);

/// <summary>
/// 配信先を調べる役（F-29 / ADR-0040）。
///
/// <para>
/// <b>本体の解析とは別の呼び出し。</b>結果画面のボタンで、候補ごとに呼ばれる。
/// 混ぜると本体のターン数を食い合い、特定そのものが打ち切られて失敗する。
/// </para>
/// </summary>
public interface IAvailabilityService
{
    /// <summary>
    /// 1 件の候補について調べる。
    /// <b><c>--resume</c> で同じセッションを続ける</b>ので、題名を渡し直さなくても通じる
    /// （渡すのは念のため）。
    /// </summary>
    System.Threading.Tasks.Task<AvailabilityOutcome> LookUpAsync(
        AvailabilityRequest request,
        System.Threading.CancellationToken cancellationToken);
}
