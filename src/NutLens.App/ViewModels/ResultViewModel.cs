using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NutLens.App.Mvvm;
using NutLens.App.Resources;
using NutLens.Core.Analysis;
using NutLens.Core.Diagnostics;
using NutLens.Core.Sessions;
using NutLens.Core.Settings;
using NutLens.Core.WebDetection;

namespace NutLens.App.ViewModels;

/// <summary>画面に出す配信サービス 1 件（F-29）。</summary>
public sealed class StreamingServiceViewModel
{
    public StreamingServiceViewModel(StreamingService service)
    {
        ArgumentNullException.ThrowIfNull(service);

        this.Name = service.Name;
        this.Url = service.SafeUrl;
        this.KindText = DescribeKind(service.Kind);
        this.IsVerified = service.Confirmation == AvailabilityConfirmation.Verified;

        // **記号を使わない**（利用者の判断）。
        // WPF は絵文字フォントを単色で描くので、✅ が「枠＋チェック」になり
        // チェックボックスに見える。押せる・外せると誤解されうる。
        // この機能は「未確認」が普通に多く並ぶので、語で読ませるほうが速い。
        this.ConfirmationText = this.IsVerified
            ? Strings.AvailabilityVerified
            : Strings.AvailabilityReported;

        // 語だけでは何を確かめたのか伝わらないので、補足はマウスを乗せたときに出す。
        this.ConfirmationHint = this.IsVerified
            ? Strings.AvailabilityVerifiedHint
            : Strings.AvailabilityReportedHint;
    }

    public string Name { get; }

    public string? Url { get; }

    public bool HasUrl => this.Url is not null;

    public string KindText { get; }

    public bool IsVerified { get; }

    public string ConfirmationText { get; }

    /// <summary>マウスを乗せたときに出す補足。</summary>
    public string ConfirmationHint { get; }

    private static string DescribeKind(StreamingKind kind) => kind switch
    {
        StreamingKind.Subscription => Strings.AvailabilityKindSubscription,
        StreamingKind.Rental => Strings.AvailabilityKindRental,
        StreamingKind.Purchase => Strings.AvailabilityKindPurchase,
        StreamingKind.FreeWithAds => Strings.AvailabilityKindFreeWithAds,
        _ => Strings.AvailabilityKindUnknown,
    };
}

/// <summary>
/// 画面に出す候補 1 件。
///
/// <para>
/// <b><see cref="ObservableObject"/> である必要がある</b>（ADR-0040）。
/// 配信先を調べている間・調べ終わった後の状態を画面へ知らせるため。
/// </para>
/// </summary>
public sealed class CandidateViewModel : ObservableObject
{
    private readonly Func<CandidateViewModel, Task> lookUp;
    private bool lookingUp;
    private string? availabilityError;
    private string? availabilityAsOf;
    private bool hasLookedUp;

