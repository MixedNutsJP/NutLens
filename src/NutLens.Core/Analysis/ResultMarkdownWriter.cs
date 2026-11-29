using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NutLens.Core.Analysis;

/// <summary>
/// 解析結果を Markdown にする（F-26「Markdown でも保存する」）。
///
/// 画面に出すものと同じ内容を、画面の都合抜きで並べる。純ロジックなので Core に置く。
/// </summary>
public sealed class ResultMarkdownWriter
{
    /// <param name="availability">
    /// 調べた候補の配信先（F-29 / ADR-0040）。<b>調べていない候補は入っていない。</b>
    /// 渡さなければ配信先の節を書かない。
    /// </param>
    public string Write(
        AnalysisOutcome outcome,
        string? sourceUrl,
        DateTimeOffset timestamp,
        IReadOnlyList<CandidateAvailability>? availability = null)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        StringBuilder builder = new();
        builder.AppendLine("# NutLens 解析結果");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 日時: {timestamp:yyyy-MM-dd HH:mm:ss zzz}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- セッション ID: `{outcome.RunInfo.SessionId}`");

        if (!string.IsNullOrWhiteSpace(sourceUrl))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- 動画の URL: {sourceUrl}");
        }

        builder.AppendLine(CultureInfo.InvariantCulture,
            $"- ターン数: {outcome.RunInfo.Turns} / 所要: {outcome.RunInfo.Duration.TotalSeconds:0} 秒");

        if (outcome.RunInfo.CostUsd is decimal cost)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- 費用: ${cost:0.0000}");
        }

        builder.AppendLine();

        if (!outcome.Succeeded || outcome.Result is null)
        {
            builder.AppendLine("## 解析に失敗しました");
            builder.AppendLine();
            builder.AppendLine(outcome.ErrorMessage ?? "（理由は記録されていません）");
            builder.AppendLine();
            builder.AppendLine("### Claude Code の生の出力");
            builder.AppendLine();
            builder.AppendLine("```");
            builder.AppendLine(outcome.RawOutput);
            builder.AppendLine("```");
            return builder.ToString();
        }

        AnalysisResult result = outcome.Result;

        builder.AppendLine("## 候補");
        builder.AppendLine();

        if (result.Candidates.Count == 0)
        {
            builder.AppendLine("候補は立ちませんでした。");
            builder.AppendLine();
        }
        else
        {
            for (int i = 0; i < result.Candidates.Count; i++)
            {
                AppendCandidate(builder, i + 1, result.Candidates[i]);
                AppendAvailability(builder, i + 1, availability);
            }
        }

        AppendList(builder, "観察された特徴", result.ObservedFeatures);
        AppendList(builder, "確認できなかった点", result.UnverifiedPoints);
        AppendList(builder, "使われた検索語", result.SearchQueriesUsed);

        return builder.ToString();
    }

    /// <summary>
    /// 配信先（F-29 / ADR-0040）。
    ///
    /// <para>
    /// <b>調べていない候補には何も書かない。</b>空の節を出すと
    /// 「調べたが無かった」と読めてしまう。
    /// </para>
    /// </summary>
    private static void AppendAvailability(
        StringBuilder builder,
        int ordinal,
        IReadOnlyList<CandidateAvailability>? availability)
    {
        if (availability is null)
        {
            return;
        }

        CandidateAvailability? found = null;
        foreach (CandidateAvailability entry in availability)
        {
            if (entry.CandidateOrdinal == ordinal)
            {
                found = entry;
                break;
            }
        }

        if (found is null)
        {
            return;
        }

        builder.AppendLine(CultureInfo.InvariantCulture, $"#### 配信先（{found.AsOf} 時点で確認）");
        builder.AppendLine();

        if (found.Result.Services.Count == 0)
        {
            // **「配信なし」と書かない**（ADR-0040 決定 4）。
            builder.AppendLine("配信しているサービスを確認できませんでした。配信されていないとは限りません。");
            builder.AppendLine();
        }
        else
        {
            foreach (StreamingService service in found.Result.Services)
            {
                string mark = service.Confirmation == AvailabilityConfirmation.Verified
                    ? "確認済み"
                    : "未確認（記載のみ）";

                builder.Append(CultureInfo.InvariantCulture,
                    $"- **{service.Name}** — {DescribeKind(service.Kind)} / {mark}");

                if (service.SafeUrl is string url)
                {
                    builder.Append(CultureInfo.InvariantCulture, $" — {url}");
                }

                builder.AppendLine();
            }

            builder.AppendLine();
        }

        AppendList(builder, "補足", found.Result.Notes, level: 5);

        builder.AppendLine("配信状況と価格は変わります。視聴の前にサービス側で確認してください。");
        builder.AppendLine();
    }

    private static string DescribeKind(StreamingKind kind) => kind switch
    {
        StreamingKind.Subscription => "見放題",
        StreamingKind.Rental => "レンタル",
        StreamingKind.Purchase => "購入",
        StreamingKind.FreeWithAds => "広告つき無料",
        _ => "種別不明",
    };

    private static void AppendCandidate(StringBuilder builder, int ordinal, MovieCandidate candidate)
    {
        builder.Append(CultureInfo.InvariantCulture, $"### {ordinal}. {candidate.DisplayTitle}");

        if (!string.IsNullOrWhiteSpace(candidate.TitleOriginal)
            && !string.Equals(candidate.TitleOriginal, candidate.DisplayTitle, StringComparison.Ordinal))
        {
            builder.Append(CultureInfo.InvariantCulture, $"（{candidate.TitleOriginal}）");
        }

        builder.AppendLine();
        builder.AppendLine();

        builder.AppendLine(CultureInfo.InvariantCulture,
            $"- 種別: {candidate.Type} / 公開年: {(candidate.Year is int year ? year.ToString(CultureInfo.InvariantCulture) : "不明")}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 確信度: {candidate.Confidence:0.00}");
        builder.AppendLine();

        AppendList(builder, "根拠", candidate.Evidence, level: 4);
        AppendList(builder, "合わなかった点", candidate.Mismatches, level: 4);
        AppendList(builder, "参考 URL", candidate.Sources, level: 4);
    }

    private static void AppendList(
        StringBuilder builder,
        string heading,
        IReadOnlyList<string> items,
        int level = 2)
    {
        if (items.Count == 0)
        {
            return;
        }

        builder.AppendLine(CultureInfo.InvariantCulture, $"{new string('#', level)} {heading}");
        builder.AppendLine();

        foreach (string item in items)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"- {item}");
        }

        builder.AppendLine();
    }
}
