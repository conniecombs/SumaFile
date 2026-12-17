using SimpleFile.PluginSdk;

namespace SumaFile.Remote.Model;

/// <summary>
/// <see cref="IRemoteBackend"/> over <see cref="IPluginHost.InvokeBackendAsync"/>: the method names and param
/// shapes of plugins/remote/protocol.json. Transfer progress and tuning events are filtered by operation id.
/// </summary>
public sealed class RemoteBackendClient(IPluginHost host) : IRemoteBackend
{
    private readonly IPluginHost _host = host ?? throw new ArgumentNullException(nameof(host));

    public async Task<IReadOnlyList<RemoteProfile>> ListProfilesAsync(CancellationToken ct) =>
        await _host.InvokeBackendAsync<RemoteProfile[]>(RemoteMethods.ListProfiles, null, ct).ConfigureAwait(false);

    public Task<RemoteProfile> SaveProfileAsync(RemoteProfileInput profile, string? secret, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return _host.InvokeBackendAsync<RemoteProfile>(RemoteMethods.SaveProfile, new ProfileParams(profile, secret), ct);
    }

    public Task DeleteProfileAsync(string profileId, CancellationToken ct) =>
        _host.InvokeBackendAsync<object?>(RemoteMethods.DeleteProfile, new ProfileIdParams(profileId), ct);

    public Task<RemoteConnectionTestResult> TestProfileAsync(RemoteProfileInput profile, string? secret, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return _host.InvokeBackendAsync<RemoteConnectionTestResult>(
            RemoteMethods.TestProfile, new ProfileParams(profile, secret), ct);
    }

    public Task<bool> NeedsSecretAsync(string profileId, CancellationToken ct) =>
        _host.InvokeBackendAsync<bool>(RemoteMethods.NeedsSecret, new ProfileIdParams(profileId), ct);

    public Task<RemoteSession> ConnectAsync(string profileId, string? secret, CancellationToken ct) =>
        _host.InvokeBackendAsync<RemoteSession>(RemoteMethods.Connect, new ConnectParams(profileId, secret), ct);

    public Task DisconnectAsync(string remoteSessionId, CancellationToken ct) =>
        _host.InvokeBackendAsync<object?>(RemoteMethods.Disconnect, new SessionParams(remoteSessionId), ct);

    public Task<RemoteDirectoryListing> ListDirectoryAsync(string remoteSessionId, string path, CancellationToken ct) =>
        _host.InvokeBackendAsync<RemoteDirectoryListing>(
            RemoteMethods.ListDirectory, new PathParams(remoteSessionId, path), ct);

    public Task<RemoteFileEntry> CreateDirectoryAsync(string remoteSessionId, string path, string name, CancellationToken ct) =>
        _host.InvokeBackendAsync<RemoteFileEntry>(
            RemoteMethods.CreateDirectory, new CreateDirectoryParams(remoteSessionId, path, name), ct);

    public Task<RemoteFileEntry> RenameEntryAsync(string remoteSessionId, string path, string newName, CancellationToken ct) =>
        _host.InvokeBackendAsync<RemoteFileEntry>(RemoteMethods.Rename, new RenameParams(remoteSessionId, path, newName), ct);

    public async Task<IReadOnlyList<string>> DeleteEntriesAsync(
        string remoteSessionId,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return await _host.InvokeBackendAsync<string[]>(
            RemoteMethods.DeleteEntries, new DeleteParams(remoteSessionId, paths.ToArray()), ct).ConfigureAwait(false);
    }

