using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using NutLens.Core.Sessions;

namespace NutLens.Core.Analysis;

/// <summary>
/// <c>claude -p --output-format json</c> および <c>agy --output-format stream-json</c> の
/// 標準出力を読む（ADR-0012 / ADR-0043）。
///
/// 結果は <c>structured_output</c>（オブジェクト）を第一に、
/// <c>result</c> / <c>response</c>（文字列）を予備にする。
/// 片方しか見ない実装は、そのフィールドが将来の版で消えたときに全面的に止まる。
/// </summary>
public sealed class AnalysisResultParser : IAnalysisResultParser
{
    private const string MaxTurnsMessage =
        "解析が最大ターン数に達して打ち切られました。設定でターン数を増やすか、フレーム枚数を減らしてください。";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public AnalysisOutcome Parse(SessionId sessionId, ClaudeRunOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);

        string raw = output.StandardOutput ?? string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return Failure(
                sessionId,
                output,
                raw,
                output.ExitCode == 0
                    ? "解析エンジンが何も出力しませんでした。"
                    : $"解析エンジンが異常終了しました（終了コード {output.ExitCode}）。");
        }

        using CliOutputEnvelope envelope = CliOutputEnvelope.Parse(
            raw,
            "解析エンジンの出力を JSON として読めませんでした");

        if (!envelope.Parsed)
        {
            return Failure(
                sessionId,
                output,
                raw,
                envelope.ParseError ?? "解析エンジンの出力を JSON として読めませんでした。");
        }

        JsonElement root = envelope.Root;
        AnalysisRunInfo runInfo = ReadRunInfo(sessionId, root, envelope.ConversationId, output.Duration);

        string? failure = CliOutputEnvelope.DetectFailure(root, output.ExitCode, MaxTurnsMessage);
        if (failure is not null)
        {
            return new AnalysisOutcome(false, null, runInfo, raw, failure);
        }

        if (!CliOutputEnvelope.TryExtractPayload<AnalysisResult>(
            root,
            TryDeserialize,
            "解析エンジンの出力に解析結果が入っていませんでした。",
            out AnalysisResult? result,
            out string? readError))
        {
            return new AnalysisOutcome(false, null, runInfo, raw, readError);
        }

        return new AnalysisOutcome(true, result, runInfo, raw, null);
    }

    private static bool TryDeserialize(string json, out AnalysisResult? result, out string? error)
    {
        try
        {
            AnalysisResultDto? dto = JsonSerializer.Deserialize<AnalysisResultDto>(json, SerializerOptions);
            if (dto is null)
            {
                result = null;
                error = "解析結果が空でした。";
                return false;
            }

            result = dto.ToDomain();
            error = null;
            return true;
        }
        catch (JsonException exception)
        {
            result = null;
            error = $"解析結果の形式が想定と違いました: {exception.Message}";
            return false;
        }
    }

    private static AnalysisRunInfo ReadRunInfo(
        SessionId sessionId,
        JsonElement root,
        string? conversationId,
        TimeSpan duration)
    {
        // 出力側の session_id を正とする（ADR-0007 決定 2）。
        SessionId reported = sessionId;
        if (root.TryGetProperty("session_id", out JsonElement sessionElement)
            && sessionElement.ValueKind == JsonValueKind.String
            && SessionId.TryParse(sessionElement.GetString(), out SessionId parsed))
        {
            reported = parsed;
        }

        int turns = root.TryGetProperty("num_turns", out JsonElement turnsElement)
            && turnsElement.TryGetInt32(out int turnsValue)
                ? turnsValue
                : 0;

        decimal? cost = root.TryGetProperty("total_cost_usd", out JsonElement costElement)
            && costElement.TryGetDecimal(out decimal costValue)
                ? costValue
                : null;

        string? stopReason = root.TryGetProperty("stop_reason", out JsonElement stopElement)
            && stopElement.ValueKind == JsonValueKind.String
                ? stopElement.GetString()
                : root.TryGetProperty("status", out JsonElement statusElement)
                    && statusElement.ValueKind == JsonValueKind.String
                        ? statusElement.GetString()
                        : null;

        int denials = root.TryGetProperty("permission_denials", out JsonElement denialsElement)
            && denialsElement.ValueKind == JsonValueKind.Array
                ? denialsElement.GetArrayLength()
                : 0;

        return new AnalysisRunInfo(reported, turns, cost, stopReason, denials, duration, conversationId);
    }

    private static AnalysisOutcome Failure(
        SessionId sessionId,
        ClaudeRunOutput output,
        string raw,
        string message) =>
        new(
            false,
            null,
            new AnalysisRunInfo(sessionId, 0, null, null, 0, output.Duration),
            raw,
            message);

    /// <summary>
    /// 逆直列化の受け皿。スキーマに無いフィールドが来ても落ちないよう、すべて省略可にしている。
    /// <c>object</c> や <c>dynamic</c> では受けない（ADR-0010）。
    /// </summary>
    private sealed record AnalysisResultDto
    {
        [JsonPropertyName("candidates")]
        public List<CandidateDto>? Candidates { get; init; }

        [JsonPropertyName("observed_features")]
        public List<string>? ObservedFeatures { get; init; }

        [JsonPropertyName("unverified_points")]
        public List<string>? UnverifiedPoints { get; init; }

        [JsonPropertyName("search_queries_used")]
        public List<string>? SearchQueriesUsed { get; init; }

        public AnalysisResult ToDomain() => new(
            ToCandidates(this.Candidates),
            this.ObservedFeatures ?? [],
            this.UnverifiedPoints ?? [],
            this.SearchQueriesUsed ?? []);

        private static IReadOnlyList<MovieCandidate> ToCandidates(List<CandidateDto>? candidates)
        {
            if (candidates is null || candidates.Count == 0)
            {
                return [];
            }

            List<MovieCandidate> result = new(candidates.Count);
            foreach (CandidateDto candidate in candidates)
            {
                result.Add(candidate.ToDomain());
            }

            return result;
        }
    }

    private sealed record CandidateDto
    {
        [JsonPropertyName("title_ja")]
        public string? TitleJa { get; init; }

        [JsonPropertyName("title_original")]
        public string? TitleOriginal { get; init; }

        [JsonPropertyName("year")]
        public int? Year { get; init; }

        [JsonPropertyName("type")]
        public string? Type { get; init; }

        [JsonPropertyName("confidence")]
        public double? Confidence { get; init; }

        [JsonPropertyName("evidence")]
        public List<string>? Evidence { get; init; }

        [JsonPropertyName("mismatches")]
        public List<string>? Mismatches { get; init; }

        [JsonPropertyName("sources")]
        public List<string>? Sources { get; init; }

        public MovieCandidate ToDomain() => new(
            this.TitleJa,
            this.TitleOriginal,
            this.Year,
            string.IsNullOrWhiteSpace(this.Type) ? "unknown" : this.Type,
            Math.Clamp(this.Confidence ?? 0.0, 0.0, 1.0),
            this.Evidence ?? [],
            this.Mismatches ?? [],
            this.Sources ?? []);
    }
}
