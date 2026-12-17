using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public enum TransferOperationStatus
{
    Queued,
    Running,
    Cancelling,
    Completed,
    Cancelled,
    Failed,
    Skipped,
}

public delegate Task<TransferOperationStatus> TransferOperationRunner(
    TransferOperationViewModel operation,
    CancellationToken cancellationToken);

public sealed class TransferOperationViewModel : ObservableObject
{
    private TransferOperationRunner? _runner;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<TransferOperationStatus> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TransferPathScope? _pathScope;
    private readonly Func<DateTimeOffset> _now;
    private readonly TransferProgressRateTracker _rateTracker;
    // How many of the files being copied were being flushed when the service last listed them.
    private TransferSaving _saving;
    // Set for an operation that is not a file transfer (a plugin's long-running work).
    private readonly string? _externalTitle;

    private TransferOperationStatus _status = TransferOperationStatus.Queued;
    private bool _isWaitingForDestination;
    private bool _isPaused;
    private bool _isWaitingForDrive;
    // Whether the pass that runs now has reported progress. The file service knows a task from when its pass
    // begins, and a pass that reports has begun.
    private bool _passReported;
    private bool _isIndeterminate = true;
    private string? _operationId;
    private double _progressPercent;
    private string _percentText = "";
    private string _summaryText = "Waiting to start";
    private string _currentItemText = "Preparing transfer";
    // True while the line above names a file; a status line such as "Preparing transfer" gets no count.
    private bool _currentItemIsFile;
    private int _activeFileCount;
    private string _speedText = "";
    private string _etaText = "";
    private string _errorMessage = "";
    private string _streamWarning = "";
    private readonly List<TransferKept> _keptFiles = [];
    private string _tuningText = "Automatic tuning starts when files are copied";
    public string TuningText { get => _tuningText; private set => SetProperty(ref _tuningText, value); }
    /// <summary>The files being copied now, in the order the service reported them; at most 32 rows.</summary>
    public ObservableCollection<ActiveTransferFile> ActiveFiles { get; } = [];
    /// <summary>The same rows by source folder, folders and names in order, as the Details section lists them.</summary>
    public ObservableCollection<ActiveTransferFolder> ActiveFolders { get; } = [];
    private TransferPolicy? _policyOverride;
    public TransferPolicy? PolicyOverride
    {
        get => _policyOverride;
        set => SetProperty(ref _policyOverride, value);
    }

    public void ApplyTuning(TuningUpdate update)
    {
        if (IsTerminal || update.OperationId != OperationId) return;
        var mode = update.Mode switch { "manual" => "Custom", "conservative" => "Conservative", "maximum" => "Maximum throughput", _ => "Automatic" };
        // While the pass reads folders the line also says how many at once at each side: a second run over
        // folders that are already there reads folders and copies little, and this is what it is doing.
        var reading = update.ScanSource > 0 || update.ScanDestination > 0
            ? $" · Reading folders: {update.ScanSource} at the source, {update.ScanDestination} at the destination"
            : "";
        if (IsComparison)
        {
            // A comparison copies no file: its line says what it reads, and that a listing waits to be tried
            // again, and nothing of files at once.
            var waiting = update.Explanation.StartsWith("Retrying", StringComparison.Ordinal) ? update.Explanation : "";
            TuningText = waiting.Length > 0 && reading.Length > 0 ? waiting + reading : waiting + reading.TrimStart(' ', '·');
            return;
        }

        // And how many folders it leaves alone because an earlier copy finished them.
        var skipped = update.ScanSkipped switch
        {
            0 => "",
            1 => " · 1 folder finished earlier is not read",
            var folders => $" · {folders:N0} folders finished earlier are not read",
        };
        TuningText = $"{mode} · up to {update.Concurrency} {(update.Concurrency == 1 ? "file" : "files")} · {update.Explanation}{reading}{skipped}";
        var paths = update.ActiveFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        for (var i = ActiveFiles.Count - 1; i >= 0; i--)
            if (!paths.Contains(ActiveFiles[i].Path)) ActiveFiles.RemoveAt(i);
        var now = _now();
        foreach (var file in update.ActiveFiles.Take(32))
        {
            var row = ActiveFiles.FirstOrDefault(item => item.Path == file.Path);
            if (row is null) { row = new ActiveTransferFile(file.Path); ActiveFiles.Add(row); }
            row.Update(file, now);
        }

        // Of every file in progress, not only the rows shown. The next progress update reads it: bytes that
        // stand still while files are flushed are no stall, and the row says so when it does nothing else.
        _saving = TransferProgressRateTracker.SavingOf(update.ActiveFiles);
        SyncActiveFolders();
        SetActiveFileCount(update.ActiveFiles.Length);
    }

