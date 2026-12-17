using System.Data;
using System.Data.OleDb;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Queries the Windows Search Indexer via OLE DB for near-instant search
/// results on indexed locations. Falls through gracefully when the indexer
/// is unavailable or the target path is not in the crawl scope.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSearchService
{
    // ────────────────────────────────────────────────────────────────────
    //  COM interop declarations for Windows Search Manager
    // ────────────────────────────────────────────────────────────────────

    [ComImport, Guid("7D096C5F-AC08-4F1F-BEB7-5C22C517CE39")]
    private class CSearchManager { }

    [ComImport, Guid("AB310581-AC80-11D1-8DF3-00C04FB6EF69"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISearchManager
    {
        void GetIndexerVersionStr([MarshalAs(UnmanagedType.LPWStr)] out string ppszVersionString);
        void GetIndexerVersion(out uint pdwMajor, out uint pdwMinor);
        void GetParameter([MarshalAs(UnmanagedType.LPWStr)] string pszName, IntPtr ppValue);
        void SetParameter([MarshalAs(UnmanagedType.LPWStr)] string pszName, IntPtr pValue);
        void GetProxyName([MarshalAs(UnmanagedType.LPWStr)] out string ppszProxyName);
        void GetBypassList([MarshalAs(UnmanagedType.LPWStr)] out string ppszBypassList);
        void SetProxy(int sUseProxy, bool fLocalByPassProxy, uint dwPortNumber,
            [MarshalAs(UnmanagedType.LPWStr)] string pszProxyName,
            [MarshalAs(UnmanagedType.LPWStr)] string pszByPassList);
        [return: MarshalAs(UnmanagedType.Interface)]
        ISearchCatalogManager GetCatalog([MarshalAs(UnmanagedType.LPWStr)] string pszCatalog);
    }

    [ComImport, Guid("AB310581-AC80-11D1-8DF3-00C04FB6EF50"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISearchCatalogManager
    {
        void GetName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void GetParameter([MarshalAs(UnmanagedType.LPWStr)] string pszName, IntPtr ppValue);
        void SetParameter([MarshalAs(UnmanagedType.LPWStr)] string pszName, IntPtr pValue);
        void GetCatalogStatus(out int pStatus, out int pPausedReason);
        void Reset();
        void Reindex();
        void ReindexMatchingURLs([MarshalAs(UnmanagedType.LPWStr)] string pszPattern);
        void ReindexSearchRoot([MarshalAs(UnmanagedType.LPWStr)] string pszRootURL);
        void SetConnectTimeout(uint dwConnectTimeout);
        void GetConnectTimeout(out uint pdwConnectTimeout);
        void SetDataTimeout(uint dwDataTimeout);
        void GetDataTimeout(out uint pdwDataTimeout);
        void NumberOfItems(out int plCount);
        void NumberOfItemsToIndex(out int plIncrementalCount, out int plNotificationQueue, out int plHighPriorityQueue);
        void URLBeingIndexed([MarshalAs(UnmanagedType.LPWStr)] out string pszUrl);
        void GetURLIndexingState([MarshalAs(UnmanagedType.LPWStr)] string pszURL, out uint pdwState);
        void GetPersistentItemsChangedSink(IntPtr ppISearchPersistentItemsChangedSink);
        void RegisterViewForNotification([MarshalAs(UnmanagedType.LPWStr)] string pszView, IntPtr pViewChangedSink, out uint pdwCookie);
        void GetItemsChangedSink(IntPtr pISearchNotifyInlineSite, ref Guid riid, out IntPtr ppv, out Guid pGUIDCatalogResetSignature, out Guid pGUIDCheckPointSignature, out uint pdwLastCheckPointNumber);
        void UnregisterViewForNotification(uint dwCookie);
        void SetExtensionClusion([MarshalAs(UnmanagedType.LPWStr)] string pszExtension, bool fExclude);
        void EnumerateExcludedExtensions(out IntPtr ppExtensions);
        [return: MarshalAs(UnmanagedType.Interface)]
        ISearchQueryHelper GetQueryHelper();
        void SetDiacriticSensitivity(bool fDiacriticSensitive);
        void GetDiacriticSensitivity(out bool pfDiacriticSensitive);
        [return: MarshalAs(UnmanagedType.Interface)]
        ISearchCrawlScopeManager GetCrawlScopeManager();
    }

    [ComImport, Guid("AB310581-AC80-11D1-8DF3-00C04FB6EF63"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISearchQueryHelper
    {
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string get_ConnectionString();
        void put_QueryContentLocale(uint lcid);
        void get_QueryContentLocale(out uint plcid);
        void put_QueryKeywordLocale(uint lcid);
        void get_QueryKeywordLocale(out uint plcid);
        void put_QueryTermExpansion(int expandTerms);
        void get_QueryTermExpansion(out int pExpandTerms);
        void put_QuerySyntax(int querySyntax);
        void get_QuerySyntax(out int pQuerySyntax);
        void put_QueryContentProperties([MarshalAs(UnmanagedType.LPWStr)] string pszContentProperties);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string get_QueryContentProperties();
        void put_QuerySelectColumns([MarshalAs(UnmanagedType.LPWStr)] string pszSelectColumns);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string get_QuerySelectColumns();
        void put_QueryWhereRestrictions([MarshalAs(UnmanagedType.LPWStr)] string pszRestrictions);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string get_QueryWhereRestrictions();
        void put_QuerySorting([MarshalAs(UnmanagedType.LPWStr)] string pszSorting);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string get_QuerySorting();
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GenerateSQLFromUserQuery([MarshalAs(UnmanagedType.LPWStr)] string pszQuery);
        void WriteProperties(int itemID, uint dwNumberOfColumns, IntPtr pColumns, IntPtr pValues, IntPtr pftGatherModifiedTime);
        void put_QueryMaxResults(int cMaxResults);
        void get_QueryMaxResults(out int pcMaxResults);
    }

    [ComImport, Guid("AB310581-AC80-11D1-8DF3-00C04FB6EF55"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISearchCrawlScopeManager
    {
        void AddDefaultScopeRule([MarshalAs(UnmanagedType.LPWStr)] string pszURL, bool fInclude, uint fFollowFlags);
        void AddRoot(IntPtr pSearchRoot);
        void RemoveRoot([MarshalAs(UnmanagedType.LPWStr)] string pszURL);
        void EnumerateRoots(out IntPtr ppSearchRoots);
        void AddHierarchicalScope([MarshalAs(UnmanagedType.LPWStr)] string pszURL, bool fInclude, bool fDefault, bool fOverrideChildren);
        void AddUserScopeRule([MarshalAs(UnmanagedType.LPWStr)] string pszURL, bool fInclude, bool fOverrideChildren, uint fFollowFlags);
        void RemoveScopeRule([MarshalAs(UnmanagedType.LPWStr)] string pszRule);
        void EnumerateScopeRules(out IntPtr ppSearchScopeRules);
        [return: MarshalAs(UnmanagedType.Bool)]
        bool HasParentScopeRule([MarshalAs(UnmanagedType.LPWStr)] string pszURL);
        [return: MarshalAs(UnmanagedType.Bool)]
        bool HasChildScopeRule([MarshalAs(UnmanagedType.LPWStr)] string pszURL);
        [PreserveSig]
        int IncludedInCrawlScope([MarshalAs(UnmanagedType.LPWStr)] string pszURL, out int pfIsIncluded);
        [PreserveSig]
        int IncludedInCrawlScopeEx([MarshalAs(UnmanagedType.LPWStr)] string pszURL, out int pfIsIncluded, out int pReason);
        void RevertToDefaultScopes();
        void SaveAll();
        int GetParentScopeVersionId([MarshalAs(UnmanagedType.LPWStr)] string pszURL);
        void RemoveDefaultScopeRule([MarshalAs(UnmanagedType.LPWStr)] string pszURL);
    }

    // ────────────────────────────────────────────────────────────────────
    //  Constants
    // ────────────────────────────────────────────────────────────────────

    private const string CatalogName = "SystemIndex";

    private const string SelectColumns =
        "System.ItemName, System.ItemPathDisplay, System.Size, System.DateModified, " +
        "System.FileExtension, System.ItemTypeText, System.Kind, System.FileAttributes";

    private const int DefaultMaxResults = 1000;
    private const int BatchSize = 32;
    private const long CrawlScopeCacheTtlMs = 30_000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long CachedAtMs, bool Indexed)> CrawlScopeCache =
        new(StringComparer.OrdinalIgnoreCase);

    // ────────────────────────────────────────────────────────────────────
    //  Public API
    // ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns true if the Windows Search Indexer includes the given folder path
    /// in its crawl scope. Returns false if the path is not indexed, the indexer
    /// service is stopped, or COM initialization fails.
    /// </summary>
    public static bool IsPathIndexed(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        if (folderPath.StartsWith(@"\\", StringComparison.Ordinal) || folderPath.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var url = ToFileUrl(folderPath);
        var now = Environment.TickCount64;
        if (CrawlScopeCache.TryGetValue(url, out var cached)
            && now - cached.CachedAtMs < CrawlScopeCacheTtlMs)
        {
            return cached.Indexed;
        }

        bool indexed;
        try
        {
            var manager = (ISearchManager)new CSearchManager();
            var catalog = manager.GetCatalog(CatalogName);
            var scopeManager = catalog.GetCrawlScopeManager();

            int hr = scopeManager.IncludedInCrawlScope(url, out int isIncluded);
            indexed = hr == 0 && isIncluded != 0;
        }
        catch
        {
            // Windows Search service stopped, COM unavailable, etc.
            indexed = false;
        }

        if (CrawlScopeCache.Count > 256)
        {
            CrawlScopeCache.Clear();
        }

        CrawlScopeCache[url] = (now, indexed);
        return indexed;
    }

    /// <summary>
    /// Queries the Windows Search Indexer for files matching the given criteria.
    /// Returns results as <see cref="SearchResult"/> items compatible with the existing
    /// search result pipeline.
    /// </summary>
    /// <param name="query">User search text (filename substring, glob, or AQS).</param>
    /// <param name="folderScope">Folder path to restrict the search scope.</param>
    /// <param name="options">Search options matching the IPC contract.</param>
    /// <param name="onBatch">Optional callback for streaming batch results to the UI.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Array of all matching search results.</returns>
    public static async Task<SearchResult[]> SearchIndexAsync(
        string query,
        string folderScope,
        SearchOptions options,
        Action<SearchResult[]>? onBatch = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query)) return [];
        if (!FolderSlots.Wait(0, ct))
            throw new IndexSearchUnavailableException("Windows Search is still busy.", new TimeoutException());
        try { return await SearchCoreAsync(query, folderScope, options, onBatch, ct, filenamesOnly: false).ConfigureAwait(false); }
        finally { FolderSlots.Release(); }
    }

    // Limit outstanding provider work. OleDb calls can remain in the provider after the user
    // replaces the query, even though the UI has already stopped waiting.
    private static readonly SemaphoreSlim FolderSlots = new(2, 2);
    private static readonly SemaphoreSlim FilenameSlots = new(2, 2);
    public static async Task<SearchResult[]> SearchFileNamesAsync(
        string query, SearchOptions options, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query)) return [];
        if (query.Length > 1024 || query.Contains('\0')) throw new ArgumentException("Enter a shorter filename.");
        await FilenameSlots.WaitAsync(ct).ConfigureAwait(false);
        try { return await SearchCoreAsync(query, "", options, null, ct, filenamesOnly: true).ConfigureAwait(false); }
        finally { FilenameSlots.Release(); }
    }

    private static Task<SearchResult[]> SearchCoreAsync(
        string query, string folderScope, SearchOptions options, Action<SearchResult[]>? onBatch, CancellationToken ct, bool filenamesOnly)
    {
        return Task.Run(() => WithProviderRecoveryAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return Array.Empty<SearchResult>();
            }

            var results = new List<SearchResult>();

            var (connectionString, sql) = BuildQuery(query, folderScope, options, filenamesOnly);
            if (connectionString is null || sql is null)
            {
                throw new IndexSearchUnavailableException("Windows Search did not supply a connection or query.", new InvalidOperationException());
            }

            var maxResults = options.MaxResults ?? DefaultMaxResults;
            var batch = new List<SearchResult>(BatchSize);

            using var conn = new OleDbConnection(connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            using var cmd = new OleDbCommand(sql, conn);
            if (filenamesOnly) cmd.CommandTimeout = 5;
            using var reader = (OleDbDataReader)await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

            var coverage = options.Coverage = new SearchCompleteEvent { SearchId = options.SearchId };
            var rowsRead = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rowsRead++;
                if (results.Count >= maxResults)
                {
                    break;
                }

                ct.ThrowIfCancellationRequested();

                var result = ReadRow(reader, options);
                if (result is null)
                {
                    continue;
                }

                if (filenamesOnly && (!Path.IsPathFullyQualified(result.Path)
                    || !result.Name.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
                if (!PassesClientFilters(result, options)) continue;
                if (!WithinDepth(folderScope, result.Path, options.MaxDepth))
                {
                    coverage.DepthExcluded++;
                    continue;
                }

                results.Add(result);
                batch.Add(result);

                if (batch.Count >= BatchSize)
                {
                    onBatch?.Invoke(batch.ToArray());
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                onBatch?.Invoke(batch.ToArray());
            }

            coverage.Count = results.Count;
            coverage.Limited = results.Count >= maxResults || rowsRead >= QueryRows(options);

            // Sort directories first, then by name, matching the Rust backend convention.
            results.Sort((a, b) =>
            {
                int dirCompare = b.IsDir.CompareTo(a.IsDir);
                return dirCompare != 0
                    ? dirCompare
                    : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return results.ToArray();
        }, ct), ct);
    }

    /// <summary>
    /// The index can stop between query creation and opening, executing or reading the last row.
    /// Keep syntax and argument errors visible. Cancellation must never start a second search.
    /// </summary>
    internal static async Task<SearchResult[]> WithProviderRecoveryAsync(
        Func<Task<SearchResult[]>> read,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception exception) when (ProviderUnavailable(exception))
        {
            ct.ThrowIfCancellationRequested();
            throw new IndexSearchUnavailableException("The Windows Search index is unavailable.", exception);
        }
    }

    private static bool ProviderUnavailable(Exception exception)
    {
        if (exception is TimeoutException or PlatformNotSupportedException)
        {
            return true;
        }

        // DB_E_ERRORSINCOMMAND and E_INVALIDARG belong to the request. Falling back on these
        // would silently treat a bad index query as a literal filesystem search.
        if (exception.HResult is unchecked((int)0x80040E14) or unchecked((int)0x80070057))
        {
            return false;
        }

        if (exception is OleDbException databaseError)
        {
            foreach (OleDbError error in databaseError.Errors)
            {
                if (error.SQLState?.StartsWith("42", StringComparison.Ordinal) == true)
                {
                    return false;
                }
            }

            return true;
        }

        return exception is COMException && exception.HResult is
            unchecked((int)0x80040154) or // REGDB_E_CLASSNOTREG
            unchecked((int)0x800401FD) or // CO_E_OBJNOTCONNECTED
            unchecked((int)0x80010108) or // RPC_E_DISCONNECTED
            unchecked((int)0x800706BA) or // RPC_S_SERVER_UNAVAILABLE
            unchecked((int)0x800706BE) or // RPC_S_CALL_FAILED
            unchecked((int)0x80070422) or // ERROR_SERVICE_DISABLED
            unchecked((int)0x80070426) or // ERROR_SERVICE_NOT_ACTIVE
            unchecked((int)0x80080005);   // CO_E_SERVER_EXEC_FAILURE
    }

    // ────────────────────────────────────────────────────────────────────
    //  Query building
    // ────────────────────────────────────────────────────────────────────

    internal static string FilenameSql(string query, SearchOptions options)
    {
        // Literal filename search is deliberately independent of the user's AQS language.
        // SQL wildcard characters can broaden the candidate set. The result loop checks the
        // literal substring as well, before a row can be returned.
        var literal = query.Replace("'", "''", StringComparison.Ordinal);
        var columns = SelectColumns.Replace("System.ItemName,", "System.FileName,", StringComparison.Ordinal);
        var limit = Math.Clamp(QueryRows(options), 1, 50_000);
        return $"SELECT TOP {limit} {columns} FROM SYSTEMINDEX WHERE System.ItemUrl LIKE 'file:%' " +
            $"AND System.FileName LIKE '%{literal}%' " + BuildWhereRestrictions("", options);
    }

    private static (string? connectionString, string? sql) BuildQuery(
        string query,
        string folderScope,
        SearchOptions options,
        bool filenamesOnly)
    {
        var manager = (ISearchManager)new CSearchManager();
        var catalog = manager.GetCatalog(CatalogName);
        var helper = catalog.GetQueryHelper();

        if (filenamesOnly)
            return (helper.get_ConnectionString(), FilenameSql(query, options));
        helper.put_QuerySelectColumns(SelectColumns);
        helper.put_QueryMaxResults(QueryRows(options));

        // Build WHERE restrictions for folder scope and filters.
        var restrictions = BuildWhereRestrictions(folderScope, options);
        if (!string.IsNullOrEmpty(restrictions))
        {
            helper.put_QueryWhereRestrictions(restrictions);
        }

        // Sort directories first, then by name.
        helper.put_QuerySorting("System.ItemType DESC, System.ItemName ASC");

        // Content search: enable full-text matching when requested.
        if (options.ContentSearch)
        {
            helper.put_QueryContentProperties("System.Search.Contents");
        }

        var sql = helper.GenerateSQLFromUserQuery(query);
        var connectionString = helper.get_ConnectionString();

        return (connectionString, sql);
    }

    /// <summary>
    /// The restrictions added to the generated query. Every value is put into a quoted SQL
    /// string, so a quote in it is doubled: left as it was, it ended the string, and the query
    /// failed and returned nothing.
    /// </summary>
    internal static string BuildWhereRestrictions(string folderScope, SearchOptions options)
    {
        static string Quoted(string value) => value.Replace("'", "''");

        var parts = new List<string>();

        // Scope restriction: SCOPE includes subfolders recursively.
        if (!string.IsNullOrWhiteSpace(folderScope))
        {
            parts.Add($"AND SCOPE='file:{Quoted(folderScope)}'");
        }

        // File type filter.
        if (options.FileTypes is { Length: > 0 })
        {
            var extClauses = options.FileTypes
                .Select(ext => $"System.FileExtension = '.{Quoted(ext.TrimStart('.'))}'")
                .ToArray();
            parts.Add($"AND ({string.Join(" OR ", extClauses)})");
        }

        // Size filters.
        if (options.MinSize is > 0)
        {
            parts.Add($"AND System.Size >= {options.MinSize.Value}");
        }

        if (options.MaxSize is > 0)
        {
            parts.Add($"AND System.Size <= {options.MaxSize.Value}");
        }

        // Date filters.
        if (!string.IsNullOrEmpty(options.DateAfter))
        {
            parts.Add($"AND System.DateModified >= '{Quoted(options.DateAfter)}'");
        }

        if (!string.IsNullOrEmpty(options.DateBefore))
        {
            parts.Add($"AND System.DateModified <= '{Quoted(options.DateBefore)}'");
        }

        return string.Join(' ', parts);
    }

    // ────────────────────────────────────────────────────────────────────
    //  Row reading & filtering
    // ────────────────────────────────────────────────────────────────────

    private static SearchResult? ReadRow(OleDbDataReader reader, SearchOptions options)
    {
        try
        {
            var name = reader.IsDBNull(0) ? "" : reader.GetString(0);
            var path = reader.IsDBNull(1) ? "" : reader.GetString(1);
            var size = reader.IsDBNull(2) ? 0UL : (ulong)Convert.ToInt64(reader.GetValue(2));
            var modified = reader.IsDBNull(3)
                ? "-"
                : reader.GetDateTime(3).ToString("yyyy-MM-dd HH:mm");
            var extension = reader.IsDBNull(4) ? "" : reader.GetString(4).TrimStart('.');
            var typeText = reader.IsDBNull(5) ? "" : reader.GetString(5);

            // Detect directories from System.Kind or System.ItemTypeText.
            // System.Kind is null/empty for folders, and "folder" appears in typeText.
            var kind = reader.IsDBNull(6) ? "" : reader.GetValue(6)?.ToString() ?? "";
            var indexedAttributes = reader.FieldCount > 7 && !reader.IsDBNull(7)
                ? (FileAttributes?)Convert.ToUInt32(reader.GetValue(7)) : null;
            var isDir = indexedAttributes?.HasFlag(FileAttributes.Directory) ??
                        (kind.Contains("folder", StringComparison.OrdinalIgnoreCase)
                         || typeText.Contains("folder", StringComparison.OrdinalIgnoreCase));

            // Filter hidden files from the indexed System.FileAttributes column (falling back
            // to disk only when the indexer omitted the attribute column).
            if (!options.IncludeHidden)
            {
                if (name.StartsWith('.'))
                {
                    return null;
                }

                if (indexedAttributes is { } attrs)
                {
                    if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        return null;
                    }
                }
                else if (IsHiddenPath(path))
                {
                    return null;
                }
            }

            return new SearchResult
            {
                Name = name,
                Path = path,
                IsDir = isDir,
                Size = size,
                Modified = modified,
                Extension = extension.ToLowerInvariant(),
                MatchType = "index",
            };
        }
        catch (Exception error) when (error is InvalidCastException or FormatException or OverflowException)
        {
            // A malformed field can be skipped. A failed connection must reach the recovery handler.
            return null;
        }
    }

    /// <summary>
    /// How many rows the index is asked for. With a depth limit, rows below that depth are dropped here and do
    /// not count toward the results asked for, so more rows are asked for than results are wanted.
    /// </summary>
    internal static int QueryRows(SearchOptions options)
    {
        var wanted = Math.Max(1, options.MaxResults ?? DefaultMaxResults);
        return options.MaxDepth is null ? wanted : (int)Math.Min(int.MaxValue, Math.Max(10_000L, wanted * 10L));
    }

    /// <summary>
    /// Whether the walk of a folder that is not indexed would have found <paramref name="path"/>: the index
    /// searches <paramref name="folderScope"/> to any depth, and the walk stops at
    /// <paramref name="maxDepth"/>. The folder's own entries are at depth 0; the walk goes into a folder only
    /// while it is above that depth, so a result lies at most <paramref name="maxDepth"/> folders down.
    /// </summary>
    internal static bool WithinDepth(string folderScope, string path, int? maxDepth)
    {
        if (maxDepth is not { } depth || string.IsNullOrEmpty(folderScope) || string.IsNullOrEmpty(path))
        {
            return true;
        }

        var root = folderScope.TrimEnd('\\', '/');
        if (path.Length <= root.Length || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            // Not below the folder as it is written here: the index chose it, and it is not for this to drop.
            return true;
        }

        var below = path[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return below.Length - 1 <= Math.Max(0, depth);
    }

    /// <summary>
    /// Applies client-side filters that could not be pushed into the SQL query,
    /// such as case-sensitive name matching.
    /// </summary>
    private static bool PassesClientFilters(SearchResult result, SearchOptions options)
    {
        // The indexer handles most filters via SQL, but case-sensitive matching
        // must be validated client-side since Windows Search is always case-insensitive.
        if (options.CaseSensitive && !string.IsNullOrEmpty(options.Query))
        {
            var nameMatch = result.Name.Contains(options.Query, StringComparison.Ordinal);
            // For content search, we can't validate content matches client-side,
            // so only filter name-match requests case-sensitively.
            if (!nameMatch && !options.ContentSearch)
            {
                return false;
            }
        }

        return true;
    }

    // ────────────────────────────────────────────────────────────────────
    //  Helpers
    // ────────────────────────────────────────────────────────────────────

    private static string ToFileUrl(string path)
    {
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        // Normalize trailing separator.
        var normalized = path.TrimEnd('\\', '/');
        return $"file:{normalized}";
    }

    private static bool IsHiddenPath(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.Hidden) != 0 || (attrs & FileAttributes.System) != 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// The Windows Search index could not be asked, so nothing is known about what it would have found. The
/// folder can still be searched by walking it.
/// </summary>
public sealed class IndexSearchUnavailableException(string message, Exception inner) : Exception(message, inner);
