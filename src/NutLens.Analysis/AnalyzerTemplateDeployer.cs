using System;
using System.Collections.Generic;
using System.IO;
using NutLens.Core.Analysis;
using NutLens.Core.Diagnostics;
using NutLens.Core.Sessions;

namespace NutLens.Analysis;

/// <summary>
/// analyzer/ をセッションフォルダへ複製する（F-23 / ADR-0014）。
///
/// リンクではなくコピー。数十 KB しかないので費用はなく、
/// リンクだと一時データの削除で原本まで消える事故がありうる。
/// </summary>
public sealed class AnalyzerTemplateDeployer : IAnalyzerTemplateDeployer
{
    public const string DirectoryName = "analyzer";
    public const string ClaudeMarkdownName = "CLAUDE.md";
    public const string GeminiMarkdownName = "GEMINI.md";
    public const string PromptTemplateName = "prompt-template.md";
    public const string SchemaRelativePath = "schema/result.schema.json";
    public const string SkillRelativePath = ".claude/skills/identify-movie/SKILL.md";
    public const string AntigravitySkillRelativePath = ".agents/skills/identify-movie/SKILL.md";

    /// <summary>
    /// 配信先の調査（F-29 / ADR-0040）。<b>必須にしない。</b>
    /// 利用者が編集用の analyzer/ を持っている場合、更新で足されたこの 2 つは入っていない。
    /// 必須にすると<b>本体の解析まで落ちる</b>ので、無ければ配信先の機能だけを無効にする。
    /// </summary>
    public const string AvailabilityPromptName = "availability-prompt.md";
    public const string AvailabilitySchemaRelativePath = "schema/availability.schema.json";

    private readonly IAppDataPaths paths;
    private readonly string installedRoot;

    /// <param name="installedRoot">同梱の analyzer/ がある場所（通常はアプリの実行ファイルの隣）。</param>
    public AnalyzerTemplateDeployer(IAppDataPaths paths, string installedRoot)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(installedRoot);

        this.paths = paths;
        this.installedRoot = installedRoot;
    }

    /// <summary>
    /// 使う原本。利用者の編集用（%LOCALAPPDATA%）があればそちら、無ければ同梱版。
    /// <b>同梱版は自動更新で上書きされる</b>ので、利用者には編集用を使わせる（ADR-0014 決定 2）。
    /// </summary>
    public string ResolveSourceDirectory()
    {
        string userEditable = Path.Combine(this.paths.Root, DirectoryName);
        if (Directory.Exists(userEditable) && File.Exists(Path.Combine(userEditable, ClaudeMarkdownName)))
        {
            return userEditable;
        }

        return Path.Combine(this.installedRoot, DirectoryName);
    }

    public AnalyzerFiles Deploy(SessionLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        string source = this.ResolveSourceDirectory();
        if (!Directory.Exists(source))
        {
            throw new AnalyzerTemplateException(
                $"解析用のテンプレート（analyzer）が見つかりませんでした: {source}");
        }

        VerifyRequiredFiles(source);

        try
        {
            CopyDirectory(source, layout.Root);

            // 利用者が編集用の %LOCALAPPDATA%\NutLens\analyzer\ を使っている場合、
            // 更新で追加された Antigravity 用のルール・スキルが無いことがある（ADR-0043 決定 6）。
            // 無ければ同梱版から補完し、既存カスタマイズを壊さずに Antigravity も動くようにする。
            string bundled = Path.Combine(this.installedRoot, DirectoryName);
            if (!string.Equals(source, bundled, StringComparison.OrdinalIgnoreCase) && Directory.Exists(bundled))
            {
                CopyIfMissing(bundled, layout.Root, GeminiMarkdownName);
                CopyIfMissing(bundled, layout.Root, ToNativePath(AntigravitySkillRelativePath));
            }
        }
        catch (IOException exception)
        {
            throw new AnalyzerTemplateException(
                $"解析用のテンプレートをセッションフォルダへ複製できませんでした: {layout.Root}",
                exception);
        }

        return new AnalyzerFiles(
            Path.Combine(layout.Root, ClaudeMarkdownName),
            Path.Combine(layout.Root, PromptTemplateName),
            Path.Combine(layout.Root, ToNativePath(SchemaRelativePath)),
            SchemaRelativePath,
            Path.Combine(layout.Root, ToNativePath(SkillRelativePath)),
            OptionalPath(layout.Root, AvailabilityPromptName),
            OptionalPath(layout.Root, ToNativePath(AvailabilitySchemaRelativePath)));
    }

    /// <summary>
    /// 配置された後に見て、無ければ <c>null</c>。
    /// <b>例外にしない。</b>必須にできない理由は <see cref="AnalyzerFiles"/> に書いてある。
    /// </summary>
    private static string? OptionalPath(string root, string relative)
    {
        string path = Path.Combine(root, relative);
        return File.Exists(path) ? path : null;
    }

    private static void VerifyRequiredFiles(string source)
    {
        List<string> required =
        [
            ClaudeMarkdownName,
            PromptTemplateName,
            ToNativePath(SchemaRelativePath),
            ToNativePath(SkillRelativePath),
        ];

        foreach (string relative in required)
        {
            string path = Path.Combine(source, relative);
            if (!File.Exists(path))
            {
                throw new AnalyzerTemplateException(
                    $"解析用のテンプレートに必要なファイルがありません: {path}");
            }
        }
    }

    /// <summary>既にあっても上書きする。原本が変われば次の解析から反映される（ADR-0014 決定 3）。</summary>
    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static void CopyIfMissing(string bundledRoot, string destinationRoot, string relativePath)
    {
        string destination = Path.Combine(destinationRoot, relativePath);
        if (File.Exists(destination))
        {
            return;
        }

        string source = Path.Combine(bundledRoot, relativePath);
        if (!File.Exists(source))
        {
            return;
        }

        string? directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Copy(source, destination, overwrite: false);
    }

    private static string ToNativePath(string relative) =>
        relative.Replace('/', Path.DirectorySeparatorChar);
}