    private void SyncActiveFolders()
    {
        var groups = ActiveFiles
            .GroupBy(file => file.Folder, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        for (var i = ActiveFolders.Count - 1; i >= 0; i--)
        {
            if (!groups.Any(group => SameFolder(group.Key, ActiveFolders[i].Folder))) ActiveFolders.RemoveAt(i);
        }

        for (var i = 0; i < groups.Count; i++)
        {
            if (i >= ActiveFolders.Count || !SameFolder(groups[i].Key, ActiveFolders[i].Folder))
            {
                ActiveFolders.Insert(i, new ActiveTransferFolder(groups[i].Key));
            }

            ActiveFolders[i].Sync(groups[i]);
        }
    }

    private static bool SameFolder(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal TransferOperationViewModel(
        bool move,
        string[] sources,
        string destination,
        TransferOperationRunner runner,
        Func<DateTimeOffset>? now = null)
    {
        Move = move;
        Sources = [.. sources];
        Destination = destination;
        _runner = runner;
        Context = new TransferProgressContext(
            move,
            Sources.Length,
            DescribeSource(Sources),
            destination);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _rateTracker = new TransferProgressRateTracker(_now);
    }

    internal TransferOperationViewModel(
        string title,
        string detail,
        TransferOperationRunner runner,
        Func<DateTimeOffset>? now = null)
    {
        _externalTitle = title;
        Sources = [];
        Destination = detail;
        _runner = runner;
        Context = new TransferProgressContext(false, 0, "", detail);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _rateTracker = new TransferProgressRateTracker(_now);
    }

    /// <summary>True for an operation added with <see cref="TransferManagerViewModel.EnqueueExternal"/>.</summary>
    public bool IsExternal => _externalTitle is not null;

    public string Id { get; } = Guid.NewGuid().ToString("n");

    public bool Move { get; }

    public string[] Sources { get; }

    public string Destination { get; }

    public TransferProgressContext Context { get; }

    public Task<TransferOperationStatus> CompletionTask => _completion.Task;

    public string? OperationId
    {
        get => _operationId;
        private set => SetProperty(ref _operationId, value);
    }

    public TransferOperationStatus Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                RaiseStatusDerivedProperties();
            }
        }
    }

    public bool IsWaitingForDestination
    {
        get => _isWaitingForDestination;
        private set
        {
            if (SetProperty(ref _isWaitingForDestination, value))
            {
                RaiseStatusDerivedProperties();
            }
        }
    }

    /// <summary>
    /// A paused waiting job stays queued without using a worker. A paused active
    /// task keeps its files open and frees its place in the queue.
    /// </summary>
    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
            {
                RaiseStatusDerivedProperties();
                PausedChanged?.Invoke(this);
            }
        }
    }

    /// <summary>
    /// The task waits for a drive that dropped out (a stick pulled out, a share that went offline). It goes on by
    /// itself when the drive is back, and keeps its place in the queue meanwhile.
    /// </summary>
    public bool IsWaitingForDrive
    {
        get => _isWaitingForDrive;
        private set
        {
            if (SetProperty(ref _isWaitingForDrive, value))
            {
                RaiseStatusDerivedProperties();
            }
        }
    }

    /// <summary>Tells the queue that the row was paused or resumed, so that it can start the next task.</summary>
    internal Action<TransferOperationViewModel>? PausedChanged { get; set; }

    /// <summary>
    /// The drives the task touches, once the file service said so: null until then, and empty when it could not
    /// say. The queue starts a task only when each of them has room.
    /// </summary>
    internal TransferDrive[]? Drives { get; set; }
    internal ulong BytesWritten { get; private set; }
    internal bool HasTransferActivity { get; set; }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set => SetProperty(ref _isIndeterminate, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public string PercentText
    {
        get => _percentText;
        private set => SetProperty(ref _percentText, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        private set
        {
            if (SetProperty(ref _summaryText, value))
            {
                OnPropertyChanged(nameof(StatusDetailText));
            }
        }
    }

    /// <summary>One file being copied, or a status such as "Preparing transfer".</summary>
    public string CurrentItemText
    {
        get => _currentItemText;
        private set
        {
            if (SetProperty(ref _currentItemText, value))
            {
                OnPropertyChanged(nameof(CurrentItemLine));
            }
        }
    }

    /// <summary>
    /// " and 7 more files" while several files are copied at once and the line names one of them; otherwise
    /// empty. Kept apart from the name so the window can shorten a long name and still show the count. A row
    /// that ended says here what its task kept to be continued: " · 2 files can be continued (3 GB kept)".
    /// </summary>
    public string CurrentItemSuffix
    {
        get
        {
            if (IsTerminal && HasKeptFiles)
            {
                return RequiresReview ? " · Checkpoints kept for review" : " · " + KeptText;
            }

            var others = _activeFileCount - 1;
            return _currentItemIsFile && others > 0
                ? $" and {others:N0} more {(others == 1 ? "file" : "files")}"
                : "";
        }
    }

    /// <summary>The whole line, unshortened, for the tooltip.</summary>
    public string CurrentItemLine => CurrentItemText + CurrentItemSuffix;

    private void SetCurrentItem(string text, bool isFile)
    {
        var suffix = CurrentItemSuffix;
        _currentItemIsFile = isFile;
        CurrentItemText = text;
        RaiseSuffixIfChanged(suffix);
    }

    private void SetActiveFileCount(int count)
    {
        var suffix = CurrentItemSuffix;
        _activeFileCount = count;
        RaiseSuffixIfChanged(suffix);
    }

    private void RaiseSuffixIfChanged(string previous)
    {
        if (!string.Equals(previous, CurrentItemSuffix, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(CurrentItemSuffix));
            OnPropertyChanged(nameof(CurrentItemLine));
        }
    }

    public string SpeedText
    {
        get => _speedText;
        private set
        {
            if (SetProperty(ref _speedText, value))
            {
                OnPropertyChanged(nameof(StatusDetailText));
            }
        }
    }

    public string EtaText
    {
        get => _etaText;
        private set
        {
            if (SetProperty(ref _etaText, value))
            {
                OnPropertyChanged(nameof(StatusDetailText));
            }
        }
    }

    public TransferEvidence? Evidence { get; private set; }
    internal SyncRunResults? SyncResults { get; set; }
    public bool CanReviewResults => CanExportReport;
    public bool ShowTaskOptions => !CanReviewResults;
    public bool CanExportReport => IsTerminal && (SyncResults is not null || !IsExternal && Evidence is { PassCount: > 0 });
    internal Task<string> SaveReportAsync(string folder, CancellationToken token = default)
    {
        if (!CanExportReport) throw new InvalidOperationException("This transfer has no finished report.");
        if (SyncResults is not null) return SyncResults.ExportAsync(folder, token);
        return Evidence!.ExportAsync(folder, this, token);
    }

    public void SetReport(TransferEvidence report)
    {
        Evidence = report;
        OnPropertyChanged(nameof(CanExportReport));
        OnPropertyChanged(nameof(CanReviewResults));
        OnPropertyChanged(nameof(ShowTaskOptions));
    }

    /// <summary>Summary of approved metadata omissions across committed copies and moves.</summary>
    public string StreamWarning
    {
        get => _streamWarning;
        set => SetProperty(ref _streamWarning, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(StatusDetailText));
            }
        }
    }

    public string Title
    {
        get
        {
            if (_externalTitle is not null)
            {
                return _externalTitle;
            }

            var verb = Move ? "Move" : "Copy";
            var noun = Sources.Length == 1 ? "item" : "items";
            return $"{verb} {Math.Max(Sources.Length, 1)} {noun}";
        }
    }

    public string RouteText => IsExternal ? Destination : $"{Context.Source} -> {Destination}";

    public string StatusLabel => Status switch
    {
        TransferOperationStatus.Queued when IsPaused => "Paused in queue",
        TransferOperationStatus.Queued when IsWaitingForDestination => "Waiting",
        TransferOperationStatus.Queued => "Queued",
        TransferOperationStatus.Running when IsPaused => "Paused",
        TransferOperationStatus.Running when IsWaitingForDrive => "Waiting for drive",
        TransferOperationStatus.Running => "Running",
        TransferOperationStatus.Cancelling => "Cancelling",
        TransferOperationStatus.Completed => "Complete",
        TransferOperationStatus.Cancelled => "Cancelled",
        TransferOperationStatus.Failed when RequiresReview => "Needs review",
        TransferOperationStatus.Failed => "Failed",
        TransferOperationStatus.Skipped => "Skipped",
        _ => "Queued",
    };

    public string StatusDetailText =>
        Status == TransferOperationStatus.Failed && !string.IsNullOrWhiteSpace(ErrorMessage)
            ? ErrorMessage
            : Status == TransferOperationStatus.Running
                ? RunningStatusDetailText()
                : SummaryText;

    public bool CanCancel => Status is TransferOperationStatus.Queued or TransferOperationStatus.Running;

    /// <summary>
    /// Sync has its own controller because it runs multiple passes.
    /// </summary>
    internal SyncControl? Sync { get; set; }
    private SyncPlan? _syncPlan;
    internal bool UsesTransferQueue => !IsExternal || _syncPlan is not null;

    internal void OwnSync(SyncPlan plan, SyncControl control)
    {
        Sync = control;
        _syncPlan = plan;
        _pathScope = plan.TransferScope();
        HasTransferActivity = true;
    }

    public bool CanPause => Status == TransferOperationStatus.Queued && UsesTransferQueue ||
        Status == TransferOperationStatus.Running && (Sync is not null || (!IsExternal || IsComparison) && _passReported);

    /// <summary>
    /// The row of a comparison: the file service runs it as a task of its own, so it can be paused, which the
    /// row of a plugin's work cannot.
    /// </summary>
    public bool IsComparison { get; internal set; }

    public string PauseLabel => IsPaused ? "Resume" : "Pause";

    /// <summary>The icon beside <see cref="PauseLabel"/>: Pause, or Play for Resume.</summary>
    public string PauseGlyph => IsPaused ? "\uE768" : "\uE769";

    /// <summary>
    /// The per-task Options button. Only the service's local engine reads <c>transfer.overrides.v1</c>, so an external
    /// row (a plugin or archive-engine row) never offers it; a remote transfer's settings live in its plugin.
    /// </summary>
    public bool CanChangeOptions => CanCancel && !IsExternal;

    public bool IsTerminal => Status is
        TransferOperationStatus.Completed or
        TransferOperationStatus.Cancelled or
        TransferOperationStatus.Failed or
        TransferOperationStatus.Skipped;

    /// <summary>A finished row can be taken out of the list on its own; one still queued or running is cancelled first.</summary>
    public bool CanRemove => IsTerminal && !RequiresReview;

    public bool RequiresReview { get; private set; }
    public bool ShowRetry => !RequiresReview;
    public bool CanReviewHold => RequiresReview && IsTerminal && !RetryPending;
    private string? _reviewDestination;
    internal string ReviewDestination => _reviewDestination ?? Destination;
    internal bool HasReviewItems => Sources.Length != 0 || LeftItems is { Count: > 0 };
    public string ReviewHoldLabel => "Review the uncertain transfer to " + ReviewDestination;
    internal bool AfterHoldReview { get; set; }

    internal IEnumerable<TransferItemRequest> ReviewItems(CancellationToken token)
    {
        foreach (var item in LeftItems ?? Sources.Select(source => new TransferItemRequest
        {
            Source = source,
            Destination = PathRules.JoinPath(Destination, PathRules.Basename(source)),
        }))
        {
            token.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    internal void RequireReview(SyncTransferHold? sync = null)
    {
        if (sync is not null)
        {
            _reviewDestination = sync.Destination;
            RememberInterruptedJob(sync.Saved, sync.Items);
            OnPropertyChanged(nameof(ReviewHoldLabel));
        }
        RequiresReview = true;
        SetErrorMessage(sync is null ? "SumaFile could not confirm the destination. Check both sides before releasing the hold."
            : sync.Message + (sync.SaveError is { } error ? " " + error : ""));
        OnPropertyChanged(nameof(RequiresReview));
        OnPropertyChanged(nameof(ShowRetry));
        OnPropertyChanged(nameof(CanReviewHold));
        OnPropertyChanged(nameof(RemoveTip));
        OnPropertyChanged(nameof(RemoveLabel));
    }

    /// <summary>
    /// The names of this row's buttons for a screen reader, which reads a list of rows: "Cancel" alone, once per
    /// row, would not say which transfer it stops.
    /// </summary>
    public string CancelLabel => "Cancel: " + RowLabel;

    public string RemoveLabel => HasKeptFiles && !RequiresReview
        ? "Remove from the list and delete the kept files: " + RowLabel
        : "Remove from the list: " + RowLabel;

    /// <summary>
    /// What the Remove button's tooltip says. Removing a row deletes the files it kept, and the tooltip is
    /// where that is seen: the button's name is read by a screen reader only.
    /// </summary>
    public string RemoveTip => RequiresReview ? "Review the destination before removing this job" : _keptFiles.Count switch
    {
        0 => "Remove this finished transfer from the list",
        1 => $"Remove this transfer from the list and delete the file it kept ({KeptSize})",
        _ => $"Remove this transfer from the list and delete the {_keptFiles.Count:N0} files it kept ({KeptSize})",
    };

    private string KeptSize =>
        TransferProgressFormatter.FormatBytes(_keptFiles.Aggregate(0UL, (sum, kept) => sum + kept.Bytes));

    /// <summary>
    /// The exact items of the last pass, when it was a pass of exact items and did not finish: each with the
    /// destination and the answer it was given. The row's Retry sends what that pass never started where the
    /// pass was sending it. Null after a pass over a selection, and after a pass that ran to its end.
    /// </summary>
    public IReadOnlyList<TransferItemRequest>? LeftItems { get; private set; }

    /// <summary>
    /// The large files the task kept to be continued, over all its passes: a file that stopped stays on the
    /// drive under its temporary name, and the next transfer of it goes on where it stopped.
    /// </summary>
    public IReadOnlyList<TransferKept> KeptFiles => _keptFiles;

    public bool HasKeptFiles => _keptFiles.Count > 0;

    /// <summary>"2 files can be continued (3 GB kept)", or empty when the task kept nothing.</summary>
    public string KeptText => TransferKeptFiles.Summary(
        _keptFiles.Count,
        _keptFiles.Aggregate(0UL, (sum, kept) => sum + kept.Bytes));

    /// <summary>
    /// The row's Retry button. A task that failed, or that the file service stopped, is started again with
    /// what is left of it. So is one that finished while files of it are kept: the user let them go, and can
    /// still have them. A cancelled task kept nothing, and a plugin's own work is not the file service's.
    /// </summary>
    public bool CanRetry => !IsExternal && !RetryPending && !RequiresReview
        && (Status == TransferOperationStatus.Failed
            || (Status is TransferOperationStatus.Completed or TransferOperationStatus.Skipped && HasKeptFiles));

    internal TransferTarget? ChosenFolder { get; set; }

    // A queued transfer can fail before its source list finishes saving. Wait
    // for the writer to release the lease before offering to reclaim that job.
    private bool _retryPending;
    internal bool RetryPending
    {
        get => _retryPending;
        set
        {
            if (_retryPending == value) return;
            _retryPending = value;
            if (IsTerminal)
            {
                OnPropertyChanged(nameof(CanRetry));
                OnPropertyChanged(nameof(CanReviewHold));
            }
        }
    }

    internal bool InterruptedBeforeStart { get; set; }
    internal SavedTransfer? SavedRetry { get; private set; }

    internal void RememberInterruptedJob(SavedTransfer? job, TransferItemRequest[]? items)
    {
        SavedRetry = job;
        if (job is not null || items is null) return;
        // Saving failed. Keep every in-memory target, including the ones
        // without a partial file, but ask again before any destructive action.
        LeftPending = Sources;
        LeftItems = items.Select(item => new TransferItemRequest
        {
            Source = item.Source, Destination = item.Destination, Action = "error",
        }).ToArray();
    }

    public string RetryLabel => "Retry: " + RowLabel;

    /// <summary>The files the last pass reported as failed and the user did not retry.</summary>
    public IReadOnlyList<TransferFailure> LeftFailed { get; private set; } = [];

    /// <summary>The selected items the last pass never started.</summary>
    public IReadOnlyList<string> LeftPending { get; private set; } = [];

    /// <summary>
    /// The task ended because the queue was reset (SumaFile is closing, or its file service went away), not
    /// because the user cancelled it. Its status is Cancelled all the same; what it kept is not deleted.
    /// </summary>
    public bool EndedByReset { get; private set; }

    internal void MarkReset() => EndedByReset = true;

    /// <summary>Tells the queue that what the row kept changed: Clear completed leaves a row with kept files.</summary>
    internal Action<TransferOperationViewModel>? KeptChanged { get; set; }

    /// <summary>
    /// Adds what a pass kept. A file that an earlier pass kept too is the same file, with what it has now.
    /// </summary>
    public void NoteKept(IEnumerable<TransferKept> kept)
    {
        ArgumentNullException.ThrowIfNull(kept);
        var changed = false;
        foreach (var file in kept)
        {
            if (string.IsNullOrWhiteSpace(file.Destination))
            {
                continue;
            }

            _keptFiles.RemoveAll(known => PathRules.PathsEqual(known.Destination, file.Destination));
            _keptFiles.Add(file);
            changed = true;
        }

        if (changed)
        {
            RaiseKeptChanged();
        }
    }

    /// <summary>
    /// Forgets the kept files that are at one of <paramref name="destinations"/> or below it: a later pass
    /// transferred them, or they were deleted.
    /// </summary>
    public void ForgetKept(IEnumerable<string> destinations)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        var gone = destinations.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        if (_keptFiles.RemoveAll(kept => gone.Any(path => PathRules.PathContains(path, kept.Destination))) > 0)
        {
            RaiseKeptChanged();
        }
    }

    /// <summary>Remembers what the last pass left undone, for the row's Retry.</summary>
    public void NoteLeft(IEnumerable<TransferFailure> failed, IEnumerable<string> pending)
    {
        LeftFailed = [.. failed];
        LeftPending = [.. pending];
    }

    /// <summary>
    /// A pass ran to its end: everything it was given is at its destination, so what the task had kept at
    /// those destinations, or below them, is kept no longer, and nothing is left of the pass.
    /// </summary>
    public void NotePassDone(IEnumerable<TransferResult> transferred)
    {
        ArgumentNullException.ThrowIfNull(transferred);
        ForgetKept(transferred.Select(result => result.Destination));
        NoteLeft([], []);
        LeftItems = null;
    }

    /// <summary>
    /// A pass ended with files it did not transfer. What it says arrived is kept no longer; what it kept is
    /// added; and its failed files, the selected items it never started and its exact items
    /// (<paramref name="items"/>; null for a pass over a selection) are remembered for Retry. A file the stop
    /// interrupted is not a failed file: its selection is pending.
    /// <para>
    /// Nothing else is forgotten. A pass names the kept files its own failures left, not the ones it was given
    /// and never reached (the drive was full, or a source could not be opened): those are on the drive as they
    /// were, and the row must go on knowing them, or Cancel and Remove would delete nothing. A kept file the
    /// pass started again and lost stays listed until the next pass or Remove, which costs nothing.
    /// </para>
    /// </summary>
    public void NotePassLeft(IReadOnlyList<TransferItemRequest>? items, TransferBatchOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        // A folder merged in part names the files it put there: only those are done. Forgotten with the whole
        // folder, a kept file the pass never reached was left behind by Cancel and Remove.
        ForgetKept(outcome.Committed.SelectMany(result => result.Changes is { } changes
            ? changes.Files.Select(file => PathRules.JoinPath(result.Destination, file))
            : [result.Destination]));
        NoteKept(outcome.KeptFiles);
        NoteLeft(
            outcome.Failed.Where(failure =>
                !string.Equals(failure.Kind, "cancelled", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(failure.Source)),
            outcome.Pending);
        LeftItems = items;
    }

    private void RaiseKeptChanged()
    {
        OnPropertyChanged(nameof(KeptFiles));
        OnPropertyChanged(nameof(HasKeptFiles));
        OnPropertyChanged(nameof(KeptText));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(RemoveLabel));
        OnPropertyChanged(nameof(RemoveTip));
        OnPropertyChanged(nameof(CurrentItemSuffix));
        OnPropertyChanged(nameof(CurrentItemLine));
        KeptChanged?.Invoke(this);
    }

    public string OptionsLabel => "Transfer options for: " + RowLabel;

    public string PauseAutomationName => (IsPaused ? "Resume: " : "Pause: ") + RowLabel;

    private string RowLabel => IsExternal || string.IsNullOrWhiteSpace(Destination) ? Title : $"{Title} to {Destination}";

    internal CancellationToken CancellationToken => _cts.Token;

    internal Task<TransferOperationStatus> RunAsync() =>
        (_runner ?? throw new InvalidOperationException("This operation has ended."))(this, _cts.Token);

    public void SetOperationId(string operationId)
    {
        if (_operationId is not null
            && !string.Equals(_operationId, operationId, StringComparison.Ordinal))
        {
            _rateTracker.Reset();
            // The new pass has listed no file yet.
            _saving = TransferSaving.None;
        }

        if (!string.Equals(_operationId, operationId, StringComparison.Ordinal))
        {
            // A new pass is a new task for the file service: it has not begun, and it is not paused.
            SetPassReported(false);
            IsPaused = false;
            IsWaitingForDrive = false;
        }

        OperationId = operationId;
    }

    /// <summary>
    /// A pass of the task ended and the next has not begun: the file service has no task to pause now. The row
    /// stays as it is (running, while the user is asked about failed files), with its Pause button off.
    /// </summary>
    public void PassEnded()
    {
        SetPassReported(false);
        IsPaused = false;
        IsWaitingForDrive = false;
    }

    private void SetPassReported(bool reported)
    {
        if (_passReported != reported)
        {
            _passReported = reported;
            OnPropertyChanged(nameof(CanPause));
        }
    }

    /// <summary>
    /// Marks the row as paused or running again: from the file service's answer to the button, and from what the
    /// task then reports. A queued row can also be held before it starts.
    /// </summary>
    internal void SetPaused(bool paused)
    {
        paused &= Status is TransferOperationStatus.Running or TransferOperationStatus.Queued;
        if (paused)
        {
            SpeedText = "";
            EtaText = "";
        }

        IsPaused = paused;
    }

    public void SetErrorMessage(string message)
    {
        ErrorMessage = message;
    }

    public void ApplyProgress(ProgressUpdate update)
    {
        if (IsTerminal)
        {
            return;
        }

        if (OperationId is not null
            && !string.Equals(update.OperationId, OperationId, StringComparison.Ordinal))
        {
            return;
        }

        if (OperationId is null && !string.IsNullOrWhiteSpace(update.OperationId))
        {
            OperationId = update.OperationId;
        }

        if (!string.IsNullOrWhiteSpace(update.Error))
        {
            ErrorMessage = update.Error;
        }

        if (update.Status is "running" or "finalizing" or "paused" or "waiting")
        {
            SetPassReported(true);
            SetPaused(update.Status == "paused");
            IsWaitingForDrive = update.Status == "waiting" && Status == TransferOperationStatus.Running;
        }

        if (IsComparison)
        {
            // A comparison does not know how much there is in all: the row says what has been read, with a
            // bar that shows work and no share, and names the folder being read.
            IsIndeterminate = true;
            ProgressPercent = 0;
            PercentText = "";
            SummaryText = TransferComparisonText.Reading(update);
            SetCurrentItem(
                string.IsNullOrWhiteSpace(update.CurrentItem) ? Title : PathRules.Basename(update.CurrentItem),
                isFile: false);
            SpeedText = "";
            EtaText = "";
            return;
        }

        // TransferProgressAccumulator carries this counter across retry passes.
        BytesWritten = Math.Max(BytesWritten, update.Transferred);
        var display = _rateTracker.Format(Context, update, _saving);
        IsIndeterminate = display.IsIndeterminate;
        ProgressPercent = display.ProgressPercent;
        PercentText = display.Percent;
        SummaryText = display.Summary;
        // A task that waits for a drive names the drive there, not a file.
        SetCurrentItem(
            display.CurrentItemName,
            isFile: !string.IsNullOrWhiteSpace(update.CurrentItem) && update.Status != "waiting");
        SpeedText = update.Status is "running" or "finalizing" ? display.Speed : "";
        EtaText = update.Status is "running" or "finalizing" ? display.Eta : "";
    }

    /// <summary>Measure large copies as they stream, while retaining the count of fully handled actions.</summary>
    public void ApplySyncProgress(SyncProgress progress)
    {
        if (IsTerminal) return;
        ApplyExternalProgress(progress.Done, progress.Total, progress.Detail, progress.Transferred);
        if (progress.PlannedBytes == 0 || progress.Done >= progress.Total) return;
        // The last file must still be verified and published, and there
        // may be reviewed deletions to carry out after the last byte.
        var planned = Math.Max(progress.PlannedBytes, progress.CopiedBytes);
        ProgressPercent = Math.Min(99, TransferProgressFormatter.Percent(progress.CopiedBytes, planned));
        PercentText = $"{ProgressPercent:0}%";
        SummaryText = $"{EntryPresentation.FormatFileSize(progress.CopiedBytes)} of {EntryPresentation.FormatFileSize(planned)}" +
            $" · {progress.Done:N0} of {progress.Total:N0} done";
    }

    /// <summary>Progress of an external operation, in its own units rather than bytes.</summary>
    public void ApplyExternalProgress(long current, long total, string? detail, ulong? transferred = null)
    {
        if (IsTerminal)
        {
            return;
        }

        if (transferred is { } bytes)
        {
            HasTransferActivity = true;
            BytesWritten = Math.Max(BytesWritten, bytes);
            var display = _rateTracker.Format(Context, new ProgressUpdate
            {
                Transferred = BytesWritten, Current = BytesWritten, Status = IsPaused ? "paused" : "running",
            });
            SpeedText = IsPaused ? "" : display.Speed;
        }
        var bounded = total > 0 ? Math.Clamp(current, 0, total) : Math.Max(current, 0);
        IsIndeterminate = total <= 0;
        ProgressPercent = total > 0 ? TransferProgressFormatter.Percent((ulong)bounded, (ulong)total) : 0;
        PercentText = total > 0 ? $"{ProgressPercent:0}%" : "";
        SummaryText = total > 0 ? $"{bounded:N0} of {total:N0}" : bounded > 0 ? $"{bounded:N0} done" : "Working";
        SetCurrentItem(string.IsNullOrWhiteSpace(detail) ? Title : detail, isFile: false);
    }

    /// <param name="waitingForDestination">A running task uses an overlapping source or destination.</param>
    /// <param name="busyDrive">The name of a drive of the task that has no room for another task now, if one has none.</param>
    /// <param name="serviceIsFull">The file service holds as many tasks as it takes, paused ones included.</param>
    internal void MarkQueued(bool waitingForDestination, string? busyDrive = null, bool serviceIsFull = false)
    {
        Status = TransferOperationStatus.Queued;
        IsWaitingForDestination = !IsPaused && waitingForDestination;
        IsIndeterminate = !IsPaused;
        PercentText = "";
        SpeedText = "";
        EtaText = "";
        if (IsPaused)
        {
            SummaryText = "Paused before starting";
            SetCurrentItem("Resume to return this transfer to the queue", isFile: false);
            return;
        }
        var waitsForDrive = !waitingForDestination && !string.IsNullOrWhiteSpace(busyDrive);
        SummaryText = waitingForDestination
            ? "Waiting for another transfer to finish"
            : waitsForDrive ? $"Queued behind another transfer on {busyDrive}"
            : Drives is null ? "Checking transfer drives…"
            : serviceIsFull ? "Waiting for a running or paused transfer to end"
            : "Waiting to start";
        SetCurrentItem(
            waitingForDestination ? "Source or destination busy" : waitsForDrive ? "Drive busy" : "Preparing transfer",
            isFile: false);
    }

    internal void MarkRunning()
    {
        IsWaitingForDestination = false;
        SetPassReported(false);
        IsPaused = false;
        IsWaitingForDrive = false;
        Status = TransferOperationStatus.Running;
        IsIndeterminate = true;
        PercentText = "";
        SpeedText = "";
        EtaText = "";
        _rateTracker.Reset();
        _saving = TransferSaving.None;
        SummaryText = "Starting transfer";
        SetCurrentItem("Preparing transfer", isFile: false);
    }

    internal void MarkCancelling()
    {
        if (IsTerminal)
        {
            return;
        }

        _cts.Cancel();
        IsWaitingForDestination = false;
        Status = TransferOperationStatus.Cancelling;
        IsPaused = false;
        IsWaitingForDrive = false;
        IsIndeterminate = true;
        PercentText = "";
        SpeedText = "";
        EtaText = "";
        SummaryText = "Stopping transfer safely";
        SetCurrentItem("Cancelling transfer", isFile: false);
    }

    internal void Complete(TransferOperationStatus status)
    {
        ActiveFiles.Clear();
        ActiveFolders.Clear();
        SetActiveFileCount(0);
        _saving = TransferSaving.None;
        TuningText = "";
        IsWaitingForDestination = false;
        _pathScope = null;
        if (_syncPlan is { } plan)
        {
            // A cancelled queued job never enters its runner. Close the pair
            // lease here in both cases so it can immediately be compared again.
            SyncResults = plan.Results;
            plan.Dispose();
            _syncPlan = null;
        }
        var awaitingDrives = Status == TransferOperationStatus.Queued && Drives is null;
        Status = status;
        // The resolver may complete synchronously on cancellation. Let it
        // observe a terminal operation so it cannot restart the queue on close.
        if (awaitingDrives) _cts.Cancel();
        IsPaused = false;
        IsWaitingForDrive = false;
        SpeedText = "";
        EtaText = "";
        switch (status)
        {
            case TransferOperationStatus.Completed:
                ProgressPercent = 100;
                PercentText = "100%";
                SummaryText = "Transfer complete";
                SetCurrentItem("Transfer complete", isFile: false);
                IsIndeterminate = false;
                break;
            case TransferOperationStatus.Cancelled:
                PercentText = "";
                SummaryText = "Transfer cancelled";
                SetCurrentItem("Cancelled", isFile: false);
                IsIndeterminate = false;
                break;
            case TransferOperationStatus.Failed:
                PercentText = "";
                SummaryText = string.IsNullOrWhiteSpace(ErrorMessage)
                    ? "Transfer failed"
                    : ErrorMessage;
                SetCurrentItem(RequiresReview ? "Check both folders before resuming" : "Transfer failed", isFile: false);
                IsIndeterminate = false;
                break;
            case TransferOperationStatus.Skipped:
                ProgressPercent = 100;
                PercentText = "100%";
                SummaryText = "Transfer skipped";
                SetCurrentItem("Skipped", isFile: false);
                IsIndeterminate = false;
                break;
        }

        if (!RequiresReview && SyncResults is { } results)
        {
            SummaryText = results.Totals.Summary;
            TuningText = results.Totals.Recovery;
            if (results.Totals.Unconfirmed > 0)
                TuningText = (TuningText.Length == 0 ? "" : TuningText + ". ") + "Compare again to check unconfirmed items.";
            SetCurrentItem($"Sync {results.Status.ToString().ToLowerInvariant()}", isFile: false);
        }
        // A completed row may remain visible for hours. Release the running
        // operation, including any large selection, plan and review callback.
        _runner = null;
        Sync = null;
        _completion.TrySetResult(status);
        _cts.Dispose();
    }

    internal void CancelToken()
    {
        if (!IsTerminal)
        {
            _cts.Cancel();
        }
    }

    internal async Task PreparePathsAsync()
    {
        var paths = await Task.Run(() => new TransferPathScope(Sources, Destination, Move), CancellationToken);
        if (!IsTerminal) _pathScope = paths;
    }

    private TransferPathScope Paths => _pathScope ??= new(Sources, Destination, Move);

    internal bool DestinationOverlaps(TransferOperationViewModel other) =>
        UsesTransferQueue && other.UsesTransferQueue && Paths.Overlaps(other.Paths);

    private void RaiseStatusDerivedProperties()
    {
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusDetailText));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(PauseLabel));
        OnPropertyChanged(nameof(PauseGlyph));
        OnPropertyChanged(nameof(PauseAutomationName));
        OnPropertyChanged(nameof(CanChangeOptions));
        OnPropertyChanged(nameof(IsTerminal));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanReviewHold));
        OnPropertyChanged(nameof(CanExportReport));
        OnPropertyChanged(nameof(CanReviewResults));
        OnPropertyChanged(nameof(ShowTaskOptions));
        OnPropertyChanged(nameof(CanRetry));
        if (HasKeptFiles)
        {
            // A row that ends says what it kept beside how it ended.
            OnPropertyChanged(nameof(CurrentItemSuffix));
            OnPropertyChanged(nameof(CurrentItemLine));
        }
    }

    private string RunningStatusDetailText()
    {
        var parts = new List<string> { SummaryText };
        if (!string.IsNullOrWhiteSpace(SpeedText))
        {
            parts.Add(SpeedText);
        }

        if (!string.IsNullOrWhiteSpace(EtaText))
        {
            parts.Add(EtaText);
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Describes where a transfer's sources come from: their shared parent folder, or
    /// "Multiple locations" when they have more than one.
    /// </summary>
    public static string DescribeSource(IReadOnlyList<string> sources)
    {
        if (sources.Count == 0)
        {
            return "";
        }

        ReadOnlySpan<char> first = default;
        foreach (string path in sources)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var parent = Path.GetDirectoryName(path.AsSpan().TrimEnd("\\/"));
            if (parent.IsWhiteSpace()) parent = path;
            if (first.IsEmpty) first = parent;
            else if (!first.Equals(parent, StringComparison.OrdinalIgnoreCase)) return "Multiple locations";
        }
        return first.IsEmpty ? "Multiple locations" : first.ToString();
    }
}

