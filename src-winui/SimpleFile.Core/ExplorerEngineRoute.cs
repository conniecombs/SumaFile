using SimpleFile.Ipc;

namespace SimpleFile.Core;

// This is a second client of the existing engine. It never launches a writer,
// thaws admission, owns an ordinary queue ticket or retries a submit.
internal sealed partial class ExplorerEngineRoute : IDisposable
{
    private readonly PilotGeneration _build;
    private readonly PilotExplorerParticipant _participant;
    private readonly string _profile;
    private readonly string _identity;
    private readonly string _epoch;
    private readonly int _engine;
    private readonly string _input;
    internal string Input => _input;
    internal string Output { get; }
    internal WorkspaceLayout InitialLayout => new()
    {
        DualPaneEnabled = true, Primary = new() { Path = _input }, Secondary = new() { Path = Output },
    };

    internal ExplorerEngineRoute(string root, string profile)
    {
        _profile = profile;
        _identity = PilotEndpoint.Identity(profile);
        var workspace = Path.GetDirectoryName(profile)!;
        _input = Path.Combine(workspace, "input");
        Output = Path.Combine(workspace, "output");
        _build = new PilotGeneration(root);
        try
        {
            RequireOwner();
            var record = PilotEndpoint.Read(profile, _build.Digest);
            if (record is not { Retired: false, Epoch.Length: > 0 })
                throw new IOException("Start the engine desktop before opening Explorer.");
            using var process = record.OpenEngine(root) ?? throw new IOException("The copy engine exited.");
            _epoch = record.Epoch;
            _engine = process.Id;
            _participant = PilotExplorerParticipant.Join(profile, _build, record);
        }
        catch { _build.Dispose(); throw; }
    }

    private void RequireOwner()
    {
        if (PilotEndpoint.Identity(_profile) != _identity ||
            PilotUiLifetime.Status(_profile) is not { Running: true, SafeMode: false, ManualOnly: false })
            throw new IOException("The original copy workspace must be open and writable.");
    }

    internal IDisposable HoldFolder(string path)
    {
        if (!LocalCopyScope.IsFolder(Input, path) && !LocalCopyScope.IsFolder(Output, path))
            throw new InvalidOperationException("Choose a folder inside the engine workspace.");
        return LocalCopyScope.Hold(_profile, path);
    }

    internal TransferOperationViewModel Enqueue(TransferManagerViewModel manager, string[] sources,
        string destination, bool move, bool fresh, TransferTarget? chosen)
    {
        // Check exact lexical form before any probing, including drive resolution.
        if (!fresh || move || sources.Length != 1 || chosen is not null && chosen.Path != destination ||
            !LocalCopyScope.Accepts(Input, Output, sources[0], destination))
            throw new InvalidOperationException("Choose one file under input and an existing folder under output.");
        var source = sources[0];
        return manager.EnqueueEngineCopy(source, destination, (row, ct) => RunAsync(row, source, destination, chosen, ct));
    }

    private async Task<TransferOperationStatus> RunAsync(TransferOperationViewModel row, string source, string folder,
        TransferTarget? chosen, CancellationToken ct)
    {
        var name = Path.GetFileName(source);
        var destination = Path.Combine(folder, name);
        Guid operation = default;
        var progress = new Progress<LocalCopyProgress>(sample =>
        {
            if (!row.IsTerminal && !row.EndedByReset)
                row.ApplyExternalProgress(sample.BytesTransferred, sample.TotalBytes,
                    $"{name} · Controls in the copy window", (ulong)sample.BytesTransferred);
        });
        row.ApplyExternalProgress(0, 0, "Connecting to the copy engine");
        try
        {
            // Keep the UI dispatcher free during handle checks, generation
            // pinning, proposal creation and durable receipt projection.
            var receipt = await Task.Run(async () =>
            {
                using var participant = _participant.Hold();
                RequireOwner();
                await using var session = await PilotRuntime.ConnectAsync(_build.Root, _profile, ct);
                if (session.EngineId != _engine || session.Epoch != _epoch)
                    throw new IOException("The copy engine changed. Reopen Explorer.");
                using var parents = LocalCopyScope.Hold(_profile, Path.GetDirectoryName(source)!, folder);
                if (chosen is not null) await chosen.RequireCurrentAsync(ct);
                using var input = FileRevision.OpenOrdinaryFile(source);
                var revision = FileRevision.Read(source);
                if (revision.Length == 0 || !NativePath.VerbatimForm(source).Equals(
                    SyncPaths.ResolvedPath(input.SafeFileHandle), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Cannot verify the selected file.");
                try
                {
                    _ = File.GetAttributes(destination);
                    throw new IOException("The output name is occupied. No file was replaced.");
                }
                catch (FileNotFoundException) { }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var admission = await session.Client.GetLocalCopyAdmissionAsync(timeout.Token);
                if (admission.Epoch != _epoch || admission.Frozen || admission.CapacityBlock is not null)
                    throw new IOException("The engine is not accepting new copies. Check the copy window.");
                RequireOwner();
                ct.ThrowIfCancellationRequested();
                operation = LocalCopyPilot.ReserveShared(_profile, source, destination);
                ct.ThrowIfCancellationRequested();
                var result = await SubmitOnceAsync(session, operation, progress, ct);
                if (result.Source != source || result.SourceRevision != revision || result.Destination != destination)
                    throw new InvalidDataException("The engine returned a different copy.");
                return result;
            }, ct);
            row.SetOperationId(receipt.OperationId);
            return Outcome(row, receipt);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && operation == Guid.Empty)
        {
            return TransferOperationStatus.Cancelled;
        }
        catch (Exception error)
        {
            if (operation == Guid.Empty) row.SetErrorMessage($"Copy not submitted. {error.Message}");
            else
            {
                row.SetOperationId(operation.ToString("N"));
                row.FinishWithErrors($"Check copy {operation:N} in the copy window before trying again.", true, []);
            }
        }
        return TransferOperationStatus.Failed;
    }

    private async Task<LocalCopyReceipt> SubmitOnceAsync(PilotSession session, Guid id,
        IProgress<LocalCopyProgress> progress, CancellationToken ct)
    {
        var monitor = new LocalCopyMonitor(id);
        var submit = LocalCopyPilot.SubmitAsync(session.Client, _profile, id, ct);
        while (await Task.WhenAny(submit, Task.Delay(400, ct)) != submit && !ct.IsCancellationRequested)
        {
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tick.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await monitor.RefreshAsync(session.Client, _profile, tick.Token);
                if (monitor.Progress is { } sample && sample.Epoch == session.Epoch) progress.Report(sample);
            }
            catch (Exception) { break; } // Losing progress never invalidates the authoritative reply.
        }
        return await submit;
    }

    private static TransferOperationStatus Outcome(TransferOperationViewModel row, LocalCopyReceipt receipt)
    {
        if (receipt.Status == "completed") return TransferOperationStatus.Completed;
        if (receipt.Reason == "cancelledBeforeStart") return TransferOperationStatus.Cancelled;
        if (receipt.Status == "needsReview")
            row.FinishWithErrors($"Check copy {receipt.OperationId} in the copy window.", true, []);
        else row.SetErrorMessage("The destination already exists. Nothing was replaced.");
        return TransferOperationStatus.Failed;
    }

    public void Dispose()
    {
        _detached.Cancel();
        _participant.Dispose();
    }
}
