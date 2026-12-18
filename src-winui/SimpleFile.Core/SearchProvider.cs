using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Choose a provider for a query. The scope budget belongs to the window across searches.</summary>
internal sealed class SearchProvider
{
    private readonly SemaphoreSlim _scopeChecks = new(2, 2);
    internal TimeSpan ScopeTimeout { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan ProviderTimeout { get; set; } = TimeSpan.FromSeconds(8);
    internal Func<string, bool> IsPathIndexed { get; set; } = FileOperationService.IsPathIndexed;
    internal Func<SearchOptions, Action<SearchResult[]>?, Action<int>?, CancellationToken, Task<SearchResult[]>>? IndexSearch { get; set; }

    internal async Task<SearchResult[]> RunAsync(FileOperationService service, SearchOptions options, bool allowIndex,
        Func<bool, SearchResultStream> beginAttempt, CancellationToken token)
    {
        if (allowIndex && options.Rules is null && !options.ContentSearch && !options.CaseSensitive
            && await InScopeAsync(options.SearchPath, token))
        {
            token.ThrowIfCancellationRequested();
            var index = beginAttempt(true);
            token.ThrowIfCancellationRequested();
            try
            {
                return await QueryIndexAsync(service, options, index, token);
            }
            catch (IndexSearchUnavailableException)
            {
                // Only an unavailable provider warrants a walk. Syntax errors and caller cancellation propagate.
            }
        }

        token.ThrowIfCancellationRequested();
        var walk = beginAttempt(false);
        token.ThrowIfCancellationRequested();
        return await service.SearchAsync(options, walk.Add, walk.ReportCount, token);
    }

    private async Task<bool> InScopeAsync(string root, CancellationToken token)
    {
        // A timeout ends our wait, not the synchronous COM call. Never queue more probes behind blocked calls.
        if (!_scopeChecks.Wait(0, token)) return false;
        var check = IsPathIndexed;
        var slots = _scopeChecks;
        var probe = Task.Run(() =>
        {
            try { return !token.IsCancellationRequested && check(root); }
            finally { slots.Release(); }
        });
        try { return await probe.WaitAsync(ScopeTimeout, token); }
        catch (TimeoutException) { return false; }
    }

    private async Task<SearchResult[]> QueryIndexAsync(FileOperationService service, SearchOptions options,
        SearchResultStream stream, CancellationToken token)
    {
        // A timed-out query can still write coverage while the walk is running. Copy back only on success.
        var isolated = SearchOptionsFactory.ForRun(options, options.SearchId, options.SearchPath);
        var ask = IndexSearch ?? service.SearchIndexAsync;
        using var provider = CancellationTokenSource.CreateLinkedTokenSource(token);
        provider.CancelAfter(ProviderTimeout);
        try
        {
            var asking = ask(isolated, stream.Add, stream.ReportCount, provider.Token);
            var found = await asking.WaitAsync(provider.Token);
            options.Coverage = isolated.Coverage;
            return found;
        }
        catch (OperationCanceledException error) when (provider.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new IndexSearchUnavailableException("The Windows Search index did not respond.", error);
        }
    }
}