public sealed class ActiveTransferFile(string path) : ObservableObject
{
    // Either separator on any platform: the service sends Windows paths, and the tests run on Linux as well.
    private readonly int _nameStart = path.LastIndexOfAny(['\\', '/']) + 1;
    private string _progress = "Starting";
    // The bytes the file had at its last update, and since when it has been flushed without a byte more.
    private ulong? _current;
    private DateTimeOffset? _savingSince;
    public string Path { get; } = path;
    public string Name => Path[_nameStart..];
    /// <summary>The source folder with its trailing separator; empty for a bare name.</summary>
    public string Folder => Path[.._nameStart];
    public string Progress { get => _progress; private set => SetProperty(ref _progress, value); }

    public void Update(ActiveFile file) => Update(file, DateTimeOffset.UtcNow);

    /// <summary>
    /// The file's bytes, or "Saving to disk" once every update for
    /// <see cref="TransferProgressRateTracker.SavingSeconds"/> has found it being flushed with its bytes where
    /// they were. A large file is flushed a step at a time while it is written, many times a second on a drive
    /// slower than the source: its bytes move between those flushes, and the line keeps showing them.
    /// </summary>
    public void Update(ActiveFile file, DateTimeOffset now)
    {
        if (!file.Saving || _current != file.Current)
        {
            _savingSince = null;
        }
        else
        {
            _savingSince ??= now;
        }

        _current = file.Current;
        var saving = _savingSince is { } since
            && (now - since).TotalSeconds >= TransferProgressRateTracker.SavingSeconds;
        Progress = file.Total == 0 ? "Finishing"
            : saving ? TransferProgressFormatter.SavingText
            : $"{TransferProgressFormatter.FormatBytes(file.Current)} / {TransferProgressFormatter.FormatBytes(file.Total)}";
    }
}

