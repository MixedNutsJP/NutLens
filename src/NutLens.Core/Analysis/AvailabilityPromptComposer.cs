using System;
using System.Globalization;
using System.Text;

namespace NutLens.Core.Analysis;

/// <summary>
/// 配信先を調べるプロンプトを作る（F-29 / ADR-0040）。
///
/// <para>
/// <see cref="PromptComposer"/> と同じ流儀。条件分岐もループも持たない単純置換。
/// </para>
/// </summary>
public sealed class AvailabilityPromptComposer
{
    public const string TitlePlaceholder = "{{title}}";
    public const string YearPlaceholder = "{{year}}";
    public const string RegionPlaceholder = "{{region}}";
    public const string SchemaPlaceholder = "{{schema}}";

    public const string NoYear = "（公開年は特定できていません）";

    private readonly string template;

    public AvailabilityPromptComposer(string template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        this.template = template;
    }

    /// <param name="schemaRelativePath">
    /// セッションフォルダから見た相対パス。<b>中身ではなくパスを差し込む</b>
    /// （本体のプロンプトと同じ。実体は <c>--json-schema</c> で渡す）。
    /// </param>
    public string Compose(string title, int? year, string region, string schemaRelativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaRelativePath);

        // 未知のプレースホルダは触らない。打ち間違いが黙って消えると気づけない。
        StringBuilder builder = new(this.template);
        builder.Replace(TitlePlaceholder, title.Trim());
        builder.Replace(YearPlaceholder, FormatYear(year));
        builder.Replace(RegionPlaceholder, region);
        builder.Replace(SchemaPlaceholder, schemaRelativePath);

        return builder.ToString();
    }

    /// <summary>
    /// 年が無ければ「特定できていません」と書く。
    /// <b>空文字にしない。</b>空にすると、相手には行が抜けた理由が分からない。
    /// </summary>
    private static string FormatYear(int? year) =>
        year is int value
            ? string.Format(CultureInfo.InvariantCulture, "公開年: {0}", value)
            : NoYear;
}
