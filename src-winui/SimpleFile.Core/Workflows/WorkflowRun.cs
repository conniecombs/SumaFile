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
        var files = new Dictionary<string, string>(_stamps, PathRules.PathComparer);
        var done = 0;
        foreach (var (path, stamp) in files.Concat(_programs))
        {
            token.ThrowIfCancellationRequested();
            FileRevision.Require(path, stamp);
        }
        foreach (var target in _outputs.Concat(_plannedFolders))
        {
            token.ThrowIfCancellationRequested();
            RequireMissing(target);
        }

        foreach (var step in _steps)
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
                    foreach (var batch in step.Lines.Chunk(256))
                    {
                        foreach (var line in batch)
                        {
                            token.ThrowIfCancellationRequested();
                            CheckSource(line.Source);
                            if (!PathRules.PathsEqual(line.Source, line.Target)) RequireMissing(line.Target);
                        }
                        var requests = batch.Select(line =>
                            new RenameRequest { Path = line.Source, NewName = Path.GetFileName(line.Target), ReviewedRevision = files[line.Source] }).ToArray();
                        var renamed = await service.BatchRenameAsync(requests, token).ConfigureAwait(false);
                        undo.PushRename(batch.Select(line => line.Source).ToArray(), renamed, service, files);
                        if (renamed.Length != batch.Length) throw new IOException("The service did not confirm all renamed items.");
                        for (var i = 0; i < renamed.Length; i++)
                        {
                            if (!PathRules.PathsEqual(renamed[i], batch[i].Target)) throw new IOException("An item received a different name.");
                            files.Remove(batch[i].Source);
                            files[renamed[i]] = ReadStamp(renamed[i]);
                        }
                        done += batch.Length;
                        Report(step.Step.Verb);
                    }
                    break;
                case WorkflowAction.NewFolder:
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
                    break;
                case WorkflowAction.Clipboard:
                    await clipboard(string.Join(Environment.NewLine, step.Lines.Select(line => line.Target)), token).ConfigureAwait(false);
                    done += step.Lines.Count;
                    break;
                case WorkflowAction.RunProgram:
                    foreach (var invocation in step.Lines)
                    {
                        token.ThrowIfCancellationRequested();
                        CheckDirectory(Path.GetDirectoryName(invocation.Source)!);
                        FileRevision.Require(invocation.Source, _programs[invocation.Source]);
                        var start = ProgramStart(invocation);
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
                    break;
            }
        }
        Report("Completed");

        void CheckSource(string source)
        {
            CheckDirectory(Path.GetDirectoryName(source)!);
            if (!files.TryGetValue(source, out var stamp)) throw new IOException($"No receipt was recorded for {source}.");
            FileRevision.Require(source, stamp);
        }

        async Task TransferAsync(PlannedStep step)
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
                        if (move) undo.PushMove(committed, service, files);
                        else undo.PushCopy(committed, service);
                    }
                }
                var actual = committed.ToDictionary(row => row.Destination, PathRules.PathComparer);
                foreach (var line in batch)
                {
                    if (!actual.TryGetValue(line.Target, out var receipt) || !PathRules.PathsEqual(line.Source, receipt.Source))
                        throw new IOException($"Missing transfer receipt. {line.Target}");
                    if (!move) continue;
                    files.Remove(line.Source);
                    files[line.Target] = receipt.Revision ?? ReadStamp(line.Target);
                }
                done += batch.Length;
                Report(step.Step.Verb);
            }
        }

        void ReportAfter(string detail) { done++; if (done % 10 == 0 || done == Operations) Report(detail); }
        void Report(string detail) => progress?.Report(new(done, Operations, detail));
    }, token);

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