/// <summary>One source folder and the files being copied from it, names in order.</summary>
public sealed class ActiveTransferFolder(string folder)
{
    public string Folder { get; } = folder;
    public ObservableCollection<ActiveTransferFile> Files { get; } = [];

    /// <summary>Brings <see cref="Files"/> to the given rows without replacing the rows that stay.</summary>
    internal void Sync(IEnumerable<ActiveTransferFile> files)
    {
        var sorted = files
            .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(file => file.Path, StringComparer.Ordinal)
            .ToList();
        for (var i = Files.Count - 1; i >= 0; i--)
        {
            if (!sorted.Contains(Files[i])) Files.RemoveAt(i);
        }

        for (var i = 0; i < sorted.Count; i++)
        {
            if (i < Files.Count && ReferenceEquals(Files[i], sorted[i])) continue;
            var at = Files.IndexOf(sorted[i]);
            if (at >= 0) Files.Move(at, i);
            else Files.Insert(i, sorted[i]);
        }
    }
}

public sealed class TransferManagerViewModel : ObservableObject
{
    /// <summary>
    /// The most tasks that run at once, whatever their drives. Each drive takes fewer: see
    /// <see cref="TasksAtOnceOn"/>.
    /// </summary>
    public const int DefaultMaxConcurrentTransfers = 4;

