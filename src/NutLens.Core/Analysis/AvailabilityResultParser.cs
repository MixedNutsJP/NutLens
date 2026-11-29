using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NutLens.Core.Analysis;

/// <summary>
/// 配信先の調査結果を読む（F-29 / ADR-0040）。
///
/// <para>
/// 読み方は <see cref="AnalysisResultParser"/> と同じ（ADR-0012）。
/// <c>structured_output</c> を第一に、<c>result</c> を予備にする。
/// </para>
/// </summary>
public sealed class AvailabilityResultParser
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public AvailabilityOutcome Parse(string region, ClaudeRunOutput output)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        ArgumentNullException.ThrowIfNull(output);

        string raw = output.StandardOutput ?? string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return AvailabilityOutcome.Failed(
                output.ExitCode == 0
                    ? "Claude Code が何も出力しませんでした。"
                    : $"Claude Code が異常終了しました（終了コード {output.ExitCode}）。",
                raw);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (JsonException exception)
        {
            return AvailabilityOutcome.Failed(
                $"配信先の調査結果を JSON として読めませんでした: {exception.Message}",
                raw);
        }

        using (document)
        {
            JsonElement root = document.RootElement;

            string? failure = DetectFailure(root, output.ExitCode);
            if (failure is not null)
            {
                return AvailabilityOutcome.Failed(failure, raw);
            }

            if (!TryReadResult(root, region, out AvailabilityResult? result, out string? readError))
            {
                return AvailabilityOutcome.Failed(readError!, raw);
            }

            return AvailabilityOutcome.Ok(result!, raw);
        }
    }

    private static string? DetectFailure(JsonElement root, int exitCode)
    {
        if (exitCode != 0)
        {
            return $"Claude Code が異常終了しました（終了コード {exitCode}）。";
        }

        if (root.TryGetProperty("is_error", out JsonElement isError)
            && isError.ValueKind == JsonValueKind.True)
        {
            return "Claude Code がエラーを返しました。";
        }

        if (root.TryGetProperty("subtype", out JsonElement subtype)
            && subtype.ValueKind == JsonValueKind.String
            && !string.Equals(subtype.GetString(), "success", StringComparison.Ordinal))
        {
            string value = subtype.GetString() ?? string.Empty;
            return string.Equals(value, "error_max_turns", StringComparison.Ordinal)
                ? "配信先の調査が最大ターン数に達して打ち切られました。設定でターン数を増やしてください。"
                : $"Claude Code が success 以外で終了しました（subtype: {value}）。";
        }

        return null;
    }

    private static bool TryReadResult(
        JsonElement root,
        string region,
        out AvailabilityResult? result,
        out string? error)
    {
        string? firstError = null;

        if (root.TryGetProperty("structured_output", out JsonElement structured)
            && structured.ValueKind == JsonValueKind.Object
            && TryDeserialize(structured.GetRawText(), region, out result, out firstError))
        {
            error = null;
            return true;
        }

        if (root.TryGetProperty("result", out JsonElement resultText)
            && resultText.ValueKind == JsonValueKind.String)
        {
            string? text = resultText.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (TryDeserialize(text, region, out result, out string? secondError))
                {
                    error = null;
                    return true;
                }

                firstError ??= secondError;
            }
        }

        result = null;
        error = firstError ?? "出力に配信先の調査結果が入っていませんでした。";
        return false;
    }

    private static bool TryDeserialize(
        string json,
        string region,
        out AvailabilityResult? result,
        out string? error)
    {
        try
        {
            AvailabilityDto? dto = JsonSerializer.Deserialize<AvailabilityDto>(json, SerializerOptions);
            if (dto is null)
            {
                result = null;
                error = "配信先の調査結果が空でした。";
                return false;
            }

            result = dto.ToDomain(region);
            error = null;
            return true;
        }
        catch (JsonException exception)
        {
            result = null;
            error = $"配信先の調査結果の形式が想定と違いました: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    /// 視聴の形。<b>知らない語は <see cref="StreamingKind.Unknown"/> へ。</b>
    /// 勝手に「見放題」などへ寄せると、利用者が課金の形を誤解する。
    /// </summary>
    internal static StreamingKind ParseKind(string? value) => value switch
    {
        "subscription" => StreamingKind.Subscription,
        "rental" => StreamingKind.Rental,
        "purchase" => StreamingKind.Purchase,
        "free_ads" => StreamingKind.FreeWithAds,
        _ => StreamingKind.Unknown,
    };

    /// <summary>
    /// 確認の度合い。<b>知らない語は <see cref="AvailabilityConfirmation.Reported"/> へ。</b>
    /// 読み取れない値を「確認済み」に寄せると、確かめていないものを確かめたように見せる。
    /// </summary>
    internal static AvailabilityConfirmation ParseConfirmation(string? value) =>
        string.Equals(value, "verified", StringComparison.Ordinal)
            ? AvailabilityConfirmation.Verified
            : AvailabilityConfirmation.Reported;

    private sealed record AvailabilityDto
    {
        [JsonPropertyName("services")]
        public List<ServiceDto>? Services { get; init; }

        [JsonPropertyName("notes")]
        public List<string>? Notes { get; init; }

        public AvailabilityResult ToDomain(string region)
        {
            List<StreamingService> services = [];
            foreach (ServiceDto service in this.Services ?? [])
            {
                // 名前が無い項目は捨てる。画面に空行が並ぶより、無いほうがよい。
                if (string.IsNullOrWhiteSpace(service.Name))
                {
                    continue;
                }

                services.Add(new StreamingService(
                    service.Name.Trim(),
                    ParseKind(service.Kind),
                    ParseConfirmation(service.Confirmation),
                    string.IsNullOrWhiteSpace(service.Url) ? null : service.Url.Trim()));
            }

            List<string> notes = [];
            foreach (string note in this.Notes ?? [])
            {
                if (!string.IsNullOrWhiteSpace(note))
                {
                    notes.Add(note.Trim());
                }
            }

            return new AvailabilityResult(services, notes, region);
        }
    }

    private sealed record ServiceDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("kind")]
        public string? Kind { get; init; }

        [JsonPropertyName("confirmation")]
        public string? Confirmation { get; init; }

        [JsonPropertyName("url")]
        public string? Url { get; init; }
    }
}
