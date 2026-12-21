using System;
using System.Text.Json;

namespace NutLens.Core.Analysis;

/// <summary>
/// Claude Code の単一 JSON 出力と、Antigravity CLI の NDJSON（<c>stream-json</c>）出力から
/// 最終的な結果封筒（envelope）を取り出す共通ヘルパ（ADR-0012 / ADR-0043）。
/// </summary>
internal sealed class CliOutputEnvelope : IDisposable
{
    private readonly JsonDocument? document;

    private CliOutputEnvelope(
        JsonDocument? document,
        JsonElement root,
        string? conversationId,
        string? parseError)
    {
        this.document = document;
        this.Root = root;
        this.ConversationId = conversationId;
        this.ParseError = parseError;
    }

    public bool Parsed => this.document is not null;

    public JsonElement Root { get; }

    /// <summary><c>result.conversation_id</c> または <c>init.conversation_id</c> / <c>session_id</c>。</summary>
    public string? ConversationId { get; }

    public string? ParseError { get; }

    public void Dispose() => this.document?.Dispose();

    /// <summary>
    /// 標準出力を解釈して最終封筒を返す。
    /// 単一 JSON を先に試し、複数行なら NDJSON の <c>event == "result"</c> を拾う。
    /// </summary>
    public static CliOutputEnvelope Parse(string raw, string invalidJsonPrefix)
    {
        // 1. まず単一 JSON として試す（Claude Code の既定形式、および 1 行だけの stream-json）。
        try
        {
            JsonDocument single = JsonDocument.Parse(raw);
            JsonElement root = single.RootElement;

            if (TryUnwrapStreamResult(root, out JsonElement unwrapped))
            {
                return new CliOutputEnvelope(
                    single,
                    unwrapped,
                    ReadConversationId(unwrapped) ?? ReadConversationId(root),
                    parseError: null);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                return new CliOutputEnvelope(
                    single,
                    root,
                    ReadConversationId(root),
                    parseError: null);
            }

            single.Dispose();
            return new CliOutputEnvelope(null, default, null, $"{invalidJsonPrefix}: ルート要素がオブジェクトではありません。");
        }
        catch (JsonException firstException)
        {
            // 2. 複数行の NDJSON（Antigravity CLI の --output-format stream-json）として読む。
            return ParseNdjson(raw, invalidJsonPrefix, firstException);
        }
    }

    private static CliOutputEnvelope ParseNdjson(
        string raw,
        string invalidJsonPrefix,
        JsonException singleLineError)
    {
        JsonDocument? lastResultDocument = null;
        JsonElement lastResultElement = default;
        string? initConversationId = null;
        int parsedLines = 0;

        string[] lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || !line.StartsWith('{'))
            {
                continue;
            }

            JsonDocument? lineDocument = null;
            try
            {
                lineDocument = JsonDocument.Parse(line);
                JsonElement root = lineDocument.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    lineDocument.Dispose();
                    continue;
                }

                parsedLines++;

                if (root.TryGetProperty("event", out JsonElement eventElement)
                    && eventElement.ValueKind == JsonValueKind.String)
                {
                    string? eventName = eventElement.GetString();

                    if (string.Equals(eventName, "init", StringComparison.Ordinal))
                    {
                        initConversationId ??= ReadConversationId(root);
                        lineDocument.Dispose();
                        continue;
                    }

                    if (string.Equals(eventName, "result", StringComparison.Ordinal)
                        && root.TryGetProperty("result", out JsonElement resultObject)
                        && resultObject.ValueKind == JsonValueKind.Object)
                    {
                        lastResultDocument?.Dispose();
                        lastResultDocument = lineDocument;
                        lastResultElement = resultObject;
                        lineDocument = null;
                        continue;
                    }
                }