    /// <summary>
    /// The most tasks the file service holds at once, paused ones included (its <c>DEFAULT_TRANSFER_PERMITS</c>).
    /// A paused task leaves its place in this queue to the next, but not its place in the service, which would
    /// let a task it is handed beyond this number stand still without a word. The queue hands it none.
    /// </summary>
    public const int ServiceTaskLimit = 8;

    /// <summary>A drive the file service could not name: every task without known drives shares it.</summary>
    private static readonly TransferDrive[] UnknownDrive = [new TransferDrive { Id = "", Kind = "unknown", Name = "" }];
    private static readonly TimeSpan DriveAnswerTimeout = TimeSpan.FromSeconds(5);

    private readonly List<TransferOperationViewModel> _queued = [];
    private readonly List<TransferOperationViewModel> _running = [];
    private bool _pumping;
    private bool _pumpAgain;
    private readonly Func<DateTimeOffset> _now;
    private int _maxConcurrentTransfers = DefaultMaxConcurrentTransfers;
    private int _activeCount;
    private int _queuedCount;
    private int _pausedCount;
    private bool _hasTerminalOperations;

    public TransferManagerViewModel()
        : this(() => DateTimeOffset.UtcNow)
    {
    }

    internal TransferManagerViewModel(Func<DateTimeOffset> now)
    {
        _now = now ?? throw new ArgumentNullException(nameof(now));
    }

