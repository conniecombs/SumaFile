using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Runs a row after its queue journal has opened. Every invocation has independent state. The caller's
/// synchronization context owns the observable row, progress and presentation throughout the run.
/// </summary>
internal sealed class TransferCoordinator(
    ExplorerWorkspace workspace, ITransferPrompts prompts, ITransferPresentation presentation)
{
    internal async Task<TransferOperationStatus> RunAsync(TransferOperationViewModel operation,
        CancellationToken cancellationToken, TransferItemRequest[]? startItems = null, string? decidedAction = null)
    {
        try
        {
            var run = new Execution(workspace, operation, prompts, presentation, cancellationToken);
            return await run.ExecuteAsync(startItems, decidedAction);
        }
        catch (OperationCanceledException)
        {
            return TransferOperationStatus.Cancelled;
        }
        catch (Exception error)
        {
            var (summary, details) = TransferFailureText.Describe(null, error.Message, null, operation.Move);
            operation.SetErrorMessage(summary);
            if (presentation.IsCurrent(workspace))
                presentation.ShowError(operation.Move ? "Move" : "Copy",
                    string.IsNullOrWhiteSpace(details) || string.Equals(details, summary, StringComparison.Ordinal)
                        ? summary : $"{summary}{Environment.NewLine}Details: {details}");
            return TransferOperationStatus.Failed;
        }
    }

    private sealed class Execution(ExplorerWorkspace workspace, TransferOperationViewModel operation,
        ITransferPrompts prompts, ITransferPresentation presentation, CancellationToken token)
    {
        private readonly TransferDecisions _decisions = new(workspace.RequireFileOps(), prompts, operation,
            () => presentation.IsCurrent(workspace));
        private readonly TransferRunReceipt _receipt = new(workspace, operation, presentation);
        private readonly TransferProgressAccumulator _progress = new();
        private string[] _sources = operation.Sources;
        private TransferItemRequest[]? _items;
        private string _action = "error";
        private string _passId = "";
        private string? _activePass;
        private bool Current => presentation.IsCurrent(workspace);
        private TransferOperationStatus Completed => token.IsCancellationRequested
            ? TransferOperationStatus.Cancelled : TransferOperationStatus.Completed;

        internal async Task<TransferOperationStatus> ExecuteAsync(TransferItemRequest[]? startItems, string? decidedAction)
        {
            try
            {
                var action = await _decisions.PrepareAsync(startItems is not null, decidedAction, _progress, token);
                if (action is null) return TransferOperationStatus.Cancelled;
                _decisions.RequireCurrent(token);
                _action = action;
                _items = startItems;
                await _receipt.BeginAsync(action, token);
                if (_items is not null) _receipt.RecordRetry([], _items);

                while (true)
                {
                    _decisions.RequireCurrent(token);
                    TransferResult[] results;
                    _passId = "";
                    try
                    {
                        if (_items is not null && !await _decisions.ConfirmRetrySpaceAsync(_items, token))
                            return TransferOperationStatus.Cancelled;
                        results = await RunPassAsync();
                    }
                    catch (Exception error)
                    {
                        var decision = TransferPassDecision.Classify(error, _passId.Length != 0,
                            token.IsCancellationRequested, _items?.Select(item => item.Source) ?? _sources, operation.Destination);
                        switch (decision.Action)
                        {
                            case TransferFailureAction.Unconfirmed:
                            case TransferFailureAction.Report:
                                return await ReportFailuresAsync(error.Message, decision.Outcome,
                                    unconfirmed: decision.Action == TransferFailureAction.Unconfirmed);
                            case TransferFailureAction.Cancel:
                                if (decision.Outcome is { } cancelled) await RecordCancellationAsync(cancelled);
                                return TransferOperationStatus.Cancelled;
                            case TransferFailureAction.ResolveItems when error is TransferOperationException failed:
                                var status = await ResolveFailedPassAsync(failed);
                                if (status is not null) return status.Value;
                                continue;
                            case TransferFailureAction.ResolveConflict:
                                if (!await RetryTopLevelConflictAsync(error.Message)) return TransferOperationStatus.Cancelled;
                                continue;
                            default:
                                throw;
                        }
                    }

                    await _receipt.SuccessAsync(_passId, _sources, results,
                        _items is null && string.Equals(_action, TransferConflictActions.Skip, StringComparison.OrdinalIgnoreCase));
                    operation.NotePassDone(results);
                    if (!token.IsCancellationRequested)
                    {
                        _receipt.Complete();
                        await RefreshAsync(token);
                    }
                    return Completed;
                }
            }
            finally
            {
                _receipt.Finish();
            }
        }

        private async Task<TransferResult[]> RunPassAsync()
        {
            _decisions.RequireCurrent(token);
            // The user may have waited in several prompts since choosing this folder.
            if (operation.ChosenFolder is { } target) await target.RequireCurrentAsync(token);
            _decisions.RequireCurrent(token);

            var service = workspace.RequireFileOps();
            var destination = operation.Destination;
            var policy = operation.PolicyOverride;
            var progress = new Progress<ProgressUpdate>(update =>
            {
                if (_activePass == update.OperationId && Current)
                    presentation.OnTransferProgress(operation, _progress.Apply(update));
            });
            var tuning = new Progress<TuningUpdate>(update =>
            {
                if (_activePass == update.OperationId && Current) operation.ApplyTuning(update);
            });
            void OnPassStarted(string id)
            {
                // Saving per-transfer settings may have yielded to a workspace change.
                _decisions.RequireCurrent(token);
                _progress.BeginPass(id);
                if (Current) presentation.StartTransferProgress(operation, id);
                _passId = _activePass = id;
            }

            try
            {
                if (_items is not null)
                {
                    // Retry and Continue reuse finished folders on copies. Recheck metadata consent
                    // against the exact source and destination just before submitting each item.
                    _receipt.Metadata.Apply([], _items);
                    return operation.Move
                        ? await service.MoveItemsAsync(_items, destination, progress, OnPassStarted, token, tuning, policy)
                        : await service.CopyItemsAsync(_items, destination, progress, OnPassStarted, token, tuning, policy,
                            useSavedScan: !operation.RequireFreshScan);
                }
                return operation.Move
                    ? await service.MoveAsync(_sources, destination, _action, progress, OnPassStarted, token, tuning, policy)
                    : await service.CopyAsync(_sources, destination, _action, progress, OnPassStarted, token, tuning, policy,
                        _decisions.UseSavedScan);
            }
            finally
            {
                // Ignore delayed events once this pass ends, including while the report is prepared.
                _activePass = null;
                operation.PassEnded();
            }
        }

        private async Task<TransferOperationStatus> ReportFailuresAsync(string message, TransferBatchOutcome? outcome,
            bool unconfirmed)
        {
            // If the response itself was lost, record the problem without inventing
            // failed source paths or offering to replay the entire selection.
            var batchError = outcome is null || outcome.Failed.Length == 0;
            outcome ??= new TransferBatchOutcome { OperationId = _passId, Status = "failed" };
            operation.NotePassLeft(_items, outcome);
            var retry = TransferRetryPlan.FailedFiles(outcome, operation.KeptFiles, operation.Destination,
                operation.Move, unconfirmed);
            if (batchError)
                outcome.Failed = [new() { Destination = operation.Destination, Kind = unconfirmed ? "uncertain" : "error", Error = message }];
            var pending = TransferRetryPlan.NotStarted(outcome.Pending, outcome.Failed);
            // A partial folder can have a receipt for just its successful children.
            // Counting the root as fully completed would misstate the result.
            var summary = batchError
                ? (unconfirmed ? "The file service did not confirm the last transfer." : message)
                : $"{outcome.Failed.Length:N0} failed, {outcome.Skipped.Length:N0} skipped.";
            if (pending > 0) summary += $" {pending:N0} not started.";
            if (unconfirmed) summary += " Check unconfirmed items in both folders.";
            if (retry.Length > 0) summary += $" {retry.Length:N0} eligible for retry.";
            operation.FinishWithErrors(summary, unconfirmed, retry);
            await _receipt.CaptureAsync(outcome);
            await RefreshAsync(CancellationToken.None);
            if (Current) presentation.ShowWarning(operation.Move ? "Move incomplete" : "Copy incomplete",
                summary + " See Details in Transfers.");
            return TransferOperationStatus.Failed;
        }

        private async Task RecordCancellationAsync(TransferBatchOutcome outcome)
        {
            await _receipt.CaptureAsync(outcome);
            operation.NotePassLeft(_items, outcome);
            if (outcome.Committed.Length > 0) await RefreshAsync(CancellationToken.None);
        }

        private async Task RefreshAsync(CancellationToken cancellationToken)
        {
            if (!Current) return;
            try
            {
                await workspace.RefreshAffectedPanesAsync(
                    OperationLogController.TransferAffectedPaths(_sources, operation.Destination, operation.Move),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                // Listing a folder is separate from the committed work. Retrying a successful move
                // because its pane failed to refresh could repeat an operation the user already saw.
                if (Current)
                    presentation.ShowWarning("Folder refresh failed", $"Refresh the folder to see the latest files. {error.Message}");
            }
        }

        /// <summary>Returns a terminal status, or null when the next pass is ready.</summary>
        private async Task<TransferOperationStatus?> ResolveFailedPassAsync(TransferOperationException error)
        {
            var outcome = error.Outcome;
            await _receipt.CaptureAsync(outcome);
            // Keep the row recoverable before refresh or a prompt can be interrupted.
            operation.NotePassLeft(_items, outcome);
            await RefreshAsync(token);
            _decisions.RequireCurrent(token);

            var failures = outcome.Failed;
            if (failures.Length == 0)
            {
                _sources = error.RemainingSources(_sources);
                if (_sources.Length == 0)
                {
                    _receipt.Complete();
                    return Completed;
                }
                if (!await RetryTopLevelConflictAsync(error.Message)) return TransferOperationStatus.Cancelled;
                return null;
            }

            var items = await _decisions.ResolveTransferFailuresAsync(outcome, _sources, token);
            if (items is null) return TransferOperationStatus.Cancelled;
            _decisions.RequireCurrent(token);
            if (outcome.Pending.Length > 0 && items.Length == 0)
            {
                // A stopped pass (for example, a full drive) left selections it never started.
                var stopped = TransferRetryPlan.StopReason(failures);
                var (reason, _) = TransferFailureText.Describe(stopped.Kind, stopped.Error, stopped.Source, operation.Move);
                operation.SetErrorMessage(reason);
                if (Current)
                    presentation.ShowWarning(operation.Move ? "Move stopped" : "Copy stopped",
                        TransferRetryPlan.StoppedMessage(reason, TransferRetryPlan.NotStarted(outcome.Pending, failures), operation.Move));
                return TransferOperationStatus.Failed;
            }

            var retrySources = new PathSet(items.Select(item => item.Source));
            var skipped = failures.Where(failure => !retrySources.Contains(failure.Source)).ToArray();
            _receipt.RecordSkipped(skipped);
            if (items.Length == 0)
            {
                _receipt.Complete();
                return Completed;
            }

            await Task.Run(() => _progress.CompletePass(skipped, TransferProgressAccumulator.MeasureSourceItem), token);
            // Carry explicit skips inside a pending folder through to the next walk.
            var exceptions = skipped.Where(f => f.IsConflict || f.Kind == "streams_unsupported")
                .Select(f => new TransferItemRequest { Source = f.Source, Destination = f.Destination }).ToArray();
            _items = TransferRetryPlan.WithPending(items, outcome.Pending, operation.Destination, _items, exceptions);
            _receipt.RecordRetry(items, _items);
            return null;
        }

        private async Task<bool> RetryTopLevelConflictAsync(string message)
        {
            _decisions.RequireCurrent(token);
            // Exact retries carry their own per-file actions. A legacy conflict cannot safely tell
            // which to change, or which of those writes may have succeeded already.
            if (_items is not null)
                throw new InvalidOperationException(
                    "The file service reported a conflict without identifying the failed retry item. Review the destination before retrying.");
            var action = await _decisions.ChooseBackendConflictAsync(message, _sources, token);
            if (action is null) return false;
            if (action == _action)
                throw new InvalidOperationException(
                    "The file service reported the same conflict again. Review the destination before retrying.");
            _progress.CompletePass([], TransferProgressAccumulator.MeasureSourceItem);
            _action = action;
            _receipt.RecordPolicy(action);
            return true;
        }
    }
}