                lineDocument.Dispose();
            }
            catch (JsonException)
            {
                lineDocument?.Dispose();
            }
        }

        if (lastResultDocument is not null)
        {
            string? conversationId = ReadConversationId(lastResultElement) ?? initConversationId;
            return new CliOutputEnvelope(lastResultDocument, lastResultElement, conversationId, parseError: null);
        }

        string message = parsedLines > 0
            ? "解析エンジンの出力に最終結果（result イベント）が含まれていませんでした。"
            : $"{invalidJsonPrefix}: {singleLineError.Message}";

        return new CliOutputEnvelope(null, default, initConversationId, message);
    }

    /// <summary>Claude / Antigravity 共通の失敗判定。</summary>
    public static string? DetectFailure(JsonElement root, int exitCode, string maxTurnsMessage)
    {
        string? errorText = ReadNonEmptyString(root, "error");

        if (exitCode != 0)
        {
            return errorText is not null
                ? $"解析エンジンが異常終了しました（終了コード {exitCode}）: {errorText}"
                : $"解析エンジンが異常終了しました（終了コード {exitCode}）。";
        }

        // Claude Code 形式
        if (root.TryGetProperty("is_error", out JsonElement isError)
            && isError.ValueKind == JsonValueKind.True)
        {
            return errorText is not null
                ? $"Claude Code がエラーを返しました: {errorText}"
                : "Claude Code がエラーを返しました。";
        }

        if (root.TryGetProperty("subtype", out JsonElement subtype)
            && subtype.ValueKind == JsonValueKind.String
            && !string.Equals(subtype.GetString(), "success", StringComparison.Ordinal))
        {
            string value = subtype.GetString() ?? string.Empty;
            return string.Equals(value, "error_max_turns", StringComparison.Ordinal)
                ? maxTurnsMessage
                : $"Claude Code が success 以外で終了しました（subtype: {value}）。";
        }

        // Antigravity CLI 形式
        if (root.TryGetProperty("status", out JsonElement status)
            && status.ValueKind == JsonValueKind.String
            && !string.Equals(status.GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            string value = status.GetString() ?? string.Empty;
            return errorText is not null
                ? $"Antigravity CLI が異常終了しました（status: {value}）: {errorText}"
                : $"Antigravity CLI が SUCCESS 以外で終了しました（status: {value}）。";
        }

        if (errorText is not null)
        {
            return $"Antigravity CLI がエラーを返しました: {errorText}";
        }

        return null;
    }

    /// <summary>
    /// 構造化結果の候補を優先順で試す。
    /// 第一：<c>structured_output</c>（オブジェクト）、予備：<c>result</c>（文字列）および <c>response</c>（文字列）。
    /// </summary>
    public static bool TryExtractPayload<T>(
        JsonElement root,
        TryDeserializePayload<T> tryDeserialize,
        string missingMessage,
        out T? result,
        out string? error)
        where T : class
    {
        string? firstError = null;

        // 第一：structured_output（オブジェクトのまま入っている）
        if (root.TryGetProperty("structured_output", out JsonElement structured)
            && structured.ValueKind == JsonValueKind.Object)
        {
            if (tryDeserialize(structured.GetRawText(), out result, out firstError))
            {
                error = null;
                return true;
            }
        }

        // 予備 1：result（Claude Code の JSON 文字列）
        if (TryExtractFromStringProperty(root, "result", tryDeserialize, out result, out string? resultError))
        {
            error = null;
            return true;
        }

        firstError ??= resultError;

        // 予備 2：response（Antigravity CLI のテキスト応答）
        if (TryExtractFromStringProperty(root, "response", tryDeserialize, out result, out string? responseError))
        {
            error = null;
            return true;
        }

        firstError ??= responseError;

        result = null;
        error = firstError ?? missingMessage;
        return false;
    }

    public delegate bool TryDeserializePayload<T>(string json, out T? result, out string? error)
        where T : class;

    private static bool TryExtractFromStringProperty<T>(
        JsonElement root,
        string propertyName,
        TryDeserializePayload<T> tryDeserialize,
        out T? result,
        out string? error)
        where T : class
    {
        if (root.TryGetProperty(propertyName, out JsonElement textElement)
            && textElement.ValueKind == JsonValueKind.String)
        {
            string? text = textElement.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (tryDeserialize(text, out result, out error))
                {
                    return true;
                }

                // Antigravity の response は中間テキストと末尾 JSON が連結されることがある（実測）。
                // 全体が読めなかった場合のみ、末尾の JSON オブジェクトを試す。
                if (TrySliceTrailingJsonObject(text, out string sliced)
                    && tryDeserialize(sliced, out result, out _))
                {
                    error = null;
                    return true;
                }

                return false;
            }
        }

        result = null;
        error = null;
        return false;
    }

    private static bool TrySliceTrailingJsonObject(string text, out string json)
    {
        int end = text.LastIndexOf('}');
        if (end < 0)
        {
            json = string.Empty;
            return false;
        }

        // 末尾の '}' に対応する最初の '{' を後ろから探すのではなく、各 '{' から試すと入れ子でも取れる。
        int start = text.IndexOf('{');
        while (start >= 0 && start < end)
        {
            string candidate = text[start..(end + 1)];
            try
            {
                using JsonDocument parsed = JsonDocument.Parse(candidate);
                if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                {
                    json = candidate;
                    return true;
                }
            }
            catch (JsonException)
            {
            }

            start = text.IndexOf('{', start + 1);
        }

        json = string.Empty;
        return false;
    }

    private static bool TryUnwrapStreamResult(JsonElement root, out JsonElement unwrapped)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("event", out JsonElement eventElement)
            && eventElement.ValueKind == JsonValueKind.String
            && string.Equals(eventElement.GetString(), "result", StringComparison.Ordinal)
            && root.TryGetProperty("result", out JsonElement resultObject)
            && resultObject.ValueKind == JsonValueKind.Object)
        {
            unwrapped = resultObject;
            return true;
        }

        unwrapped = default;
        return false;
    }

    private static string? ReadConversationId(JsonElement element) =>
        ReadNonEmptyString(element, "conversation_id")
        ?? ReadNonEmptyString(element, "session_id");

    private static string? ReadNonEmptyString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out JsonElement prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            string? value = prop.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
