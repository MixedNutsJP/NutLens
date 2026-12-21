using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NutLens.Core.Analysis;
using NutLens.Core.Diagnostics;
using NutLens.Core.Distribution;
using NutLens.Core.Settings;

namespace NutLens.Analysis;

/// <summary>
/// <c>agy</c>（Antigravity CLI）がログイン済みで動くかを 1 回だけ確かめる（ADR-0029 / ADR-0043）。
///
/// <b>これを呼ぶと利用者の利用枠を使う。</b>
/// 起動のたびに自動で走らせない。押されたときだけ呼ぶこと。
/// </summary>
public sealed class AntigravityUsabilityProbe : IAntigravityProbe
{
    internal const string Prompt = "ok";

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly IAntigravityCliLocator locator;

    public AntigravityUsabilityProbe(IAntigravityCliLocator locator)
    {
        ArgumentNullException.ThrowIfNull(locator);
        this.locator = locator;
    }

    public async Task<ClaudeProbeResult> ProbeAsync(
        string? configuredPath,
        string? model,
        CancellationToken cancellationToken)
    {
        AntigravityExecutable executable;
        try
        {
            executable = this.locator.Locate(configuredPath);
        }
        catch (AntigravityNotFoundException)
        {
            return new ClaudeProbeResult(false, "agy コマンド（Antigravity CLI）が見つかりません。");
        }

        string effectiveModel = string.IsNullOrWhiteSpace(model)
            ? AntigravitySettings.DefaultModel
            : model.Trim();

        string tempDirectory = Path.Combine(Path.GetTempPath(), "NutLensAgyProbe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string settingsPath = Path.Combine(tempDirectory, "agy-probe-settings.json");

        try
        {
            File.WriteAllText(settingsPath, AntigravityCliAnalysisEngine.BuildProbeSettingsJson(), Utf8NoBom);

            using CancellationTokenSource timeout = new(Timeout);
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            return await RunAsync(executable, tempDirectory, settingsPath, effectiveModel, linked.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ClaudeProbeResult(false, "応答がありませんでした（90 秒で打ち切りました）。");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
            or InvalidOperationException
            or IOException)
        {
            return new ClaudeProbeResult(false, exception.Message);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    internal static ProcessStartInfo BuildStartInfo(
        AntigravityExecutable executable,
        string workingDirectory,
        string settingsPath,
        string model)
    {
        ProcessStartInfo info = new()
        {
            FileName = executable.RequiresCmdShell ? "cmd.exe" : executable.Path,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (executable.RequiresCmdShell)
        {
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(executable.Path);
        }

        info.ArgumentList.Add("--input-format");
        info.ArgumentList.Add("stream-json");
        info.ArgumentList.Add("--output-format");
        info.ArgumentList.Add("stream-json");
        info.ArgumentList.Add("--model");
        info.ArgumentList.Add(model);
        info.ArgumentList.Add("--settings");
        info.ArgumentList.Add(settingsPath);
        info.ArgumentList.Add("--disable-slash-commands");
        info.ArgumentList.Add("--print-timeout");
        info.ArgumentList.Add("90s");

        return info;
    }

    private static async Task<ClaudeProbeResult> RunAsync(
        AntigravityExecutable executable,
        string workingDirectory,
        string settingsPath,
        string model,
        CancellationToken cancellationToken)
    {
        using Process process = new() { StartInfo = BuildStartInfo(executable, workingDirectory, settingsPath, model) };
        process.Start();

        Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);

        try
        {
            string line = AntigravityCliAnalysisEngine.BuildInputLine(Prompt) + "\n";
            await process.StandardInput.WriteAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        finally
        {
            process.StandardInput.Close();
        }

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        string error = await standardError.ConfigureAwait(false);
        string output = await standardOutput.ConfigureAwait(false);

        if (process.ExitCode == 0 && output.Contains("\"SUCCESS\"", StringComparison.OrdinalIgnoreCase))
        {
            return new ClaudeProbeResult(true, "Antigravity CLI（agy）が動きました。");
        }

        string detailSource = !string.IsNullOrWhiteSpace(error) ? error : output;
        string detail = detailSource.Length > 200 ? detailSource[..200] + "…" : detailSource.Trim();
        return new ClaudeProbeResult(
            false,
            string.IsNullOrWhiteSpace(detail)
                ? $"agy が終了コード {process.ExitCode} で終わりました。"
                : detail);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
