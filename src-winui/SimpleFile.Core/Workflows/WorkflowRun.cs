using System.Diagnostics;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed partial class WorkflowPlan
{
    /// <summary>
    /// Run once, in order. Each service call records what it committed before the next step.
    /// A failure or cancellation stops later steps. No previous authorization is persisted.
    /// </summary>
    public Task RunAsync(FileOperationService service, UndoStack undo, bool allowPrograms,
        Func<string, CancellationToken, Task> clipboard, IProgress<WorkflowProgress>? progress = null,
        CancellationToken token = default) => Task.Run(async () =>
    {
        if (Launches != 0 && !allowPrograms)
            throw new InvalidOperationException("Review and approve the external programs before running this workflow.");
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Preview this workflow again before running it.");
        var run = new Execution(this, service, undo, progress, token);
        await run.RunStepsAsync(clipboard).ConfigureAwait(false);
    }, token);

    // Keep the changing receipts and progress counters separate from the reviewed preview.
    private sealed class Execution(WorkflowPlan plan, FileOperationService service, UndoStack undo,
        IProgress<WorkflowProgress>? progress, CancellationToken token)
    {
        private readonly Dictionary<string, string> _files = new(plan._stamps, PathRules.PathComparer);
        private int _done;

        public async Task RunStepsAsync(Func<string, CancellationToken, Task> clipboard)
        {
            ValidatePreview();
            foreach (var step in plan._steps)
            {
                token.ThrowIfCancellationRequested();
                Report(step.Step.Verb);
                switch (step.Step.Action)
                {
                    case WorkflowAction.Copy:
                    case WorkflowAction.Move:
                        await TransferAsync(step).ConfigureAwait(false);
                        break;
                    case WorkflowAction.Rename:
                        await RenameAsync(step).ConfigureAwait(false);
                        break;
                    case WorkflowAction.NewFolder:
                        await CreateFoldersAsync(step).ConfigureAwait(false);
                        break;
                    case WorkflowAction.Clipboard:
                        await clipboard(string.Join(Environment.NewLine, step.Lines.Select(line => line.Target)), token).ConfigureAwait(false);
                        _done += step.Lines.Count;
                        break;
                    case WorkflowAction.RunProgram:
                        await RunProgramsAsync(step).ConfigureAwait(false);
                        break;
                }
            }
            Report("Completed");
        }

        private void ValidatePreview()
        {
            foreach (var (path, stamp) in _files.Concat(plan._programs))
            {
                token.ThrowIfCancellationRequested();
                FileRevision.Require(path, stamp);
            }
            foreach (var target in plan._outputs.Concat(plan._plannedFolders))
            {
                token.ThrowIfCancellationRequested();
                RequireMissing(target);
            }
        }

        private void CheckSource(string source)
        {
            CheckDirectory(Path.GetDirectoryName(source)!);
            if (!_files.TryGetValue(source, out var stamp)) throw new IOException($"No receipt was recorded for {source}.");
            FileRevision.Require(source, stamp);
        }

        private async Task RenameAsync(PlannedStep step)
        {
            foreach (var batch in step.Lines.Chunk(256))
            {
                foreach (var line in batch)
                {
                    token.ThrowIfCancellationRequested();
                    CheckSource(line.Source);
                    if (!PathRules.PathsEqual(line.Source, line.Target)) RequireMissing(line.Target);
                }
                var requests = batch.Select(line =>
                    new RenameRequest { Path = line.Source, NewName = Path.GetFileName(line.Target), ReviewedRevision = _files[line.Source] }).ToArray();
                var renamed = await service.BatchRenameAsync(requests, token).ConfigureAwait(false);
                undo.PushRename(batch.Select(line => line.Source).ToArray(), renamed, service, _files);
                if (renamed.Length != batch.Length) throw new IOException("The service did not confirm all renamed items.");
                for (var i = 0; i < renamed.Length; i++)
                {
                    if (!PathRules.PathsEqual(renamed[i], batch[i].Target)) throw new IOException("An item received a different name.");
                    _files.Remove(batch[i].Source);
                    _files[renamed[i]] = ReadStamp(renamed[i]);
                }
                _done += batch.Length;
                Report(step.Step.Verb);
            }
        }

        private async Task CreateFoldersAsync(PlannedStep step)
        {
            foreach (var line in step.Lines)
            {
                token.ThrowIfCancellationRequested();
                RequireMissing(line.Target);
                var parent = Path.GetDirectoryName(line.Target)!;
                CheckDirectory(parent);
                var name = Path.GetFileName(line.Target);
                var path = await service.CreateFolderAsync(parent, name, token).ConfigureAwait(false);
                if (!PathRules.PathsEqual(path, line.Target)) throw new IOException($"The folder received an unexpected name. {path}");
                undo.PushCreate(parent, name, path, true, service);
                ReportAfter(path);
            }
        }

        private async Task RunProgramsAsync(PlannedStep step)
        {
            foreach (var invocation in step.Lines)
            {
                token.ThrowIfCancellationRequested();
                CheckDirectory(Path.GetDirectoryName(invocation.Source)!);
                FileRevision.Require(invocation.Source, plan._programs[invocation.Source]);
                var start = plan.ProgramStart(invocation);
                using var process = new Process { StartInfo = start };
                WriterChild.Start(process);
                if (step.Step.Wait)
                {
                    // Cancelling stops this workflow and releases the wait. A program the
                    // user launched may hold unsaved work. It is never killed.
                    await process.WaitForExitAsync(token).ConfigureAwait(false);
                    if (process.ExitCode != 0)
                        throw new IOException($"{Path.GetFileName(start.FileName)} exited with code {process.ExitCode}.");
                }
                ReportAfter(invocation.Source);
            }
        }

        private async Task TransferAsync(PlannedStep step)
        {
            var move = step.Step.Action == WorkflowAction.Move;
            foreach (var group in step.Lines.GroupBy(line => Path.GetDirectoryName(line.Target)!, PathRules.PathComparer))
            foreach (var batch in group.Chunk(128))
            {
                token.ThrowIfCancellationRequested();
                CheckDirectory(group.Key);
                foreach (var line in batch)
                {
                    CheckSource(line.Source);
                    RequireMissing(line.Target);
                }
                var requests = batch.Select(line => new TransferItemRequest
                {
                    Source = line.Source, Destination = line.Target, Action = "create-only",
                }).ToArray();
                TransferResult[] committed = [];
                try
                {
                    var updates = new InlineProgress(p => Report($"{step.Step.Verb}  ·  {p.CurrentItem}  ·  {EntryPresentation.FormatFileSize(p.Current)}"));
                    committed = move
                        ? await service.MoveItemsAsync(requests, group.Key, updates, ct: token).ConfigureAwait(false)
                        : await service.CopyItemsAsync(requests, group.Key, updates, ct: token).ConfigureAwait(false);
                }
                catch (TransferOperationException ex) { committed = ex.Outcome.Committed; throw; }
                catch (TransferCanceledException ex) { committed = ex.Committed; throw; }
                finally
                {
                    if (committed.Any(it => it.CanUndo))
                    {
                        if (move) undo.PushMove(committed, service, _files);
                        else undo.PushCopy(committed, service);
                    }
                }
                var actual = committed.ToDictionary(row => row.Destination, PathRules.PathComparer);
                foreach (var line in batch)
                {
                    if (!actual.TryGetValue(line.Target, out var receipt) || !PathRules.PathsEqual(line.Source, receipt.Source))
                        throw new IOException($"Missing transfer receipt. {line.Target}");
                    if (!move) continue;
                    _files.Remove(line.Source);
                    _files[line.Target] = receipt.Revision ?? ReadStamp(line.Target);
                }
                _done += batch.Length;
                Report(step.Step.Verb);
            }
        }

        private void ReportAfter(string detail)
        {
            _done++;
            if (_done % 10 == 0 || _done == plan.Operations) Report(detail);
        }

        private void Report(string detail) => progress?.Report(new(_done, plan.Operations, detail));
    }

    internal ProcessStartInfo ProgramStart(WorkflowLine invocation)
    {
        var start = new ProcessStartInfo
        {
            FileName = invocation.Source, UseShellExecute = false, WorkingDirectory = Folder,
        };
        foreach (var arg in invocation.Arguments ?? []) start.ArgumentList.Add(arg);
        return start;
    }

    private sealed class InlineProgress(Action<ProgressUpdate> report) : IProgress<ProgressUpdate>
    {
        public void Report(ProgressUpdate value) => report(value);
    }

    private static void CheckDirectory(string path)
    {
        var ancestors = new Stack<string>();
        for (string? p = path; p != null; p = Path.GetDirectoryName(p)) ancestors.Push(p);
        while (ancestors.TryPop(out var parent)) SyncPaths.RequireDirectory(parent);
    }

    private static void RequireMissing(string path)
    {
        if (NativePath.Existence(path) != PathExistence.Missing)
            throw new IOException($"The destination is no longer available. {path}");
    }
}