    public async Task<RemoteTransferOutcome> TransferAsync(
        RemoteTransferRequest request,
        IProgress<RemoteTransferProgress>? progress,
        IProgress<RemoteTransferTuning>? tuning,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var operationId = request.OperationId;
        using var progressSubscription = progress is null
            ? null
            : _host.OnBackendEvent<RemoteTransferProgress>(RemoteEvents.TransferProgress, update =>
            {
                if (string.Equals(update.OperationId, operationId, StringComparison.Ordinal)) progress.Report(update);
            });
        using var tuningSubscription = tuning is null
            ? null
            : _host.OnBackendEvent<RemoteTransferTuning>(RemoteEvents.TransferTuning, update =>
            {
                if (string.Equals(update.OperationId, operationId, StringComparison.Ordinal)) tuning.Report(update);
            });

        // Plugin notifications are delivered synchronously on the pipe
        // reader before the terminal reply. Never accept a partial receipt.
        var items = new List<RemoteTransferItem>();
        var retries = new List<string>();
        var invalid = false;
        using var receiptSubscription = _host.OnBackendEvent<ReceiptPage>(RemoteEvents.Receipt, page =>
        {
            if (page.OperationId != operationId || invalid) return;
            if (page.Offset != items.Count + retries.Count || page.Items is null || page.RetrySources is null
                || (page.Items.Length == 0 && page.RetrySources.Length == 0))
            {
                invalid = true;
                return;
            }
            items.AddRange(page.Items);
            retries.AddRange(page.RetrySources);
        });
        request = await PrepareAsync(request, ct).ConfigureAwait(false);
        // Send the request before registering the cancel, so the backend knows the operation before its cancel
        // arrives. The call itself is never cancelled: the backend stops, cleans up its partial files and then
        // replies with the outcome (cancelled: true), which is what the caller waits for.
        RemoteTransferOutcome outcome;
        try
        {
            var transfer = _host.InvokeBackendAsync<RemoteTransferOutcome>(RemoteMethods.Transfer, request, CancellationToken.None);
            using var registration = ct.Register(() => _ = SendCancelAsync(operationId));
            outcome = await transfer.ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            throw new IOException("The remote service stopped before confirming the transfer.", error);
        }
        if (outcome?.Items is null || outcome.RetrySources is null)
            throw new InvalidDataException("The remote service returned no complete transfer receipt.");
        if (invalid || outcome.ItemCount is not null || outcome.RetryCount is not null || items.Count + retries.Count != 0)
        {
            if (invalid || outcome.ItemCount != items.Count || outcome.RetryCount != retries.Count
                || outcome.Items.Length != 0 || outcome.RetrySources.Length != 0)
            {
                throw new InvalidDataException("Incomplete transfer receipt. Check the destination before retrying.");
            }
            outcome.Items = items.ToArray();
            outcome.RetrySources = retries.ToArray();
        }
        if (Array.Exists(outcome.Items, item => item is null) || Array.Exists(outcome.RetrySources, path => path is null))
            throw new InvalidDataException("The remote transfer receipt has missing entries.");
        return outcome;
    }

    // Even if every UTF-16 code unit needs a six-byte JSON escape, each
    // page stays below 1 MiB. Send the final command only after all pages
    // have been acknowledged. An empty prepare discards staged data.
    private async Task<RemoteTransferRequest> PrepareAsync(RemoteTransferRequest request, CancellationToken ct)
    {
        const int budget = 128 * 1024;
        static long FileCost(KeyValuePair<string, FinishedFile> pair) =>
            128L + pair.Key.Length + pair.Value.Destination.Length + (pair.Value.Modified?.Length ?? 0);
        if (request.Sources.Sum(path => 4L + path.Length) + request.FinishedFiles.Sum(FileCost) <= budget)
        {
            return request;
        }

        var offset = 0;
        var page = new TransferPage(request.RemoteSessionId, request.OperationId, offset, [], new(StringComparer.Ordinal));
        long used = 0;
        async Task SendPageAsync()
        {
            ct.ThrowIfCancellationRequested();
            await _host.InvokeBackendAsync<object?>(RemoteMethods.Prepare, page, CancellationToken.None).ConfigureAwait(false);
            offset += page.Sources.Count + page.FinishedFiles.Count;
            page = new(request.RemoteSessionId, request.OperationId, offset, [], new(StringComparer.Ordinal));
            used = 0;
        }
        try
        {
            foreach (var source in request.Sources)
            {
                var cost = 4L + source.Length;
                if (cost > budget) throw new InvalidDataException("A remote source path exceeds the request page limit.");
                if (used + cost > budget) await SendPageAsync().ConfigureAwait(false);
                page.Sources.Add(source);
                used += cost;
            }
            foreach (var pair in request.FinishedFiles)
            {
                var cost = FileCost(pair);
                if (cost > budget) throw new InvalidDataException("A remote retry record exceeds the request page limit.");
                if (used + cost > budget) await SendPageAsync().ConfigureAwait(false);
                page.FinishedFiles.Add(pair.Key, pair.Value);
                used += cost;
            }
            await SendPageAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return request with { Sources = [], FinishedFiles = new(StringComparer.Ordinal), PreparedCount = offset };
        }
        catch
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _host.InvokeBackendAsync<object?>(RemoteMethods.Prepare,
                    new TransferPage(request.RemoteSessionId, request.OperationId, 0, [], new(StringComparer.Ordinal)), timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _host.Logger.Warn($"Could not abandon remote transfer preparation: {error.Message}");
            }
            throw;
        }
    }

    public IDisposable OnProfilesChanged(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return _host.OnBackendEvent<object>(RemoteEvents.ProfilesChanged, _ => handler());
    }

    private async Task SendCancelAsync(string operationId)
    {
        try
        {
            await _host.InvokeBackendAsync<object?>(RemoteMethods.Cancel, new CancelParams(operationId), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Best effort: the transfer's own reply still ends the call (a stopped backend fails it).
            _host.Logger.Warn($"Could not cancel remote transfer {operationId}: {exception.Message}");
        }
    }
}
