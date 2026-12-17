using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Decisions belong to one queued operation, including passes started by Retry. A resumed row starts a
/// new session. The presenter supplies user answers and never decides what to send to the file service.
/// </summary>
internal sealed class TransferDecisions(
    FileOperationService service, ITransferPrompts prompts, TransferOperationViewModel operation, Func<bool> isCurrent)
{
    private readonly TransferConflictSession _session = new();
    private readonly Dictionary<string, string> _preDecided = new(StringComparer.OrdinalIgnoreCase);
    private bool _acceptedSpaceRisk;
    private string Destination => operation.Destination;
    private bool Move => operation.Move;
    internal bool UseSavedScan { get; private set; }

    // A reconnect can detach a workspace while a provider, a prompt, or a worker is running.
    // No new question or pass belongs to the replacement workspace.
    internal void RequireCurrent(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!isCurrent()) throw new OperationCanceledException("The transfer workspace closed.", token);
    }

    /// <summary>Returns the first pass's policy or null if the user stopped before the first write.</summary>
    internal async Task<string?> PrepareAsync(bool continued, string? decidedAction,
        TransferProgressAccumulator progress, CancellationToken token)
    {
        RequireCurrent(token);
        if (operation.ChosenFolder is { } chosen) await chosen.RequireCurrentAsync(token);
        RequireCurrent(token);

        // Continuations and comparisons already account for files at the destination. A full preflight
        // would count them again. No move uses a saved scan.
        if (continued || decidedAction is not null)
        {
            UseSavedScan = !Move;
            return continued ? "error" : decidedAction;
        }

        var preflight = await PreflightAsync(token);
        RequireCurrent(token);
        if (preflight is not null)
        {
            var lines = TransferPreflightText.Lines(preflight, Destination, Move);
            if (lines.Count > 0 && !await prompts.AskAboutPreflightAsync(lines, Move, token)) return null;
            _acceptedSpaceRisk = TransferSpace.From(preflight).Tight;
        }

        var action = await ChooseConflictActionAsync(token);
        if (action is null) return null;
        RequireCurrent(token);

        // Which saved scans apply depends on the conflict policy the user just chose.
        if (!Move && SavedScanText.For(preflight, action) is { } saved)
        {
            var choice = await prompts.AskAboutSavedScanAsync(saved, operation.Sources.Length, token);
            RequireCurrent(token);
            if (choice == SavedScanChoice.Cancel) return null;
            UseSavedScan = choice == SavedScanChoice.SkipFinished;
        }

        if (preflight is { TakenBytes: > 0 } && !_acceptedSpaceRisk && !UseSavedScan)
        {
            var plan = TransferSpace.WithChoices(preflight, operation.Sources, _session.StickyAction ?? action, _preDecided);
            if (plan.Tight && !await AcceptSpaceRiskAsync(plan,
                "This includes the incoming files you chose to replace or keep alongside the originals.", token))
                return null;
        }

        if (_preDecided.Count > 0)
        {
            await Task.Run(() => progress.SeedPreDecidedConflicts(operation.Sources, Destination, _preDecided,
                NativePath.ExistsNoFollow, NativePath.IsDirectoryNoFollow, TransferProgressAccumulator.MeasureSourceItem), token);
        }
        return action;
    }

    private async Task<TransferPreflight?> PreflightAsync(CancellationToken token)
    {
        // A share may not answer even a free-space query. Bound the wait and ask the service to stop
        // the abandoned query. The engine still enforces write restrictions when a check is unavailable.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TransferPreflightText.AnswerWithin);
        var checkToken = deadline.Token;
        try
        {
            return await Task.Run(() => service.PreflightTransferAsync(operation.Sources, Destination, Move, checkToken),
                checkToken).WaitAsync(checkToken);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || !deadline.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            token.ThrowIfCancellationRequested();
            System.Diagnostics.Debug.WriteLine($"Transfer preflight was unavailable: {error.Message}");
            return null;
        }
    }

    internal async Task<bool> ConfirmRetrySpaceAsync(TransferItemRequest[] items, CancellationToken token)
    {
        if (_acceptedSpaceRisk || items.Length == 0) return true;
        var files = TransferSpace.Remaining(items, operation.KeptFiles.ToArray());
        if (files.Length == 0) return true;
        TransferPreflight remaining;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            var checkToken = deadline.Token;
            try
            {
                remaining = await Task.Run(() => service.PreflightRetryAsync(files, Destination, Move, checkToken),
                    checkToken).WaitAsync(checkToken);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // Older file services do not implement the retry estimate.
                System.Diagnostics.Debug.WriteLine($"Retry preflight was unavailable: {error.Message}");
                return true;
            }
        }
        if (files.Length < items.Length) remaining.Complete = false;
        var estimate = TransferSpace.From(remaining);
        return !estimate.Tight || await AcceptSpaceRiskAsync(estimate,
            "The estimate covers the remaining files checked for this pass. Partly copied folders may need more.", token);
    }

    private async Task<bool> AcceptSpaceRiskAsync(TransferSpace estimate, string explanation, CancellationToken token)
    {
        RequireCurrent(token);
        _acceptedSpaceRisk = await prompts.AskAboutPreflightAsync([estimate.Warning(Destination), explanation], Move, token);
        return _acceptedSpaceRisk;
    }

    private async Task<string?> ChooseConflictActionAsync(CancellationToken token)
    {
        RequireCurrent(token);
        IReadOnlyList<string> conflicts;
        try
        {
            conflicts = await Task.Run(() => DropDestination.ProbeConflictingTransferNames(operation.Sources,
                Destination, NativePath.ExistsNoFollow, token, NativePath.IsDirectoryNoFollow), token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A name-only listing cannot distinguish a merge from a conflict. Defer to the service.
            System.Diagnostics.Debug.WriteLine($"Destination conflict probe was unavailable: {error.Message}");
            return "error";
        }

        for (var index = 0; index < conflicts.Count; index++)
        {
            RequireCurrent(token);
            var name = conflicts[index];
            var chosen = await _session.ChooseAsync(prompts, new TransferConflictRequest(Destination, [name], Move,
                operation.Sources, Position: conflicts.Count > 1 ? (index + 1, conflicts.Count) : null), token);
            if (chosen is null) return null;
            _preDecided[name] = chosen;
        }

        if (_session.StickyAction == TransferConflictActions.Skip
            && _preDecided.Values.All(choice => choice == TransferConflictActions.Skip))
        {
            _preDecided.Clear();
            return TransferConflictActions.Skip;
        }
        // The service reports individual conflicts. Apply the saved answers to exact paths only.
        return "error";
    }

    private string? TopLevelChoice(string destination)
    {
        if (_preDecided.Count == 0 || string.IsNullOrWhiteSpace(destination)) return null;
        string relative;
        try { relative = Path.GetRelativePath(Destination, destination); }
        catch (ArgumentException) { return null; }

        return relative == Path.GetFileName(relative) ? _preDecided.GetValueOrDefault(relative) : null;
    }

    /// <summary>Null cancels the transfer. An empty array skips every failure.</summary>
    internal async Task<TransferItemRequest[]?> ResolveTransferFailuresAsync(TransferBatchOutcome outcome,
        string[] sources, CancellationToken token)
    {
        var items = new List<TransferItemRequest>();
        var errors = new List<TransferFailure>();
        var unsupported = new List<TransferFailure>();
        // When two sources target the same name only the first may replace it, even for "apply to all".
        var replaced = new TransferReplaceTargets();
        foreach (var failure in outcome.Failed)
        {
            RequireCurrent(token);
            if (failure.Kind == "streams_unsupported"
                && !string.IsNullOrWhiteSpace(failure.Source) && !string.IsNullOrWhiteSpace(failure.Destination))
            {
                unsupported.Add(failure);
                continue;
            }
            if (!failure.IsConflict)
            {
                if (!string.Equals(failure.Kind, "cancelled", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(failure.Source)) errors.Add(failure);
                continue;
            }

            var allowReplace = !failure.Error.Contains("different type", StringComparison.OrdinalIgnoreCase)
                && !failure.Error.Contains("multiple sources would replace", StringComparison.OrdinalIgnoreCase)
                && !PathRules.PathsEqual(failure.Source, failure.Destination)
                && !replaced.Contains(failure.Destination);
            // The earlier per-name choice takes precedence over a later "apply to all".
            var chosen = TopLevelChoice(failure.Destination);
            if (chosen is null || (!allowReplace && TransferConflictActions.MayReplace(chosen)))
            {
                var target = string.IsNullOrWhiteSpace(failure.Destination) ? null : failure.Destination;
                var name = PathRules.Basename(target ?? failure.Source);
                chosen = await _session.ChooseAsync(prompts, new TransferConflictRequest(Destination, [name], Move,
                    sources, target, AllowReplace: allowReplace, IncomingConflictPath: failure.Source), token);
            }
            if (chosen is null) return null;
            if (chosen == TransferConflictActions.Skip) continue;
            if (TransferConflictActions.MayReplace(chosen)) replaced.Add(failure.Destination);
            items.Add(new TransferItemRequest { Source = failure.Source, Destination = failure.Destination, Action = chosen });
        }

        if (unsupported.Count > 0)
            items.AddRange(await TransferMetadataDecisions.ReviewAsync(prompts, unsupported, Move, token, RequireCurrent));

        if (errors.Count > 0)
        {
            RequireCurrent(token);
            var notStarted = TransferRetryPlan.NotStarted(outcome.Pending, outcome.Failed);
            var retry = await prompts.PromptRetryFailedTransfersAsync(errors, Move, notStarted, outcome.KeptFiles, token);
            RequireCurrent(token);
            if (retry == TransferRetryChoice.Cancel) return null;
            if (retry == TransferRetryChoice.Retry)
                items.AddRange(errors.Select(failure => new TransferItemRequest
                {
                    Source = failure.Source, Destination = failure.Destination, Action = "error",
                }));
        }

        return items.ToArray();
    }

    // Older services may report a single top-level conflict without a structured failure list.
    internal Task<string?> ChooseBackendConflictAsync(string message, string[] sources, CancellationToken token)
    {
        RequireCurrent(token);
        var path = ConflictPathFromMessage(message);
        var name = PathRules.Basename(string.IsNullOrWhiteSpace(path) ? Destination : path);
        IReadOnlyList<string> conflicts = string.IsNullOrWhiteSpace(name) ? [] : [name];
        return _session.ChooseAsync(prompts, new TransferConflictRequest(Destination, conflicts, Move, sources, path), token);
    }

    private static string ConflictPathFromMessage(string message)
    {
        var detail = message.StartsWith(Protocol.PrefixConflict, StringComparison.Ordinal)
            ? message[Protocol.PrefixConflict.Length..].Trim()
            : message.Trim();
        foreach (var marker in new[]
                 {
                     "destination already exists:",
                     "multiple sources would replace the same destination:",
                 })
        {
            var index = detail.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                return detail[(index + marker.Length)..].Trim();
            }
        }

        return detail;
    }
}
