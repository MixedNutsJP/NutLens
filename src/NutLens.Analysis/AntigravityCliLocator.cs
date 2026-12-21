using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using NutLens.Core.Analysis;
using NutLens.Core.Diagnostics;

namespace NutLens.Analysis;

/// <summary>
/// <c>agy</c>（Antigravity CLI）の実行ファイルを探し、<c>--version</c> で動作を確かめる（ADR-0043 / D-05）。
///
/// 環境に依存する値を固定で書かない。初期値は自動で探し、設定で上書きできる。
/// </summary>
public sealed class AntigravityCliLocator : IAntigravityCliLocator
{
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(20);

    public AntigravityExecutable Locate(string? configuredPath)
    {
        List<string> searched = [];

        foreach (string candidate in EnumerateCandidates(configuredPath))
        {
            searched.Add(candidate);

            if (TryVerify(candidate, out AntigravityExecutable? executable))
            {
                return executable;
            }
        }

        throw new AntigravityNotFoundException(
            "agy コマンド（Antigravity CLI）が見つかりませんでした。Antigravity CLI をインストールするか、設定で場所を指定してください。",
            searched);
    }

    /// <summary>探す順。設定 → %LOCALAPPDATA%\agy\bin → PATH（ADR-0043）。</summary>
    private static IEnumerable<string> EnumerateCandidates(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            yield return configuredPath.Trim();
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            yield return Path.Combine(localAppData, "agy", "bin", "agy.exe");
            yield return Path.Combine(localAppData, "agy", "bin", "agy");
        }

        foreach (string onPath in EnumerateFromPath())
        {
            yield return onPath;
        }
    }

    private static IEnumerable<string> EnumerateFromPath()
    {
        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVariable))
        {
            yield break;
        }

        string[] names = ["agy.exe", "agy.cmd", "agy"];

        foreach (string directory in pathVariable.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            foreach (string name in names)
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(directory.Trim(), name);
                }
                catch (ArgumentException)
                {
                    break;
                }

                yield return candidate;
            }
        }
    }

    private static bool TryVerify(string path, out AntigravityExecutable executable)
    {
        executable = null!;

        if (!File.Exists(path))
        {
            return false;
        }

        bool requiresCmd = ClaudeCliLocator.RequiresCmdShell(path);

        ProcessStartInfo info = new()
        {
            FileName = requiresCmd ? "cmd.exe" : path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (requiresCmd)
        {
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(path);
        }

        info.ArgumentList.Add("--version");

        try
        {
            using Process? process = Process.Start(info);
            if (process is null)
            {
                return false;
            }

            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(VersionTimeout))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            if (process.ExitCode != 0)
            {
                return false;
            }

            executable = new AntigravityExecutable(path, requiresCmd, output.Trim());
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
