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
    private readonly TransferOperationRunner _runner;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<TransferOperationStatus> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string[] _potentialDestinationPaths;
    private readonly TransferProgressRateTracker _rateTracker;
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
    private readonly List<TransferKept> _keptFiles = [];
    private string _tuningText = "Automatic tuning starts when files are copied";
    public string TuningText { get => _tuningText; private set => SetProperty(ref _tuningText, value); }
    /// <summary>The files being copied now, in the order the service reported them; at most 32 rows.</summary>
    public ObservableCollection<ActiveTransferFile> ActiveFiles { get; } = [];
    /// <summary>The same rows by source folder, folders and names in order, as the Details section lists them.</summary>
    public ObservableCollection<ActiveTransferFolder> ActiveFolders { get; } = [];
    public TransferPolicy? PolicyOverride { get; set; }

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
        foreach (var file in update.ActiveFiles.Take(32))
        {
            var row = ActiveFiles.FirstOrDefault(item => item.Path == file.Path);
            if (row is null) { row = new ActiveTransferFile(file.Path); ActiveFiles.Add(row); }
            row.Update(file);
        }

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
        _potentialDestinationPaths = Sources
            .Select(PathRules.Basename)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => PathRules.JoinPath(destination, name))
            .ToArray();
        _rateTracker = new TransferProgressRateTracker(now);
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
        _potentialDestinationPaths = [];
        _rateTracker = new TransferProgressRateTracker(now);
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
    /// The user paused the task. It is still <see cref="TransferOperationStatus.Running"/>: the file service
    /// keeps its files open where they are, and the queue starts the next task in its place.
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
                return " · " + KeptText;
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
        TransferOperationStatus.Queued when IsWaitingForDestination => "Waiting",
        TransferOperationStatus.Queued => "Queued",
        TransferOperationStatus.Running when IsPaused => "Paused",
        TransferOperationStatus.Running when IsWaitingForDrive => "Waiting for drive",
        TransferOperationStatus.Running => "Running",
        TransferOperationStatus.Cancelling => "Cancelling",
        TransferOperationStatus.Completed => "Complete",
        TransferOperationStatus.Cancelled => "Cancelled",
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
    /// The row's Pause button, which reads Resume while the task is paused. Only a transfer of the file service
    /// can be paused, and only once its pass has reported: before that the service has no task to pause.
    /// </summary>
    public bool CanPause => Status == TransferOperationStatus.Running && (!IsExternal || IsComparison) && _passReported;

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
    public bool CanRemove => IsTerminal;

    /// <summary>
    /// The names of this row's buttons for a screen reader, which reads a list of rows: "Cancel" alone, once per
    /// row, would not say which transfer it stops.
    /// </summary>
    public string CancelLabel => "Cancel: " + RowLabel;

    public string RemoveLabel => HasKeptFiles
        ? "Remove from the list and delete the kept files: " + RowLabel
        : "Remove from the list: " + RowLabel;

    /// <summary>
    /// What the Remove button's tooltip says. Removing a row deletes the files it kept, and the tooltip is
    /// where that is seen: the button's name is read by a screen reader only.
    /// </summary>
    public string RemoveTip => _keptFiles.Count switch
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
    public bool CanRetry => !IsExternal
        && (Status == TransferOperationStatus.Failed
            || (Status is TransferOperationStatus.Completed or TransferOperationStatus.Skipped && HasKeptFiles));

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

    internal Task<TransferOperationStatus> RunAsync() => _runner(this, _cts.Token);

    public void SetOperationId(string operationId)
    {
        if (_operationId is not null
            && !string.Equals(_operationId, operationId, StringComparison.Ordinal))
        {
            _rateTracker.Reset();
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
    /// task then reports. Only a running row is paused.
    /// </summary>
    internal void SetPaused(bool paused)
    {
        paused &= Status == TransferOperationStatus.Running;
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

        var display = _rateTracker.Format(Context, update);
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

    /// <summary>Progress of an external operation, in its own units rather than bytes.</summary>
    public void ApplyExternalProgress(long current, long total, string? detail)
    {
        if (IsTerminal)
        {
            return;
        }

        var bounded = total > 0 ? Math.Clamp(current, 0, total) : Math.Max(current, 0);
        IsIndeterminate = total <= 0;
        ProgressPercent = total > 0 ? TransferProgressFormatter.Percent((ulong)bounded, (ulong)total) : 0;
        PercentText = total > 0 ? $"{ProgressPercent:0}%" : "";
        SummaryText = total > 0 ? $"{bounded:N0} of {total:N0}" : bounded > 0 ? $"{bounded:N0} done" : "Working";
        SetCurrentItem(string.IsNullOrWhiteSpace(detail) ? Title : detail, isFile: false);
    }

    /// <param name="waitingForDestination">A running task writes into the same folder.</param>
    /// <param name="busyDrive">The name of a drive of the task that has no room for another task now, if one has none.</param>
    /// <param name="serviceIsFull">The file service holds as many tasks as it takes, paused ones included.</param>
    internal void MarkQueued(bool waitingForDestination, string? busyDrive = null, bool serviceIsFull = false)
    {
        Status = TransferOperationStatus.Queued;
        IsWaitingForDestination = waitingForDestination;
        IsIndeterminate = true;
        PercentText = "";
        SpeedText = "";
        EtaText = "";
        var waitsForDrive = !waitingForDestination && !string.IsNullOrWhiteSpace(busyDrive);
        SummaryText = waitingForDestination
            ? "Waiting for another transfer to finish"
            : waitsForDrive ? $"Waiting for another transfer on {busyDrive} to finish"
            : serviceIsFull ? "Waiting for a running or paused transfer to end"
            : "Waiting to start";
        SetCurrentItem(
            waitingForDestination ? "Destination busy" : waitsForDrive ? "Drive busy" : "Preparing transfer",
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
        TuningText = "";
        IsWaitingForDestination = false;
        Status = status;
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
                SetCurrentItem("Transfer failed", isFile: false);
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

    internal bool DestinationOverlaps(TransferOperationViewModel other)
    {
        if (IsExternal || other.IsExternal)
        {
            return false;
        }

        if (PathOverlaps(Destination, other.Destination))
        {
            return true;
        }

        foreach (var left in _potentialDestinationPaths)
        {
            foreach (var right in other._potentialDestinationPaths)
            {
                if (PathRules.PathsEqual(left, right))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool PathOverlaps(string left, string right) =>
        PathRules.PathContains(left, right) || PathRules.PathContains(right, left);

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

        var parents = sources
            .Select(SourceParent)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return parents.Length == 1 ? parents[0] : "Multiple locations";
    }

    private static string SourceParent(string source)
    {
        var trimmed = source.TrimEnd(
            System.IO.Path.DirectorySeparatorChar,
            System.IO.Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return source;
        }

        var parent = System.IO.Path.GetDirectoryName(trimmed);
        return string.IsNullOrWhiteSpace(parent) ? source : parent;
    }
}

public sealed class ActiveTransferFile(string path) : ObservableObject
{
    // Either separator on any platform: the service sends Windows paths, and the tests run on Linux as well.
    private readonly int _nameStart = path.LastIndexOfAny(['\\', '/']) + 1;
    private string _progress = "Starting";
    public string Path { get; } = path;
    public string Name => Path[_nameStart..];
    /// <summary>The source folder with its trailing separator; empty for a bare name.</summary>
    public string Folder => Path[.._nameStart];
    public string Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public void Update(ActiveFile file) => Progress = file.Total == 0 ? "Finishing" :
        $"{TransferProgressFormatter.FormatBytes(file.Current)} / {TransferProgressFormatter.FormatBytes(file.Total)}";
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

        var operation = new TransferOperationViewModel(move, sources, destination, runner, _now);
        operation.PausedChanged = OnPausedChanged;
        operation.KeptChanged = _ => RefreshCounts();
        Operations.Insert(0, operation);
        _queued.Add(operation);
        if (DriveResolver is { } resolver)
        {
            // The task starts when its drives are known, which takes one request to the file service.
            _ = ResolveDrivesAsync(operation, resolver);
        }
        else
        {
            operation.Drives = [];
        }

        PumpQueue();
        return operation;
    }

    private async Task ResolveDrivesAsync(
        TransferOperationViewModel operation,
        Func<string[], string, CancellationToken, Task<TransferDrive[]>> resolver)
    {
        TransferDrive[] drives;
        try
        {
            // Not waited for longer than this: a service that does not answer must not keep a task queued.
            drives = await resolver(operation.Sources, operation.Destination, CancellationToken.None)
                .WaitAsync(DriveAnswerTimeout) ?? [];
        }
        catch (Exception)
        {
            drives = [];
        }

        operation.Drives = drives;
        if (!operation.IsTerminal)
        {
            PumpQueue();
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
            var inUse = _running.Count(running => !running.IsExternal && !running.IsPaused
                && QueueDrives(running).Any(used => string.Equals(used.Id, drive.Id, StringComparison.Ordinal)));
            if (inUse >= TasksAtOnceOn(drive))
            {
                return drive;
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
        RefreshCounts();
        PumpQueue();
    }

    /// <summary>
    /// Adds an operation that is not a file transfer (a plugin's work) as a row with its own title.
    /// It starts at once and does not take one of the <see cref="MaxConcurrentTransfers"/> slots.
    /// </summary>
    public TransferOperationViewModel EnqueueExternal(string title, string detail, TransferOperationRunner runner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(runner);

        var operation = new TransferOperationViewModel(title, detail, runner, _now);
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
    /// Takes one finished row out of the list, and answers the destinations of the large files its task kept
    /// to be continued: with the row gone nothing offers them any more, so whoever removes it deletes them.
    /// </summary>
    public bool Remove(TransferOperationViewModel operation, out string[] keptDestinations)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!operation.IsTerminal || !Operations.Remove(operation))
        {
            keptDestinations = [];
            return false;
        }

        keptDestinations = [.. operation.KeptFiles.Select(kept => kept.Destination)];
        RefreshCounts();
        return true;
    }

    /// <summary>
    /// Takes the finished rows out of the list. A row whose task kept files stays: it is where they are
    /// continued or deleted.
    /// </summary>
    public void ClearCompleted()
    {
        foreach (var operation in Operations.Where(Clears).ToArray())
        {
            Operations.Remove(operation);
        }

        RefreshCounts();
    }

    private static bool Clears(TransferOperationViewModel operation) => operation.IsTerminal && !operation.HasKeptFiles;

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
        catch (Exception exception)
        {
            operation.SetErrorMessage(exception.Message);
            status = TransferOperationStatus.Failed;
        }

        _running.Remove(operation);
        operation.Complete(status);
        RefreshCounts();
        PumpQueue();
    }

    private void PumpQueue()
    {
        RefreshQueuedDestinationState();
        // A paused task takes no place: the next one starts while it waits. It keeps its place in the file
        // service, though, which holds no more than ServiceTaskLimit tasks.
        while (_running.Count(operation => !operation.IsExternal && !operation.IsPaused) < MaxConcurrentTransfers
            && !ServiceIsFull)
        {
            // The first task whose drives are known and have room. A later task on other drives does not wait
            // behind one that waits for its drive.
            var next = _queued.FirstOrDefault(operation => operation.Drives is not null
                && !_running.Any(operation.DestinationOverlaps)
                && BusyDrive(operation) is null);
            if (next is null)
            {
                break;
            }

            _queued.Remove(next);
            _running.Add(next);
            next.MarkRunning();
            _ = RunOperationAsync(next);
            RefreshQueuedDestinationState();
        }

        RefreshCounts();
    }

    private void RefreshQueuedDestinationState()
    {
        foreach (var operation in _queued)
        {
            operation.MarkQueued(
                _running.Any(operation.DestinationOverlaps),
                operation.Drives is null ? null : BusyDrive(operation)?.Name,
                ServiceIsFull);
        }
    }

    private bool ServiceIsFull => _running.Count(operation => !operation.IsExternal) >= ServiceTaskLimit;

    private void RefreshCounts()
    {
        ActiveCount = _running.Count;
        QueuedCount = _queued.Count;
        PausedCount = _running.Count(operation => operation.IsPaused);
        // What Clear completed takes out: its button is on while there is such a row.
        HasTerminalOperations = Operations.Any(Clears);
    }
}