    public ObservableCollection<TransferOperationViewModel> Operations { get; } = [];

    /// <summary>
    /// Asks which drives a transfer touches: the file service's <c>transfer_drives</c>. With none set, or when it
    /// fails, a task's drives count as one unknown drive, which takes two tasks: the queue then runs two tasks at
    /// a time, as it did before it knew about drives.
    /// </summary>
    public Func<string[], string, CancellationToken, Task<TransferDrive[]>>? DriveResolver { get; set; }

    /// <summary>
    /// How many tasks a drive takes at once. A hard disk, a removable drive and an optical disc take one: two
    /// tasks make a disk's head travel between them, and a stick or a disc is no faster for a second stream.
    /// Anything else takes two.
    /// </summary>
    public static int TasksAtOnceOn(TransferDrive drive) => drive.Kind is "hdd" or "removable" or "optical" ? 1 : 2;

    public int MaxConcurrentTransfers
    {
        get => _maxConcurrentTransfers;
        set
        {
            var next = Math.Max(1, value);
            if (SetProperty(ref _maxConcurrentTransfers, next))
            {
                PumpQueue();
            }
        }
    }

    public int ActiveCount
    {
        get => _activeCount;
        private set
        {
            if (SetProperty(ref _activeCount, value))
            {
                OnPropertyChanged(nameof(HeaderText));
            }
        }
    }

    public int QueuedCount
    {
        get => _queuedCount;
        private set
        {
            if (SetProperty(ref _queuedCount, value))
            {
                OnPropertyChanged(nameof(HeaderText));
            }
        }
    }

    /// <summary>How many of the running tasks the user paused. They are counted in <see cref="ActiveCount"/>.</summary>
    public int PausedCount
    {
        get => _pausedCount;
        private set
        {
            if (SetProperty(ref _pausedCount, value))
            {
                OnPropertyChanged(nameof(HeaderText));
            }
        }
    }

    private int _heldCount;
    public int HeldCount
    {
        get => _heldCount;
        private set
        {
            if (SetProperty(ref _heldCount, value)) OnPropertyChanged(nameof(HeaderText));
        }
    }

    public bool HasTerminalOperations
    {
        get => _hasTerminalOperations;
        private set => SetProperty(ref _hasTerminalOperations, value);
    }

    public string HeaderText
    {
        get
        {
            if (ActiveCount == 0 && QueuedCount == 0)
            {
                return "No active transfers";
            }

            var active = ActiveCount == 1 ? "1 active" : $"{ActiveCount} active";
            if (PausedCount > 0)
            {
                active += $" ({PausedCount} paused)";
            }

            var queued = QueuedCount == 1 ? "1 queued" : $"{QueuedCount} queued";
            if (HeldCount > 0) queued += $" ({HeldCount} paused)";
            return $"{active}, {queued}";
        }
    }

