using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NutLens.App.Mvvm;
using NutLens.App.Resources;
using NutLens.Core.Diagnostics;
using NutLens.Core.Distribution;
using NutLens.Core.Input;
using NutLens.Core.Sessions;
using NutLens.Core.Settings;

namespace NutLens.App.ViewModels;

/// <summary>設定画面・初回セットアップ画面で選ぶ解析エンジンの 1 項目（ADR-0043）。</summary>
public sealed record AnalysisProviderChoice(AnalysisProvider Provider, string Label)
{
    public static IReadOnlyList<AnalysisProviderChoice> CreateAll() =>
    [
        new(AnalysisProvider.Claude, Strings.AnalysisProviderClaude),
        new(AnalysisProvider.Antigravity, Strings.AnalysisProviderAntigravity),
    ];
}

/// <summary>
/// 設定画面（詳細設計 06 §6）。
///
/// <b>「保存」で明示的に保存する。</b>閉じるボタンでは保存しない。
/// 例外は「値の編集」ではなく「操作」であるもの
/// （API キーの設定・削除、Web Detection の有効化、履歴の削除）。
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly ISettingsStore store;
    private readonly IHotkeyService hotkeys;
    private readonly IUserNotifier notifier;
    private readonly IConfirmation confirmation;
    private readonly IUpdateService updates;

    // --- 更新（ADR-0041） ---
    private bool updateCheckOnStartup;
    private string? updateStatus;
    private string? availableVersion;
    private int downloadPercent;
    private bool downloading;

    private double intervalSeconds;
    private double durationSeconds;
    private int duplicateThreshold;
    private int maxFrames;
    private int longEdgePixels;
    private int jpegQuality;
    private bool captureCursor;
    private bool recordAudio;

    private AnalysisProvider analysisProvider;
    private AnalysisProviderChoice selectedProviderChoice;
    private string? claudePath;
    private int maxTurns;
    private string? antigravityPath;
    private string antigravityModel = AntigravitySettings.DefaultModel;
    private int antigravityTimeoutSeconds = AntigravitySettings.DefaultTimeoutSeconds;
    private int antigravityAvailabilityTimeoutSeconds = AntigravitySettings.DefaultAvailabilityTimeoutSeconds;
    private string? availabilityRegion;
    private int availabilityMaxTurns;
    private bool whisperEnabled;
    private string? whisperModelPath;
    private bool ocrEnabled;
    private string? ocrLanguage;

    private string dataRootPath = string.Empty;
    private string dataRootSummary = string.Empty;
    private bool hotkeyEnabled;
    private string hotkeyGesture = HotkeyGesture.DefaultText;
    private bool keepTemporaryData;

    public SettingsViewModel(
        ISettingsStore store,
        IHotkeyService hotkeys,
        IUserNotifier notifier,
        IConfirmation confirmation,
        IUpdateService updates,
        WebDetectionViewModel webDetection,
        HistoryViewModel history)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(hotkeys);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(confirmation);
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(webDetection);
        ArgumentNullException.ThrowIfNull(history);

        this.store = store;
        this.hotkeys = hotkeys;
        this.notifier = notifier;
        this.confirmation = confirmation;
        this.updates = updates;
        this.WebDetection = webDetection;
        this.History = history;
        this.AnalysisProviders = AnalysisProviderChoice.CreateAll();
        this.selectedProviderChoice = this.AnalysisProviders[0];
        this.AntigravityModelSuggestions = AntigravitySettings.SuggestedModels;

        this.SaveCommand = new RelayCommand(this.Save);
        this.ChangeDataRootCommand = new RelayCommand(this.ChangeDataRoot);
        this.CheckForUpdatesCommand = new AsyncRelayCommand(this.CheckForUpdatesAsync);
        this.ApplyUpdateCommand = new AsyncRelayCommand(
            this.ApplyUpdateAsync,
            () => this.AvailableVersion is not null);

        this.Load();
        this.RefreshDataRoot();
    }

    /// <summary>
    /// 保存先を選ばせる役。<b>設定画面がフォルダ選択の窓を直に開かないため</b>の窓口
    /// （ADR-0002 決定 4：ViewModel は抽象だけを受け取る）。
    /// </summary>
    public IFolderPicker? FolderPicker { get; init; }

    /// <summary>「場所の指定」を探すフォルダ。合成ルートが渡す（ADR-0033 決定 2）。</summary>
    public string BootstrapDirectory { get; init; } = string.Empty;

    /// <summary>段階 3' で作ったもの。メイン画面からここへ移した（ADR-0021 決定 5）。</summary>
    public WebDetectionViewModel WebDetection { get; }

    public HistoryViewModel History { get; }

    public AsyncRelayCommand CheckForUpdatesCommand { get; }

    public AsyncRelayCommand ApplyUpdateCommand { get; }

    /// <summary>
    /// 起動時に更新を確認するか（D-02）。
    /// <b>設定の項目は前からあったが、UI が無かった</b>（ADR-0041 背景 1）。
    /// README が「設定画面で切れます」と書いているのに、切る場所が無かった。
    /// </summary>
    public bool UpdateCheckOnStartup
    {
        get => this.updateCheckOnStartup;
        set => this.SetProperty(ref this.updateCheckOnStartup, value);
    }

    /// <summary>最後の確認の結果。見送った版もここに出る（ADR-0041 決定 6）。</summary>
    public string? UpdateStatus
    {
        get => this.updateStatus;
        private set
        {
            if (this.SetProperty(ref this.updateStatus, value))
            {
                this.RaisePropertyChanged(nameof(this.HasUpdateStatus));
            }
        }
    }

    public bool HasUpdateStatus => !string.IsNullOrWhiteSpace(this.UpdateStatus);

    /// <summary>見つかった版。<c>null</c> なら「当てる」ボタンを出さない。</summary>
    public string? AvailableVersion
    {
        get => this.availableVersion;
        private set
        {
            if (this.SetProperty(ref this.availableVersion, value))
            {
                this.RaisePropertyChanged(nameof(this.HasAvailableUpdate));
                this.ApplyUpdateCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasAvailableUpdate => this.AvailableVersion is not null;

    public int DownloadPercent
    {
        get => this.downloadPercent;
        private set => this.SetProperty(ref this.downloadPercent, value);
    }

    public bool IsDownloadingUpdate
    {
        get => this.downloading;
        private set => this.SetProperty(ref this.downloading, value);
    }

    public RelayCommand SaveCommand { get; }

    public RelayCommand ChangeDataRootCommand { get; }

    /// <summary>保存できたか。画面はこれを見て閉じる。</summary>
    public bool Saved { get; private set; }

    /// <summary>
    /// いまの保存先。<b>常時表示する。</b>
    /// 解決が 2 段あるので、画面を見れば「いまどこを見ているか」が分かるようにする
    /// （ADR-0033 決定 1）。
    /// </summary>
    public string DataRootPath
    {
        get => this.dataRootPath;
        private set => this.SetProperty(ref this.dataRootPath, value);
    }

    public string DataRootSummary
    {
        get => this.dataRootSummary;
        private set => this.SetProperty(ref this.dataRootSummary, value);
    }

    /// <summary>
    /// 保存先を変える（ADR-0033 決定 3・4）。
    ///
    /// <b>コピー → 照合 → 指定を書く → 元を消す</b>の順。
    /// 先に消すと、指定を書く直前で落ちたときに
    /// データは移ったのに指定は古いまま、という状態になる。
    /// </summary>
    private void ChangeDataRoot()
    {
        if (this.FolderPicker is not IFolderPicker picker
            || string.IsNullOrWhiteSpace(this.BootstrapDirectory))
        {
            return;
        }

        if (picker.Pick(Strings.DataRootPickerTitle, this.DataRootPath) is not string chosen)
        {
            return;
        }

        DataRootSummary summary = DataRoot.Describe(this.DataRootPath);

        // はい＝移す／いいえ＝移さない／キャンセル＝変更しない。
        // **「移さない」を残す。** 大きなモデルを手で移したい利用者がいる。
        bool? move = this.confirmation.AskThreeWay(
            Strings.DataRootConfirmFormat(
                this.DataRootPath,
                Strings.DataRootSummaryFormat(summary.FileCount, summary.TotalMegabytes, summary.HistoryCount),
                chosen),
            Strings.DataRootConfirmTitle);

        if (move is null)
        {
            return;
        }

        DataRootMoveResult result = DataRoot.Switch(
            this.BootstrapDirectory,
            this.DataRootPath,
            chosen,
            move.Value);

        switch (result.Status)
        {
            case DataRootMoveStatus.DestinationNotWritable:
                this.notifier.ShowError(Strings.DataRootNotWritableFormat(result.Detail ?? string.Empty));
                return;

            case DataRootMoveStatus.CopyFailed:
                this.notifier.ShowError(Strings.DataRootCopyFailedFormat(result.Detail ?? string.Empty));
                return;

            case DataRootMoveStatus.MovedButSourceRemains:
                this.notifier.ShowInformation(
                    Strings.DataRootSourceRemainsFormat(result.Detail ?? string.Empty));
                break;

            default:
                this.notifier.ShowInformation(Strings.DataRootRestartNeeded);
                break;
        }

        this.RefreshDataRoot();
    }

    private void RefreshDataRoot()
    {
        this.DataRootPath = DataRoot.Resolve(this.BootstrapDirectory);

        DataRootSummary summary = DataRoot.Describe(this.DataRootPath);
        this.DataRootSummary = Strings.DataRootSummaryFormat(
            summary.FileCount,
            summary.TotalMegabytes,
            summary.HistoryCount);
    }

    public double IntervalSeconds
    {
        get => this.intervalSeconds;
        set => this.SetProperty(ref this.intervalSeconds, value);
    }

    public double DurationSeconds
    {
        get => this.durationSeconds;
        set => this.SetProperty(ref this.durationSeconds, value);
    }

    public int DuplicateThreshold
    {
        get => this.duplicateThreshold;
        set => this.SetProperty(ref this.duplicateThreshold, value);
    }

    public int MaxFrames
    {
        get => this.maxFrames;
        set => this.SetProperty(ref this.maxFrames, value);
    }

    public int LongEdgePixels
    {
        get => this.longEdgePixels;
        set => this.SetProperty(ref this.longEdgePixels, value);
    }

    public int JpegQuality
    {
        get => this.jpegQuality;
        set => this.SetProperty(ref this.jpegQuality, value);
    }

    public bool CaptureCursor
    {
        get => this.captureCursor;
        set => this.SetProperty(ref this.captureCursor, value);
    }

    public bool RecordAudio
    {
        get => this.recordAudio;
        set => this.SetProperty(ref this.recordAudio, value);
    }

    public IReadOnlyList<AnalysisProviderChoice> AnalysisProviders { get; }

    public IReadOnlyList<string> AntigravityModelSuggestions { get; }

    public AnalysisProviderChoice SelectedProviderChoice
    {
        get => this.selectedProviderChoice;
        set
        {
            if (value is not null && this.SetProperty(ref this.selectedProviderChoice, value))
            {
                this.analysisProvider = value.Provider;
                this.RaisePropertyChanged(nameof(this.IsClaudeSelected));
                this.RaisePropertyChanged(nameof(this.IsAntigravitySelected));
            }
        }
    }

    public bool IsClaudeSelected => this.analysisProvider == AnalysisProvider.Claude;

    public bool IsAntigravitySelected => this.analysisProvider == AnalysisProvider.Antigravity;

    public string? ClaudePath
    {
        get => this.claudePath;
        set => this.SetProperty(ref this.claudePath, value);
    }

    public int MaxTurns
    {
        get => this.maxTurns;
        set => this.SetProperty(ref this.maxTurns, value);
    }

    public string? AntigravityPath
    {
        get => this.antigravityPath;
        set => this.SetProperty(ref this.antigravityPath, value);
    }

    public string AntigravityModel
    {
        get => this.antigravityModel;
        set => this.SetProperty(ref this.antigravityModel, value);
    }

    public int AntigravityTimeoutSeconds
    {
        get => this.antigravityTimeoutSeconds;
        set => this.SetProperty(ref this.antigravityTimeoutSeconds, value);
    }

    public int AntigravityAvailabilityTimeoutSeconds
    {
        get => this.antigravityAvailabilityTimeoutSeconds;
        set => this.SetProperty(ref this.antigravityAvailabilityTimeoutSeconds, value);
    }

    public bool WhisperEnabled
    {
        get => this.whisperEnabled;
        set => this.SetProperty(ref this.whisperEnabled, value);
    }

    /// <summary>
    /// 配信先を調べる地域（F-29 / ADR-0040 決定 6）。
    /// <b>空なら OS の地域。</b>日本固定にしない。
    /// </summary>
    public string? AvailabilityRegion
    {
        get => this.availabilityRegion;
        set => this.SetProperty(ref this.availabilityRegion, value);
    }

    /// <summary>
    /// 配信先を調べるときのターン数（ADR-0040 決定 7）。
    /// <b>本体の解析の <see cref="MaxTurns"/> とは別。</b>
    /// </summary>
    public int AvailabilityMaxTurns
    {
        get => this.availabilityMaxTurns;
        set => this.SetProperty(ref this.availabilityMaxTurns, value);
    }

    /// <summary>いま実際に使われる地域。設定が空のときに何になるかを見せる。</summary>
    public string EffectiveAvailabilityRegion =>
        NutLens.Core.Analysis.RegionResolver.Resolve(this.availabilityRegion);

    public string? WhisperModelPath
    {
        get => this.whisperModelPath;
        set => this.SetProperty(ref this.whisperModelPath, value);
    }

    public bool OcrEnabled
    {
        get => this.ocrEnabled;
        set => this.SetProperty(ref this.ocrEnabled, value);
    }

    public string? OcrLanguage
    {
        get => this.ocrLanguage;
        set => this.SetProperty(ref this.ocrLanguage, value);
    }

    public bool HotkeyEnabled
    {
        get => this.hotkeyEnabled;
        set => this.SetProperty(ref this.hotkeyEnabled, value);
    }

    public string HotkeyGestureText
    {
        get => this.hotkeyGesture;
        set => this.SetProperty(ref this.hotkeyGesture, value);
    }

    public bool KeepTemporaryData
    {
        get => this.keepTemporaryData;
        set => this.SetProperty(ref this.keepTemporaryData, value);
    }

    private void Load()
    {
        NutLensSettings settings;
        try
        {
            settings = this.store.Load();
        }
        catch (SettingsCorruptedException)
        {
            settings = new NutLensSettings();
        }

        this.intervalSeconds = settings.Capture.IntervalSeconds;
        this.durationSeconds = settings.Capture.DurationSeconds;
        this.duplicateThreshold = settings.Capture.DuplicateThreshold;
        this.maxFrames = settings.Capture.MaxFrames;
        this.longEdgePixels = settings.Capture.LongEdgePixels;
        this.jpegQuality = settings.Capture.JpegQuality;
        this.captureCursor = settings.Capture.CaptureCursor;
        this.recordAudio = settings.Capture.RecordAudio;

        this.analysisProvider = settings.AnalysisProvider;
        this.selectedProviderChoice = FindProviderChoice(this.AnalysisProviders, settings.AnalysisProvider);
        this.claudePath = settings.Claude.ExecutablePath;
        this.maxTurns = settings.Claude.MaxTurns;
        this.antigravityPath = settings.Antigravity.ExecutablePath;
        this.antigravityModel = settings.Antigravity.Model;
        this.antigravityTimeoutSeconds = settings.Antigravity.TimeoutSeconds;
        this.antigravityAvailabilityTimeoutSeconds = settings.Antigravity.AvailabilityTimeoutSeconds;
        this.availabilityRegion = settings.Availability.Region;
        this.availabilityMaxTurns = settings.Availability.MaxTurns;

        this.updateCheckOnStartup = settings.Update.CheckOnStartup;
        this.UpdateStatus = DescribeLastCheck(settings.Update);
        this.whisperEnabled = settings.Whisper.Enabled;
        this.whisperModelPath = settings.Whisper.ModelPath;
        this.ocrEnabled = settings.Ocr.Enabled;
        this.ocrLanguage = settings.Ocr.PreferredLanguage;

        this.hotkeyEnabled = settings.Hotkey.Enabled;
        this.hotkeyGesture = settings.Hotkey.Gesture;
        this.keepTemporaryData = settings.KeepTemporaryData;
    }

    /// <summary>
    /// 保存する。
    ///
    /// <b>ホットキーは「登録してから保存」の順を守る</b>（ADR-0023 決定 6）。
    /// 逆にすると、効かないキーが設定ファイルに残り、次の起動から黙って効かなくなる。
    /// </summary>
    private void Save()
    {
        this.Saved = false;

        if (!HotkeyGesture.TryParse(this.hotkeyGesture, out HotkeyGesture gesture))
        {
            this.notifier.ShowError(Strings.HotkeyInvalidFormat(this.hotkeyGesture));
            return;
        }

        if (this.hotkeyEnabled)
        {
            if (!this.hotkeys.TryRegister(gesture))
            {
                // 登録できなかったので保存しない。古い登録はそのまま残る。
                this.notifier.ShowError(Strings.HotkeyRegisterFailedFormat(gesture.ToString()));
                return;
            }
        }
        else
        {
            this.hotkeys.Unregister();
        }

        NutLensSettings current;
        try
        {
            current = this.store.Load();
        }
        catch (SettingsCorruptedException)
        {
            current = new NutLensSettings();
        }

        this.store.Save(current with
        {
            AnalysisProvider = this.analysisProvider,
            KeepTemporaryData = this.keepTemporaryData,
            Capture = current.Capture with
            {
                IntervalSeconds = this.intervalSeconds,
                DurationSeconds = this.durationSeconds,
                DuplicateThreshold = this.duplicateThreshold,
                MaxFrames = this.maxFrames,
                LongEdgePixels = this.longEdgePixels,
                JpegQuality = this.jpegQuality,
                CaptureCursor = this.captureCursor,
                RecordAudio = this.recordAudio,
            },
            Claude = current.Claude with
            {
                ExecutablePath = Blank(this.claudePath),
                MaxTurns = this.maxTurns,
            },
            Antigravity = current.Antigravity with
            {
                ExecutablePath = Blank(this.antigravityPath),
                Model = string.IsNullOrWhiteSpace(this.antigravityModel)
                    ? AntigravitySettings.DefaultModel
                    : this.antigravityModel.Trim(),
                TimeoutSeconds = this.antigravityTimeoutSeconds,
                AvailabilityTimeoutSeconds = this.antigravityAvailabilityTimeoutSeconds,
            },
            Availability = current.Availability with
            {
                Region = Blank(this.availabilityRegion),
                MaxTurns = this.availabilityMaxTurns,
            },
            Update = current.Update with
            {
                CheckOnStartup = this.updateCheckOnStartup,
            },
            Whisper = current.Whisper with
            {
                Enabled = this.whisperEnabled,
                ModelPath = Blank(this.whisperModelPath),
            },
            Ocr = current.Ocr with
            {
                Enabled = this.ocrEnabled,
                PreferredLanguage = Blank(this.ocrLanguage),
            },
            Hotkey = current.Hotkey with
            {
                Enabled = this.hotkeyEnabled,
                Gesture = gesture.ToString(),
            },
        });

        this.Saved = true;
        this.notifier.ShowInformation(Strings.SettingsSaved);
    }

    /// <summary>空欄は null にする。「自動で探す」と「空文字のパス」を区別するため（D-05）。</summary>
    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static AnalysisProviderChoice FindProviderChoice(
        IReadOnlyList<AnalysisProviderChoice> choices,
        AnalysisProvider provider)
    {
        foreach (AnalysisProviderChoice choice in choices)
        {
            if (choice.Provider == provider)
            {
                return choice;
            }
        }

        return choices[0];
    }

    /// <summary>
    /// 「今すぐ確認」（ADR-0041 決定 3）。
    ///
    /// <para>
    /// <see cref="IUpdateService.CheckNowAsync"/> が
    /// 「起動時に確認する」の設定を無視し、見送りの記録も消す。
    /// <b>ここで条件を書かない。</b>書くと、呼ぶ場所が増えたときに食い違う。
    /// </para>
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        this.UpdateStatus = Strings.UpdateChecking;
        this.AvailableVersion = null;

        UpdateCheckResult result = await this.updates
            .CheckNowAsync(CancellationToken.None)
            .ConfigureAwait(true);

        this.UpdateStatus = Describe(result);

        // 当てられるのは「見つかった」ときだけ。
        // NotInstalled（開発中の実行・ポータブル版）では当てられない。
        this.AvailableVersion = result.Status == UpdateCheckStatus.Available
            ? result.AvailableVersion
            : null;
    }

    /// <summary>落として当てる。<b>同意の後にだけ落とす</b>（ADR-0028 決定 6）。</summary>
    private async Task ApplyUpdateAsync()
    {
        if (this.AvailableVersion is not string version)
        {
            return;
        }

        if (!this.confirmation.Ask(Strings.UpdateApplyConfirmFormat(version), Strings.UpdateSectionHeader))
        {
            return;
        }

        this.IsDownloadingUpdate = true;
        this.DownloadPercent = 0;

        try
        {
            Progress<int> progress = new(percent => this.DownloadPercent = percent);

            bool downloaded = await this.updates
                .DownloadAsync(progress, CancellationToken.None)
                .ConfigureAwait(true);

            if (!downloaded)
            {
                this.notifier.ShowError(Strings.UpdateDownloadFailed);
                return;
            }

            // 戻ってこない。
            this.updates.ApplyAndRestart();
        }
        finally
        {
            this.IsDownloadingUpdate = false;
        }
    }

    private static string Describe(UpdateCheckResult result) => result.Status switch
    {
        UpdateCheckStatus.Available => Strings.UpdateFoundFormat(result.AvailableVersion ?? "?"),
        UpdateCheckStatus.UpToDate => Strings.UpdateUpToDate,
        UpdateCheckStatus.NotInstalled => Strings.UpdateNotInstalled,
        UpdateCheckStatus.Failed => Strings.UpdateCheckFailed,

        // CheckNowAsync は Disabled を返さない（設定を見ないため）。
        // Skipped も返らない（先に消している）。来たら文言より状態の名前を出す。
        _ => result.Status.ToString(),
    };

    /// <summary>
    /// 前回の確認の結果。<b>見送った版もここに出す</b>（ADR-0041 決定 6）。
    /// 出さないと「更新が来ていない」のか「見送った」のかが利用者から区別できない。
    /// </summary>
    private static string? DescribeLastCheck(UpdateSettings update)
    {
        if (update.LastCheckedAt is not DateTimeOffset checkedAt)
        {
            return null;
        }

        string when = checkedAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.CurrentCulture);
        string what = update.LastCheckResult ?? string.Empty;

        return string.IsNullOrWhiteSpace(what)
            ? when
            : $"{when} — {what}";
    }
}