    /// <param name="lookUp">
    /// 配信先を調べる処理。<b>呼び出し側（<see cref="ResultViewModel"/>）が渡す。</b>
    /// 候補が解析や設定を直接触らないようにするため。
    /// </param>
    /// <param name="ordinal">1 から始まる順位。<b>カードの中に出す。</b></param>
    public CandidateViewModel(MovieCandidate candidate, int ordinal, Func<CandidateViewModel, Task> lookUp)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(lookUp);
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 1);

        this.lookUp = lookUp;

        // **どのカードが何番目か**を、カード自身に持たせる。
        // 見出しに「第一候補」と 1 つ書くだけでは、候補が 2 件以上あるときに
        // 2 枚目以降が何なのか分からない。
        this.OrdinalLabel = Strings.ResultCandidateOrdinalFormat(ordinal);

        this.Title = candidate.DisplayTitle;
        this.Subtitle = BuildSubtitle(candidate);
        this.ConfidenceText = Strings.ResultConfidenceFormat(candidate.Confidence);
        this.Confidence = candidate.Confidence;
        this.Evidence = candidate.Evidence;
        this.Mismatches = candidate.Mismatches;
        this.Sources = candidate.Sources;

        // 調べるのに渡す値。表示用の DisplayTitle ではなく、検索に向くものを選ぶ。
        this.LookupTitle = !string.IsNullOrWhiteSpace(candidate.TitleJa)
            ? candidate.TitleJa
            : candidate.TitleOriginal ?? candidate.DisplayTitle;
        this.Year = candidate.Year;

        this.Services = [];
        this.AvailabilityNotes = [];

        this.LookUpAvailabilityCommand = new AsyncRelayCommand(
            () => this.lookUp(this),
            () => !this.lookingUp);
    }

    /// <summary>「第 1 候補」など。</summary>
    public string OrdinalLabel { get; }

    /// <summary>配信先を調べるときに使う題名。</summary>
    public string LookupTitle { get; }

    public int? Year { get; }

    public AsyncRelayCommand LookUpAvailabilityCommand { get; }

    public ObservableCollection<StreamingServiceViewModel> Services { get; }

    public ObservableCollection<string> AvailabilityNotes { get; }

    public bool IsLookingUpAvailability
    {
        get => this.lookingUp;
        private set
        {
            if (this.SetProperty(ref this.lookingUp, value))
            {
                this.LookUpAvailabilityCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string? AvailabilityError
    {
        get => this.availabilityError;
        private set => this.SetProperty(ref this.availabilityError, value);
    }

    public bool HasAvailabilityError => this.AvailabilityError is not null;

    /// <summary>
    /// 「いつ時点の情報か」。<b>アプリの時計で作る</b>（ADR-0040 決定 5）。
    /// モデルに書かせると、アプリが動いている日付とずれる。
    /// </summary>
    public string? AvailabilityAsOf
    {
        get => this.availabilityAsOf;
        private set => this.SetProperty(ref this.availabilityAsOf, value);
    }

    /// <summary>一度調べたか。結果が空のときに「見つからなかった」と出すために要る。</summary>
    public bool HasLookedUpAvailability
    {
        get => this.hasLookedUp;
        private set => this.SetProperty(ref this.hasLookedUp, value);
    }

    public bool HasAvailabilityServices => this.Services.Count > 0;

    public bool HasAvailabilityNotes => this.AvailabilityNotes.Count > 0;

    /// <summary>まだ調べていないときだけ、何が起きるかの説明を出す。</summary>
    public bool ShowAvailabilityHint => !this.HasLookedUpAvailability;

    /// <summary>
    /// 調べたのに 1 件も無かったとき。
    /// <b>「配信なし」ではなく「確認できなかった」と出す</b>（ADR-0040 決定 4）。
    /// 条件を XAML で組み立てず、ここに置く。
    /// </summary>
    public bool ShowAvailabilityNotFound =>
        this.HasLookedUpAvailability && !this.HasAvailabilityServices;

    internal void BeginLookUp()
    {
        this.IsLookingUpAvailability = true;
        this.AvailabilityError = null;
    }

    internal void EndLookUp() => this.IsLookingUpAvailability = false;

    internal void ShowAvailabilityError(string message)
    {
        this.AvailabilityError = message;
        this.RaisePropertyChanged(nameof(this.HasAvailabilityError));
    }

    /// <summary>調べた結果そのもの。Markdown に書き出すときに使う。</summary>
    internal AvailabilityResult? AvailabilityResultOrNull { get; private set; }

    /// <param name="asOf">アプリが記録した「確認した時点」。</param>
    internal void ApplyAvailability(AvailabilityResult result, string asOf)
    {
        this.AvailabilityResultOrNull = result;

        this.Services.Clear();
        foreach (StreamingService service in result.Services)
        {
            this.Services.Add(new StreamingServiceViewModel(service));
        }

        this.AvailabilityNotes.Clear();
        foreach (string note in result.Notes)
        {
            this.AvailabilityNotes.Add(note);
        }

        this.AvailabilityAsOf = asOf;
        this.HasLookedUpAvailability = true;
        this.AvailabilityError = null;

        this.RaisePropertyChanged(nameof(this.HasAvailabilityServices));
        this.RaisePropertyChanged(nameof(this.HasAvailabilityNotes));
        this.RaisePropertyChanged(nameof(this.HasAvailabilityError));
        this.RaisePropertyChanged(nameof(this.ShowAvailabilityHint));
        this.RaisePropertyChanged(nameof(this.ShowAvailabilityNotFound));
    }

    public string Title { get; }

    public string Subtitle { get; }

    public string ConfidenceText { get; }

    public double Confidence { get; }

    public IReadOnlyList<string> Evidence { get; }

    public IReadOnlyList<string> Mismatches { get; }

    public IReadOnlyList<string> Sources { get; }

    public bool HasEvidence => this.Evidence.Count > 0;

    public bool HasMismatches => this.Mismatches.Count > 0;

    public bool HasSources => this.Sources.Count > 0;

    private static string BuildSubtitle(MovieCandidate candidate)
    {
        List<string> parts = [];

        if (!string.IsNullOrWhiteSpace(candidate.TitleOriginal)
            && !string.Equals(candidate.TitleOriginal, candidate.DisplayTitle, StringComparison.Ordinal))
        {
            parts.Add(candidate.TitleOriginal);
        }

        if (candidate.Year is int year)
        {
            parts.Add(year.ToString(CultureInfo.CurrentCulture));
        }

        parts.Add(candidate.Type);
        return string.Join(" / ", parts);
    }
}

/// <summary>
/// 結果画面（F-26 / F-27 / ADR-0013）。
///
/// <b>この画面を閉じると一時データを消す</b>（5.5）。再調査ができるのも閉じるまで（F-27）。
/// </summary>
public sealed class ResultViewModel : ObservableObject
{
    private readonly IAnalysisService analysisService;
    private readonly IAvailabilityService availabilityService;
    private readonly TimeProvider timeProvider;
    private readonly ISessionWorkspace workspace;
    private readonly IClaudeTranscriptLocator transcriptLocator;
    private readonly ISettingsStore settingsStore;
    private readonly IUserNotifier notifier;
    private readonly IClipboard clipboard;
    private readonly ResultMarkdownWriter markdownWriter = new();
    private readonly SessionLayout layout;
    private readonly AnalyzerFiles analyzer;
    private readonly string? sourceUrl;
    private readonly AnalysisProvider provider;

    private AnalysisOutcome outcome;
    private string? conversationId;
    private string? additionalInformation;
    private string? statusMessage;
    private bool busy;

    public ResultViewModel(
        IAnalysisService analysisService,
        IAvailabilityService availabilityService,
        ISessionWorkspace workspace,
        IClaudeTranscriptLocator transcriptLocator,
        ISettingsStore settingsStore,
        IUserNotifier notifier,
        IClipboard clipboard,
        TimeProvider timeProvider,
        SessionLayout layout,
        AnalyzerFiles analyzer,
        AnalysisOutcome outcome,
        string? sourceUrl,
        AnalysisProvider provider = AnalysisProvider.Claude)
    {
        ArgumentNullException.ThrowIfNull(analysisService);
        ArgumentNullException.ThrowIfNull(availabilityService);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(transcriptLocator);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(outcome);

        this.analysisService = analysisService;
        this.availabilityService = availabilityService;
        this.timeProvider = timeProvider;
        this.workspace = workspace;
        this.transcriptLocator = transcriptLocator;
        this.settingsStore = settingsStore;
        this.notifier = notifier;
        this.clipboard = clipboard;
        this.layout = layout;
        this.analyzer = analyzer;
        this.outcome = outcome;
        this.sourceUrl = sourceUrl;
        this.provider = provider;
        this.conversationId = outcome.RunInfo.ConversationId;

        this.Candidates = [];
        this.ObservedFeatures = [];
        this.UnverifiedPoints = [];
        this.SearchQueries = [];

        this.OpenUrlCommand = new RelayCommand<string>(OpenUrl);
        this.CopyTextCommand = new RelayCommand<string>(this.CopyText);
        this.SaveMarkdownCommand = new RelayCommand(this.SaveMarkdown);
        this.CopyTranscriptPathCommand = new RelayCommand(this.CopyTranscriptPath, () => this.TranscriptPath is not null);
        this.OpenTranscriptFolderCommand = new RelayCommand(this.OpenTranscriptFolder, () => this.TranscriptPath is not null);
        this.ReinvestigateCommand = new AsyncRelayCommand(this.ReinvestigateAsync, () => this.CanReinvestigate);

        this.TranscriptPath = this.provider == AnalysisProvider.Claude
            ? this.transcriptLocator.TryFind(this.layout.Id)
            : null;

        // 5.6：「Web Detection を使用（n 枚送信）」。失敗したときもその旨を出す。
        // 画面から画面へ引き回さず、一時フォルダの web_detection.json を読む（ADR-0022 決定 4）。
        this.WebDetectionNotice = DescribeWebDetection(this.layout.WebDetectionFile);

        this.Apply(outcome);
    }

    public ObservableCollection<CandidateViewModel> Candidates { get; }

    public ObservableCollection<string> ObservedFeatures { get; }

    public ObservableCollection<string> UnverifiedPoints { get; }

    public ObservableCollection<string> SearchQueries { get; }

    public RelayCommand<string> OpenUrlCommand { get; }

    /// <summary>参考 URL の右クリックから使う。</summary>
    public RelayCommand<string> CopyTextCommand { get; }

    public RelayCommand SaveMarkdownCommand { get; }

    public RelayCommand CopyTranscriptPathCommand { get; }

    public RelayCommand OpenTranscriptFolderCommand { get; }

    public AsyncRelayCommand ReinvestigateCommand { get; }

    /// <summary>Claude Code の会話履歴。見つからなければ null（推測のパスは出さない。ADR-0013 決定 3）。</summary>
    public string? TranscriptPath { get; private set; }

    public bool HasTranscript => this.TranscriptPath is not null;

    /// <summary>Antigravity CLI で実行したか。データ案内の文面を切り替える（ADR-0043 決定 7）。</summary>
    public bool IsAntigravity => this.provider == AnalysisProvider.Antigravity;

    /// <summary>Claude Code で実行したが履歴ファイルが見つからなかったか。</summary>
    public bool ShowClaudeTranscriptNotFound => !this.IsAntigravity && !this.HasTranscript;

    /// <summary>Web Detection を使ったか（5.6）。使っていなければ null。</summary>
    public string? WebDetectionNotice { get; }

    public bool HasWebDetectionNotice => this.WebDetectionNotice is not null;

    /// <summary>
    /// <c>web_detection.json</c> を読んで 1 行にする。
    /// ファイルが無ければ null＝「使っていない」。
    /// <b>「使っていない」と「試したが失敗した」を区別する</b>（5.6）。
    /// </summary>
    private static string? DescribeWebDetection(string path)
    {
        WebDetectionOutcome? web = WebDetectionDocument.TryRead(path);
        if (web is null)
        {
            return null;
        }

        return web.Succeeded
            ? Strings.WebDetectionUsedFormat(web.SentImageCount)
            : Strings.WebDetectionFailedFormat(web.Message ?? string.Empty);
    }

    public bool Succeeded => this.outcome.Succeeded;

    public bool Failed => !this.outcome.Succeeded;

    public string? ErrorMessage => this.outcome.ErrorMessage;

    public string RawOutput => this.outcome.RawOutput;

    public bool HasCandidates => this.Candidates.Count > 0;

    public bool HasNoCandidates => this.outcome.Succeeded && this.Candidates.Count == 0;

    public string RunInfoText => Strings.ResultRunInfoFormat(
        this.outcome.RunInfo.Turns,
        this.outcome.RunInfo.Duration.TotalSeconds,
        this.outcome.RunInfo.CostUsd is decimal cost
            ? cost.ToString("C4", CultureInfo.GetCultureInfo("en-US"))
            : Strings.ResultCostUnknown);

    /// <summary>F-27：再調査できるのは一時データが残っている間だけ。</summary>
    public bool CanReinvestigate => !this.busy && this.workspace.Exists(this.layout.Id);

    public string? AdditionalInformation
    {
        get => this.additionalInformation;
        set => this.SetProperty(ref this.additionalInformation, value);
    }

    public string? StatusMessage
    {
        get => this.statusMessage;
        private set => this.SetProperty(ref this.statusMessage, value);
    }

    /// <summary>画面を閉じるときに呼ぶ。一時データを完全に消す（5.5）。</summary>
    public void OnClosed()
    {
        bool keep;
        try
        {
            keep = this.settingsStore.Load().KeepTemporaryData;
        }
        catch (SettingsCorruptedException)
        {
            keep = false;
        }

        if (!keep)
        {
            this.workspace.Delete(this.layout.Id);
        }
    }

    private void Apply(AnalysisOutcome value)
    {
        this.outcome = value;
        if (!string.IsNullOrWhiteSpace(value.RunInfo.ConversationId))
        {
            this.conversationId = value.RunInfo.ConversationId;
        }

        this.Candidates.Clear();
        this.ObservedFeatures.Clear();
        this.UnverifiedPoints.Clear();
        this.SearchQueries.Clear();

        if (value.Result is AnalysisResult result)
        {
            foreach (MovieCandidate candidate in result.Candidates)
            {
                this.Candidates.Add(new CandidateViewModel(
                    candidate,
                    this.Candidates.Count + 1,
                    this.LookUpAvailabilityAsync));
            }

            AddRange(this.ObservedFeatures, result.ObservedFeatures);
            AddRange(this.UnverifiedPoints, result.UnverifiedPoints);
            AddRange(this.SearchQueries, result.SearchQueriesUsed);
        }

        this.TranscriptPath = this.provider == AnalysisProvider.Claude
            ? this.transcriptLocator.TryFind(this.layout.Id)
            : null;

        this.RaisePropertyChanged(nameof(this.Succeeded));
        this.RaisePropertyChanged(nameof(this.Failed));
        this.RaisePropertyChanged(nameof(this.ErrorMessage));
        this.RaisePropertyChanged(nameof(this.RawOutput));
        this.RaisePropertyChanged(nameof(this.HasCandidates));
        this.RaisePropertyChanged(nameof(this.HasNoCandidates));
        this.RaisePropertyChanged(nameof(this.RunInfoText));
        this.RaisePropertyChanged(nameof(this.TranscriptPath));
        this.RaisePropertyChanged(nameof(this.HasTranscript));
        this.RaisePropertyChanged(nameof(this.ShowClaudeTranscriptNotFound));
        this.RaisePropertyChanged(nameof(this.CanReinvestigate));
        this.CopyTranscriptPathCommand.RaiseCanExecuteChanged();
        this.OpenTranscriptFolderCommand.RaiseCanExecuteChanged();
        this.ReinvestigateCommand.RaiseCanExecuteChanged();
    }

    private async Task ReinvestigateAsync()
    {
        if (string.IsNullOrWhiteSpace(this.AdditionalInformation))
        {
            return;
        }

        if (!this.workspace.Exists(this.layout.Id))
        {
            this.notifier.ShowError(Strings.ReinvestigateUnavailable);
            return;
        }

        this.busy = true;
        this.ReinvestigateCommand.RaiseCanExecuteChanged();
        this.StatusMessage = Strings.AnalysisRunningHint;

        try
        {
            NutLensSettings settings = this.settingsStore.Load();

            // 再調査は初回と同じ解析エンジンで会話を引き継ぐ（ADR-0007 / ADR-0043 決定 4）。
            AnalysisRequest request = new(
                this.layout,
                this.analyzer,
                BuildResumePrompt(this.AdditionalInformation),
                settings.Claude,
                Resume: true,
                Provider: this.provider,
                Antigravity: settings.Antigravity,
                ConversationId: this.conversationId);

            AnalysisOutcome result = await this.analysisService
                .AnalyzeAsync(request, progress: null, CancellationToken.None)
                .ConfigureAwait(true);

            this.Apply(result);
            this.StatusMessage = null;
            this.AdditionalInformation = null;
        }
        catch (NutLensException exception)
        {
            this.StatusMessage = null;
            this.notifier.ShowError(exception.Message);
        }
        finally
        {
            this.busy = false;
            this.ReinvestigateCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 配信先を調べる（F-29 / ADR-0040）。
    ///
    /// <para>
    /// <b>本体の解析とは別の呼び出し。</b>押したときだけ走る。
    /// 1 回あたり $0.4 前後かかるので（実測）、自動では走らせない。
    /// </para>
    /// </summary>
    private async Task LookUpAvailabilityAsync(CandidateViewModel candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        // --resume は会話の続きとして走る。作業フォルダが消えていると成立しない。
        if (!this.workspace.Exists(this.layout.Id))
        {
            candidate.ShowAvailabilityError(Strings.ReinvestigateUnavailable);
            return;
        }

        // 利用者が編集用の analyzer/ を持っていると、更新で足された 2 ファイルが無い（ADR-0040）。
        // **本体の解析は通るので、ここだけを使えなくする。**
        if (!this.analyzer.SupportsAvailability)
        {
            candidate.ShowAvailabilityError(Strings.AvailabilityTemplateMissing);
            return;
        }

        candidate.BeginLookUp();

        try
        {
            NutLensSettings settings = this.settingsStore.Load();
            AntigravitySettings antigravity = settings.Antigravity.Normalize();
            string schemaJson = File.ReadAllText(this.analyzer.AvailabilitySchemaPath!);
            string template = File.ReadAllText(this.analyzer.AvailabilityPromptPath!);
            bool isAntigravity = this.provider == AnalysisProvider.Antigravity;

            AvailabilityRequest request = new(
                this.layout.Id,
                this.layout.Root,
                candidate.LookupTitle,
                candidate.Year,
                RegionResolver.Resolve(settings.Availability.Region),
                schemaJson,
                template,
                settings.Availability.MaxTurns,
                this.layout.LogFileFor(this.provider),
                isAntigravity ? antigravity.ExecutablePath : settings.Claude.ExecutablePath,
                Provider: this.provider,
                SchemaFilePath: this.analyzer.AvailabilitySchemaPath,
                Model: isAntigravity ? antigravity.Model : null,
                Timeout: isAntigravity ? antigravity.AvailabilityTimeout : null,
                ConversationId: this.conversationId,
                SettingsFilePath: isAntigravity ? this.layout.AntigravitySettingsFile : null);

            AvailabilityOutcome outcome = await this.availabilityService
                .LookUpAsync(request, CancellationToken.None)
                .ConfigureAwait(true);

            if (!outcome.Succeeded)
            {
                candidate.ShowAvailabilityError(outcome.ErrorMessage ?? Strings.AvailabilityFailed);
                return;
            }

            // 「いつ時点か」はアプリの時計で作る（ADR-0040 決定 5）。
            candidate.ApplyAvailability(
                outcome.Result!,
                this.timeProvider.GetLocalNow().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture));
        }
        catch (NutLensException exception)
        {
            candidate.ShowAvailabilityError(exception.Message);
        }
        catch (IOException exception)
        {
            candidate.ShowAvailabilityError(exception.Message);
        }
        finally
        {
            candidate.EndLookUp();
        }
    }

    /// <summary>
    /// 調べ終わっている候補だけを集める（F-29）。
    /// <b>調べていない候補は入れない。</b>空の節が出ると「調べたが無かった」と読める。
    /// </summary>
    private IReadOnlyList<CandidateAvailability> CollectAvailability()
    {
        List<CandidateAvailability> collected = [];

        for (int i = 0; i < this.Candidates.Count; i++)
        {
            CandidateViewModel candidate = this.Candidates[i];
            if (candidate.AvailabilityResultOrNull is AvailabilityResult result
                && candidate.AvailabilityAsOf is string asOf)
            {
                collected.Add(new CandidateAvailability(i + 1, result, asOf));
            }
        }

        return collected;
    }

    internal static string BuildResumePrompt(string additionalInformation) =>
        $"""
        先ほどの候補は外れていました。次の追加情報を踏まえて、もう一度特定してください。

        ## 追加情報

        {additionalInformation.Trim()}

        前回と同じスキーマに従った JSON だけを返してください。
        """;

    private void SaveMarkdown()
    {
        string path = Path.Combine(
            Path.GetDirectoryName(this.layout.Root) ?? Path.GetTempPath(),
            $"nutlens-{this.layout.Id}.md");

        try
        {
            // セッションフォルダの中に書くと、画面を閉じたときに一緒に消える。
            // 保存は「残したい」操作なので、一時データの外に置く。
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrEmpty(documents))
            {
                path = Path.Combine(documents, $"nutlens-{this.layout.Id}.md");
            }

            File.WriteAllText(
                path,
                this.markdownWriter.Write(
                    this.outcome,
                    this.sourceUrl,
                    this.timeProvider.GetLocalNow(),
                    this.CollectAvailability()));

            this.StatusMessage = Strings.ResultSavedFormat(path);
        }
        catch (IOException exception)
        {
            this.notifier.ShowError(Strings.ErrorUnexpectedFormat(exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            this.notifier.ShowError(Strings.ErrorUnexpectedFormat(exception.Message));
        }
    }

    /// <summary>
    /// 任意の文字列をクリップボードへ（参考 URL の右クリックから）。
    /// 候補の題名や根拠は読み取り専用の TextBox なので、そのまま選択してコピーできる。
    /// <b>URL だけはクリックで開く必要があるので（F-26）、Hyperlink のまま右クリックで補う。</b>
    /// </summary>
    private void CopyText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        this.clipboard.SetText(text);
        this.StatusMessage = Strings.Copied;
    }

    private void CopyTranscriptPath()
    {
        if (this.TranscriptPath is string path)
        {
            this.clipboard.SetText(path);
            this.StatusMessage = Strings.Copied;
        }
    }

    private void OpenTranscriptFolder()
    {
        if (this.TranscriptPath is not string path)
        {
            return;
        }

        string? directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory))
        {
            StartShell(directory);
        }
    }

    private static void OpenUrl(string? url)
    {
        // 想定外のスキームを既定のアプリに渡さない。
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        StartShell(uri.AbsoluteUri);
    }

    private static void StartShell(string target)
    {
        ProcessStartInfo info = new() { FileName = target, UseShellExecute = true };
        Process.Start(info)?.Dispose();
    }

    private static void AddRange(ObservableCollection<string> target, IReadOnlyList<string> source)
    {
        foreach (string item in source)
        {
            target.Add(item);
        }
    }
}

/// <summary>クリップボード。ViewModel が WPF に直接触らないための窓口。</summary>
public interface IClipboard
{
    void SetText(string text);
}
