using System;
using System.Globalization;

namespace NutLens.Core.Analysis;

/// <summary>
/// 配信先を調べる地域を決める（ADR-0040 決定 6）。
///
/// <para>
/// U-NEXT や Hulu は日本のサービスで、<b>地域が違えば答えが変わる。</b>
/// 公開しているアプリなので<b>日本に固定しない。</b>
/// 日本以外の利用者に、その人の国では契約できないサービスを並べても役に立たない。
/// </para>
/// <para>
/// <see cref="RegionInfo"/> は <c>net10.0</c> で使えるので、
/// <b>ここを <c>NutLens.Core</c> に置ける＝テストで固められる。</b>
/// </para>
/// </summary>
public static class RegionResolver
{
    /// <summary>OS の地域も読めなかったときの最後の砦。</summary>
    public const string Fallback = "JP";

    /// <summary>
    /// 設定が空なら OS の地域、入っていればその値。
    /// </summary>
    /// <param name="configured">設定 <c>Availability.Region</c> の値。</param>
    public static string Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Canonicalize(configured);
        }

        return Canonicalize(CurrentRegionOrNull()) is { Length: > 0 } detected
            ? detected
            : Fallback;
    }

    /// <summary>
    /// 大文字に揃え、前後の空白を落とす。
    /// <b>設定ファイルは利用者が手で書き換えられる</b>ので、<c>" jp "</c> のような値が来る。
    /// </summary>
    private static string Canonicalize(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().ToUpperInvariant();

    private static string? CurrentRegionOrNull()
    {
        try
        {
            return RegionInfo.CurrentRegion.TwoLetterISORegionName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // 地域が設定されていない環境（コンテナなど）。既定値へ落とす。
            return null;
        }
    }
}