    public TransferOperationViewModel Enqueue(
        string[] sources,
        string destination,
        bool move,
        TransferOperationRunner runner)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(runner);

        return Schedule(new TransferOperationViewModel(move, sources, destination, runner, _now));
    }

    // A reviewed sync has its own pause and report controls, but consumes
    // the same file service and disks as a normal transfer. It is never
    // automatically replayed after a restart with an old set of decisions.
    internal TransferOperationViewModel EnqueueSync(SyncPlan plan, SyncControl control, TransferOperationRunner runner)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(runner);
        var pair = plan.Pair;
        var operation = new TransferOperationViewModel($"Sync {pair.Name}", $"{pair.Left} ↔ {pair.Right}", runner, _now);
        operation.OwnSync(plan, control);
        return Schedule(operation, [pair.Left], pair.Right);
    }

    private TransferOperationViewModel Schedule(TransferOperationViewModel operation,
        string[]? sources = null, string? destination = null)
    {
        operation.PausedChanged = OnPausedChanged;
        operation.KeptChanged = _ => RefreshCounts();
        Operations.Insert(0, operation);
        _queued.Add(operation);
        if (DriveResolver is not null || operation.Sources.Length > BackgroundPathThreshold)
        {
            _ = ResolveDrivesAsync(operation, DriveResolver, sources, destination);
            // A cached answer can finish (and start the job) inline.
            if (operation.Drives is not null || operation.IsTerminal) return operation;
        }
        else
        {
            operation.Drives = [];
        }

        PumpQueue(operation);
        return operation;
    }

    /// <summary>Attach local drive counters to an external copy without sending server paths to the file service.</summary>
    public void TrackExternalTransfer(TransferOperationViewModel operation, string[] localSources, string localDestination)
    {
        if (!operation.IsExternal) throw new ArgumentException("The transfer queue already tracks this operation.", nameof(operation));
        operation.HasTransferActivity = true;
        if (DriveResolver is { } resolver && !operation.IsTerminal)
            _ = ResolveDrivesAsync(operation, resolver, localSources, localDestination);
    }

    private const int BackgroundPathThreshold = 512;

    private async Task ResolveDrivesAsync(
        TransferOperationViewModel operation,
        Func<string[], string, CancellationToken, Task<TransferDrive[]>>? resolver,
        string[]? sources = null, string? destination = null)
    {
        TransferDrive[] drives;
        try
        {
            // Building a sorted source index for a large selection must not block the UI.
            // Keep Drives null until it is ready so PumpQueue never races this worker.
            if (!operation.IsExternal && operation.Sources.Length > BackgroundPathThreshold)
                await operation.PreparePathsAsync();
            if (operation.IsTerminal) return;

            // Cancel the IPC request on timeout or cancellation. Limit the
            // wait independently in case a provider ignores cancellation.
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(operation.CancellationToken);
            lookup.CancelAfter(DriveAnswerTimeout);
            var result = resolver?.Invoke(sources ?? operation.Sources, destination ?? operation.Destination, lookup.Token)
                ?? Task.FromResult<TransferDrive[]>([]);
            _ = result.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            drives = await result.WaitAsync(lookup.Token) ?? [];
        }
        catch (Exception)
        {
            drives = [];
        }

        if (operation.IsTerminal) return;
        operation.Drives = drives;
        if (operation.UsesTransferQueue)
        {
            PumpQueue(operation);
        }
    }

    /// <summary>The drives a task counts on in the queue: its own, or the one unknown drive.</summary>
    private static TransferDrive[] QueueDrives(TransferOperationViewModel operation) =>
        operation.Drives is { Length: > 0 } drives ? drives : UnknownDrive;

    /// <summary>The first drive of a task that takes no further task now; null when each has room.</summary>
    private TransferDrive? BusyDrive(TransferOperationViewModel operation)
    {
        foreach (var drive in QueueDrives(operation))
        {
            var inUse = 0;
            var limit = TasksAtOnceOn(drive);
            foreach (var running in _running)
            {
                if (!running.UsesTransferQueue || running.IsPaused) continue;
                foreach (var used in QueueDrives(running))
                {
                    if (!string.Equals(used.Id, drive.Id, StringComparison.Ordinal)) continue;
                    if (++inUse >= limit) return drive;
                    break; // A drive used for both input and output still counts once.
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Marks a running transfer as paused, or as running again. A paused task leaves its place to the next one
    /// in the queue; a task that runs again is not made to wait, also when one more task then runs than the
    /// queue starts on its own.
    /// </summary>
    public void SetPaused(TransferOperationViewModel operation, bool paused)
    {
        ArgumentNullException.ThrowIfNull(operation);
        operation.SetPaused(paused);
    }

    /// <summary>
    /// What a row's Pause button does: asks the file service to pause the task, or to let a paused one go on.
    /// The row is paused only when the service says that it paused the task. After a resume the row runs
    /// whatever the answer: a task the service no longer has is not paused either.
    /// </summary>
    public async Task TogglePauseAsync(
        TransferOperationViewModel operation,
        Func<string, CancellationToken, Task<bool>> pause,
        Func<string, CancellationToken, Task<bool>> resume,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentNullException.ThrowIfNull(resume);
        if (operation.Status == TransferOperationStatus.Queued && _queued.Contains(operation))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // No task exists in the service yet. Holding the local queue entry
            // must work even while its drives are still being resolved.
            SetPaused(operation, !operation.IsPaused);
            return;
        }

        if (operation.CanPause && operation.Sync is { } control)
        {
            await control.SetPausedAsync(!operation.IsPaused, cancellationToken);
            SetPaused(operation, control.IsPaused);
            return;
        }

        if (!operation.CanPause || operation.OperationId is not { } operationId)
        {
            return;
        }

        if (operation.IsPaused)
        {
            await resume(operationId, cancellationToken);
            SetPaused(operation, false);
        }
        else if (await pause(operationId, cancellationToken))
        {
            SetPaused(operation, true);
        }
    }

    private void OnPausedChanged(TransferOperationViewModel operation)
    {
        // A reset releases paused rows as they are removed. Never start a
        // different job during the reset, even if a service slot is free.
        if (operation.IsTerminal) return;
        PumpQueue();
    }

    /// <summary>
    /// Adds an operation that is not a file transfer (a plugin's work) as a row with its own title.
    /// It starts at once and does not take one of the <see cref="MaxConcurrentTransfers"/> slots.
    /// </summary>
    public TransferOperationViewModel EnqueueExternal(string title, string detail, TransferOperationRunner runner, SyncControl? sync = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(runner);

        var operation = new TransferOperationViewModel(title, detail, runner, _now) { Sync = sync };
        Operations.Insert(0, operation);
        _running.Add(operation);
        operation.MarkRunning();
        _ = RunOperationAsync(operation);
        RefreshCounts();
        return operation;
    }

    /// <summary>
    /// Adds a comparison as a row with its own title. Like a plugin's work it starts at once and takes none of
    /// the places transfers queue for: it writes nothing. Unlike it, the file service runs it as a task of its
    /// own, so its row can be paused.
    /// </summary>
    public TransferOperationViewModel EnqueueComparison(string title, string detail, TransferOperationRunner runner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(runner);

        var operation = new TransferOperationViewModel(title, detail, runner, _now) { IsComparison = true };
        Operations.Insert(0, operation);
        _running.Add(operation);
        operation.MarkRunning();
        _ = RunOperationAsync(operation);
        RefreshCounts();
        return operation;
    }

    public void Cancel(TransferOperationViewModel operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (operation.IsTerminal)
        {
            return;
        }

        if (_queued.Remove(operation))
        {
            operation.Complete(TransferOperationStatus.Cancelled);
            RefreshCounts();
            PumpQueue();
            return;
        }

        if (_running.Contains(operation))
        {
            operation.MarkCancelling();
            RefreshCounts();
        }
    }

    /// <summary>Takes one finished row out of the list. False, and nothing changes, for a row that is not finished.</summary>
    public bool Remove(TransferOperationViewModel operation) => Remove(operation, out _);

    /// <summary>
    /// Takes one finished row out of the list, and returns the original receipts for the files its task kept
    /// to be continued: with the row gone nothing offers them any more, so whoever removes it deletes them.
    /// </summary>
    public bool Remove(TransferOperationViewModel operation, out TransferKept[] checkpoints)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!operation.CanRemove || !Operations.Remove(operation))
        {
            checkpoints = [];
            return false;
        }

        checkpoints = [.. operation.KeptFiles];
        RefreshCounts();
        return true;
    }

    /// <summary>After explicit review, retire the alert without returning any receipts for deletion.</summary>
    internal void DismissReviewed(TransferOperationViewModel operation)
    {
        if (operation.IsTerminal && operation.RequiresReview && Operations.Remove(operation))
            RefreshCounts();
    }

    /// <summary>
    /// Takes the finished rows out of the list. A row whose task kept files stays: it is where they are
    /// continued or deleted.
    /// </summary>
    public void ClearCompleted()
    {
        // A finished batch can contain thousands of cards. Reset an empty
        // history in one notification. With survivors, preserve the live
        // cards and their expansion state by removing only the other rows.
        if (Operations.Count != 0 && Operations.All(Clears))
            Operations.Clear();
        else
        {
            for (var i = Operations.Count - 1; i >= 0; i--)
                if (Clears(Operations[i])) Operations.RemoveAt(i);
        }

        RefreshCounts();
    }

    private static bool Clears(TransferOperationViewModel operation) => operation.CanRemove && !operation.HasKeptFiles;

    public void Reset()
    {
        foreach (var operation in _queued.ToArray())
        {
            _queued.Remove(operation);
            operation.MarkReset();
            operation.Complete(TransferOperationStatus.Cancelled);
        }

        foreach (var operation in _running.ToArray())
        {
            operation.MarkReset();
            operation.MarkCancelling();
            operation.CancelToken();
        }

        _running.Clear();
        Operations.Clear();
        RefreshCounts();
    }

    /// <summary>What a row that was waiting when the file service restarted says.</summary>
    public const string ServiceRestartedBeforeStart =
        "SumaFile's file service was restarted before this transfer began. Nothing was copied. Retry to run it.";

    /// <summary>
    /// The file service was restarted under the app. Unlike <see cref="Reset"/>, which is for a window that
    /// closes, this keeps the list:
    /// <list type="bullet">
    /// <item>A plugin's row (an FTP or SFTP transfer, a Git operation) and a comparison do not run in the file
    /// service that died. They go on, and are not cancelled.</item>
    /// <item>A transfer of the file service that was running ends by itself: its request fails when the
    /// connection goes. The coordinator preserves its saved job and requires review before another pass.</item>
    /// <item>A transfer of the file service that was waiting is ended as failed here, with
    /// <see cref="ServiceRestartedBeforeStart"/>. Left waiting, it would start against a service that is not
    /// back yet. It can be retried.</item>
    /// <item>Finished rows, with or without kept files, stay.</item>
    /// </list>
    /// Returns how many waiting transfers were ended.
    /// </summary>
    public int ResetForServiceRestart()
    {
        var ended = 0;
        foreach (var operation in _queued.Where(operation => operation.UsesTransferQueue).ToArray())
        {
            _queued.Remove(operation);
            operation.InterruptedBeforeStart = operation.Sync is null;
            operation.SetErrorMessage(operation.Sync is null ? ServiceRestartedBeforeStart :
                "The file service restarted before sync began. Compare the folders again.");
            operation.Complete(TransferOperationStatus.Failed);
            ended++;
        }

        RefreshCounts();
        return ended;
    }

    private async Task RunOperationAsync(TransferOperationViewModel operation)
    {
        TransferOperationStatus status;
        try
        {
            status = await operation.RunAsync();
            if (operation.CancellationToken.IsCancellationRequested
                && status == TransferOperationStatus.Completed)
            {
                status = TransferOperationStatus.Cancelled;
            }
        }
        catch (OperationCanceledException)
        {
            status = TransferOperationStatus.Cancelled;
        }
        catch (SyncTransferHold hold)
        {
            operation.RequireReview(hold);
            status = TransferOperationStatus.Failed;
        }
        catch (Exception exception)
        {
            operation.SetErrorMessage(exception.Message);
            status = TransferOperationStatus.Failed;
        }

        _running.Remove(operation);
        operation.Complete(status);
        PumpQueue();
    }

    private bool OverlapsRunning(TransferOperationViewModel candidate)
    {
        foreach (var running in _running)
            if (candidate.DestinationOverlaps(running)) return true;
        return false;
    }

    private bool Ready(TransferOperationViewModel operation) =>
        !operation.IsPaused && operation.Drives is not null && !OverlapsRunning(operation) && BusyDrive(operation) is null;

    private void ShowWait(TransferOperationViewModel operation)
    {
        var known = !operation.IsPaused && operation.Drives is not null;
        var overlap = known && OverlapsRunning(operation);
        operation.MarkQueued(overlap, known && !overlap ? BusyDrive(operation)?.Name : null, ServiceIsFull);
    }

    // A paused task releases its queue slot but still occupies a service slot.
    private bool HasSlot => !ServiceIsFull &&
        _running.Count(static operation => operation.UsesTransferQueue && !operation.IsPaused) < MaxConcurrentTransfers;

    private void PumpQueue(TransferOperationViewModel? changed = null)
    {
        // A runner may finish or throw before its first await. Drain such
        // completions here instead of nesting another pump for each job.
        if (_pumping)
        {
            _pumpAgain = true;
            return;
        }

        _pumping = true;
        try
        {
            // Adding a blocked job or resolving its drives cannot change the
            // position of any other waiter until something actually starts.
            if (changed is not null && (!HasSlot || !Ready(changed)))
            {
                ShowWait(changed);
                QueuedCount = _queued.Count;
                if (!_pumpAgain) return;
            }

            do
            {
                while (HasSlot && _queued.Count > 0)
                {
                    // Take the first eligible job. A busy drive must not block
                    // later independent transfers on other drives.
                    var index = _queued.FindIndex(Ready);
                    if (index < 0) break;
                    var next = _queued[index];
                    _queued.RemoveAt(index);
                    _running.Add(next);
                    next.MarkRunning();
                    _ = RunOperationAsync(next);
                }

                // Re-check if a UI notification changes the queue while the
                // waiting labels or counts are being published.
                _pumpAgain = false;
                for (var i = 0; i < _queued.Count && !_pumpAgain; i++) ShowWait(_queued[i]);
                RefreshCounts();
            }
            while (_pumpAgain);
        }
        finally { _pumping = false; }
    }

    private bool ServiceIsFull => _running.Count(operation => operation.UsesTransferQueue) >= ServiceTaskLimit;

    private void RefreshCounts()
    {
        ActiveCount = _running.Count;
        QueuedCount = _queued.Count;
        PausedCount = _running.Count(operation => operation.IsPaused);
        HeldCount = _queued.Count(operation => operation.IsPaused);
        // What Clear completed takes out: its button is on while there is such a row.
        HasTerminalOperations = Operations.Any(Clears);
    }
}
