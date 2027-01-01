using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace SimpleFile.Ipc;

internal readonly record struct IpcResultPayload(JsonElement? JsonElement, object? TypedValue, bool HasTypedValue)
{
    public static IpcResultPayload FromJson(JsonElement element) => new(element, null, false);

    public static IpcResultPayload FromTyped(object? value) => new(null, value, true);
}

public sealed partial class NamedPipeJsonClient : ISimpleFileIpc
{
    private readonly NamedPipeClientStream _pipe;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<IpcResultPayload>> _pending = new();
    private readonly object _handlersLock = new();
    private readonly Dictionary<string, List<Subscription>> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InboundRequestHandler> _requestHandlers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _loopCts = new();
    private readonly Task _receiveLoop;
    private readonly byte[] _headerBuffer = new byte[4];

    private int _nextId;
    private int _disposed;

    // Written by the read loop and read by every caller: a caller must see the loop's end at once.
    private volatile bool _connected;
    private volatile bool _transferRequestFrames;

    private readonly Func<string, bool>? _allowRequest;

    private NamedPipeJsonClient(NamedPipeClientStream pipe, Func<string, bool>? allowRequest)
    {
        _pipe = pipe;
        _allowRequest = allowRequest;
        _connected = true;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    public bool IsConnected => _connected;

    public int InFlightCount => _pending.Count;

    public event EventHandler<Exception?>? Disconnected;

    public static Task<NamedPipeJsonClient> ConnectAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(pipeName, timeout, PipeOptions.None, verifyServer: null, cancellationToken);

    /// <summary>
    /// Connects with <paramref name="options"/> added to <see cref="PipeOptions.Asynchronous"/> (the plugin host adds
    /// <see cref="PipeOptions.CurrentUserOnly"/>), then calls <paramref name="verifyServer"/> with the connected pipe
    /// before a single byte is read or written; if it throws, the pipe is closed and the exception propagates.
    /// </summary>
    public static Task<NamedPipeJsonClient> ConnectAsync(
        string pipeName,
        TimeSpan timeout,
        PipeOptions options,
        Action<NamedPipeClientStream>? verifyServer,
        CancellationToken cancellationToken) =>
        ConnectAsync(pipeName, timeout, options, verifyServer, cancellationToken, null);

    /// <summary>Bind an outbound method policy before the first request on this connection.</summary>
    public static async Task<NamedPipeJsonClient> ConnectAsync(
        string pipeName,
        TimeSpan timeout,
        PipeOptions options,
        Action<NamedPipeClientStream>? verifyServer,
        CancellationToken cancellationToken,
        Func<string, bool>? allowRequest)
    {
        var name = pipeName.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
            ? pipeName["\\\\.\\pipe\\".Length..]
            : pipeName;

        var pipe = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | options);

        try
        {
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            verifyServer?.Invoke(pipe);
            return new NamedPipeJsonClient(pipe, allowRequest);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<HandshakeResult> HandshakeAsync(string authToken, CancellationToken cancellationToken = default)
    {
        var handshake = await InvokeAsync<HandshakeResult>(
            Protocol.HandshakeMethod,
            new HandshakeParams { AuthToken = authToken },
            cancellationToken).ConfigureAwait(false);
        _transferRequestFrames = handshake.TransferRequestFrames;
        return handshake;
    }

    public Task WatchDirectoriesAsync(string[] paths, CancellationToken ct = default)
    {
        if (paths.Length == 0)
        {
            return UnwatchDirectoryAsync(ct);
        }

        return InvokeAsync<object?>(
            Protocol.WatchDirectoryMethod,
            new { path = paths[0], paths },
            ct);
    }

    public async Task<SearchResult[]> SearchFilesAsync(
        SearchOptions options,
        Action<SearchResult[]>? onBatch = null,
        Action<int>? onComplete = null,
        CancellationToken ct = default)
    {
        var searchId = options.SearchId;
        var useOrder = onBatch is not null && !string.IsNullOrEmpty(searchId) && (options.MaxResults ?? 1000) <= 250_000;
        var received = new List<SearchResult>();
        int? completed = null;
        using var batchSubscription = onBatch is null ? null :
            On<SearchResultsBatchEvent>(Protocol.SearchResultsBatchEvent, batch =>
            {
                if (!SearchEventMatches(searchId, batch.SearchId)) return;
                if (useOrder)
                {
                    foreach (var row in batch.Results) received.Add(row.Snapshot());
                }
                onBatch(batch.Results);
            });

        options.Coverage = null;
        using var completeSubscription = On<SearchCompleteEvent>(Protocol.SearchCompleteEvent, complete =>
        {
            if (!SearchEventMatches(searchId, complete.SearchId)) return;
            completed = complete.Count;
            options.Coverage = complete;
            onComplete?.Invoke(complete.Count);
        });

        // The pipe delivers notifications before the terminal response. An older
        // service can ignore stream_order and still send its full array (JSON or binary).
        return await InvokeAllocatedAsync<SearchResult[]>(AllocateId(), Protocol.SearchFilesMethod,
            new { options, stream_order = useOrder }, ct, payload =>
            {
                if (!useOrder || payload.JsonElement is not { ValueKind: JsonValueKind.Object } reply)
                    return DeserializeResult<SearchResult[]>(Protocol.SearchFilesMethod, payload);
                return InSearchOrder(reply, received, completed);
            }).ConfigureAwait(false);
    }

    private static SearchResult[] InSearchOrder(JsonElement reply, List<SearchResult> received, int? completed)
    {
        if (!reply.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Array
            || received.Count != completed || order.GetArrayLength() != received.Count)
            throw new IpcException(Protocol.ErrInternal, "Incomplete search results. Run the search again.");

        var sorted = new SearchResult[received.Count];
        var seen = new bool[received.Count];
        var i = 0;
        foreach (var position in order.EnumerateArray())
        {
            if (position.ValueKind != JsonValueKind.Number || !position.TryGetInt32(out var index)
                || (uint)index >= (uint)received.Count || seen[index])
                throw new IpcException(Protocol.ErrInternal, "Invalid search result order. Run the search again.");
            sorted[i++] = received[index];
            seen[index] = true;
        }
        return sorted;
    }

    private static bool SearchEventMatches(string? expectedSearchId, string? eventSearchId)
    {
        return string.IsNullOrEmpty(expectedSearchId)
            ? string.IsNullOrEmpty(eventSearchId)
            : string.Equals(expectedSearchId, eventSearchId, StringComparison.Ordinal);
    }

    public async Task<DirectoryListing> ListDirectoryAsync(
        string path,
        Action<DirectoryListingChunk>? onChunk = null,
        CancellationToken cancellationToken = default,
        ListDirectoryOptions? options = null)
    {
        var requestId = AllocateId();
        var streamedEntries = new List<FileEntry>();
        IDisposable? subscription = null;
        if (onChunk is not null || options?.FinalEntries == false)
        {
            subscription = On<DirectoryListingChunkNotification>(
                Protocol.ListDirectoryChunkEvent,
                notification =>
                {
                    if (notification.RequestId == requestId)
                    {
                        var chunk = NormalizeListingChunk(notification.ToChunk());
                        if (options?.FinalEntries == false)
                        {
                            lock (streamedEntries)
                            {
                                streamedEntries.AddRange(chunk.Entries);
                            }
                        }

                        onChunk?.Invoke(chunk);
                    }
                });
        }

        try
        {
            var listing = await InvokeAllocatedAsync<DirectoryListing>(
                    requestId,
                    Protocol.ListDirectoryMethod,
                    BuildListDirectoryParams(path, options),
                    cancellationToken)
                .ConfigureAwait(false);
            NormalizeListing(listing);
            if (options?.FinalEntries == false && listing.Entries.Count == 0)
            {
                lock (streamedEntries)
                {
                    listing.Entries = [.. streamedEntries];
                }
            }

            return listing;
        }
        finally
        {
            subscription?.Dispose();
        }
    }

    /// <summary>
    /// Opens the service-held view of a folder (or, for the same view and folder, only re-sorts and re-filters
    /// it) and returns its first page. <paramref name="onPreview"/> receives the folder's first entries while a
    /// slow folder is still being enumerated; the rest is read in pages with
    /// <see cref="GetListingViewRangeAsync"/>.
    /// </summary>
    public async Task<ListingViewPage> OpenListingViewAsync(
        ListingViewRequest request,
        Action<DirectoryListingChunk>? onPreview = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = AllocateId();
        var subscription = onPreview is null
            ? null
            : On<DirectoryListingChunkNotification>(
                Protocol.ListDirectoryChunkEvent,
                notification =>
                {
                    if (notification.RequestId == requestId)
                    {
                        onPreview(NormalizeListingChunk(notification.ToChunk()));
                    }
                });
        try
        {
            var page = await InvokeAllocatedAsync<ListingViewPage>(
                    requestId,
                    Protocol.OpenListingViewMethod,
                    new OpenListingViewParams
                    {
                        ViewId = request.ViewId,
                        Path = request.Path,
                        SortBy = request.SortBy,
                        SortAscending = request.SortAscending,
                        FoldersFirst = request.FoldersFirst,
                        IncludeHidden = request.IncludeHidden,
                        Filter = string.IsNullOrWhiteSpace(request.Filter) ? null : request.Filter,
                        Locale = string.IsNullOrWhiteSpace(request.Locale) ? null : request.Locale,
                        NumericNames = request.NumericNames ? true : null,
                        PageSize = request.PageSize == 0 ? null : request.PageSize,
                        Reload = request.Reload ? true : null,
                        Reuse = request.Reuse ? true : null,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            NormalizeEntries(page.Path, page.Entries);
            return page;
        }
        finally
        {
            subscription?.Dispose();
        }
    }

    public Task<ListingViewPage> LocateListingEntryAsync(string viewId, string name, bool prefix, CancellationToken ct = default) =>
        InvokeListingViewPageAsync(Protocol.GetListingViewRangeMethod,
            new { viewId, offset = 0, count = 1, seekName = name, prefix }, ct);

    // A page of an ordinary folder carries names only: the paths and extensions are rebuilt here.
    private async Task<ListingViewPage> InvokeListingViewPageAsync(
        string method,
        object args,
        CancellationToken cancellationToken)
    {
        var page = await InvokeAllocatedAsync<ListingViewPage>(AllocateId(), method, args, cancellationToken)
            .ConfigureAwait(false);
        NormalizeEntries(page.Path, page.Entries);
        return page;
    }

    /// <summary>Puts back the path and extension a listing view delta's entries leave out.</summary>
    public static void NormalizeListingViewDelta(string folderPath, ListingViewDelta delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        foreach (var change in delta.Changes)
        {
            if (change.Entry is { } entry)
            {
                NormalizeEntries(folderPath, [entry]);
            }

            // The name the entry had becomes the path it had. A name holds no separator, so a delta that passes
            // here twice is left as the first pass made it.
            if (change.RenamedFrom is { Length: > 0 } hadName && hadName.IndexOfAny(['\\', '/']) < 0)
            {
                change.RenamedFrom = JoinEntryPath(folderPath, hadName);
            }
        }
    }

    public async Task InvokeAsync(string method, object? args, CancellationToken cancellationToken = default)
    {
        _ = await InvokeAllocatedAsync<object?>(AllocateId(), method, args, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<TResult> InvokeAsync<TResult>(
        string method,
        object? args,
        CancellationToken cancellationToken = default)
    {
        return InvokeAllocatedAsync<TResult>(AllocateId(), method, args, cancellationToken);
    }

    public IDisposable On<T>(string eventName, Action<T> handler)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(handler);

        var subscription = new Subscription(
            this,
            eventName,
            payload =>
            {
                var value = payload.Deserialize<T>(IpcJson.Options);
                if (value is not null)
                {
                    handler(value);
                }
            },
            value =>
            {
                if (value is T typed)
                {
                    handler(typed);
                }
                else if (value is null && default(T) is null)
                {
                    handler(default!);
                }
            });

        lock (_handlersLock)
        {
            if (!_handlers.TryGetValue(eventName, out var list))
            {
                list = [];
                _handlers[eventName] = list;
            }

            list.Add(subscription);
        }

        return subscription;
    }

    public IDisposable OnRequest(string method, InboundRequestHandler handler)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlersLock)
        {
            _requestHandlers[method] = handler;
        }

        return new RequestRegistration(this, method, handler);
    }

    private void RemoveRequestHandler(string method, InboundRequestHandler handler)
    {
        lock (_handlersLock)
        {
            if (_requestHandlers.TryGetValue(method, out var current) && ReferenceEquals(current, handler))
            {
                _requestHandlers.Remove(method);
            }
        }
    }

    private sealed class RequestRegistration(NamedPipeJsonClient client, string method, InboundRequestHandler handler) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                client.RemoveRequestHandler(method, handler);
            }
        }
    }

    private async Task<TResult> InvokeAllocatedAsync<TResult>(
        int id,
        string method,
        object? args,
        CancellationToken cancellationToken,
        Func<IpcResultPayload, TResult>? readReply = null)
    {
        var sw = Stopwatch.StartNew();

        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // Guard both generated and raw calls before allocating pending state
        // or serializing a normal or multi-frame transfer request.
        if (_allowRequest is not null && !_allowRequest(method))
            throw new IpcException(Protocol.ErrInvalidRequest, "This operation is disabled for the current file service session.");
        if (!IsConnected)
        {
            throw IpcException.Transport("IPC client is not connected.");
        }

        var completion = new TaskCompletionSource<IpcResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
        {
            throw new IpcException(Protocol.ErrInternal, $"Duplicate IPC request id {id}.");
        }

        // The read loop fails the calls that are waiting once, when it ends, and it can end between the check
        // above and the line that added this call. Looked at again now, after the call is in the table: either
        // the loop sees this call when it ends, or this line sees that the loop has ended.
        if (!IsConnected || Volatile.Read(ref _disposed) != 0)
        {
            _pending.TryRemove(id, out _);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            throw IpcException.Transport("IPC client is not connected.");
        }

        // Cancel only drops this await. It must not write a JSON-RPC cancel;
        // backend cancellation stays named commands when those exist.
        using var registration = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        if (cancellationToken.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            var request = new JsonRpcRequest
            {
                Id = id,
                Method = method,
                Params = args,
            };
            var requestPayload = JsonSerializer.SerializeToUtf8Bytes(request, IpcJson.Options);
            var streamTransfer = requestPayload.Length > Protocol.MaxFrameBytes && _transferRequestFrames
                && method is Protocol.CopyWithProgressMethod or Protocol.MoveWithProgressMethod;
            await WriteFrameAsync(requestPayload, _loopCts.Token, cancellationToken, streamTransfer).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            throw IpcException.Transport($"Failed to write IPC request '{method}'.", exception);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }

        IpcResultPayload resultPayload;
        try
        {
            resultPayload = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }

            throw;
        }

        sw.Stop();
        if (sw.ElapsedMilliseconds > 5)
            System.Diagnostics.Debug.WriteLine($"[IPC] {method} round-trip={sw.ElapsedMilliseconds}ms");

        return readReply is null ? DeserializeResult<TResult>(method, resultPayload) : readReply(resultPayload);
    }

    private static TResult DeserializeResult<TResult>(string method, IpcResultPayload payload)
    {
        if (payload.HasTypedValue)
        {
            if (payload.TypedValue is TResult typed)
            {
                return typed;
            }

            if (payload.TypedValue is null && default(TResult) is null)
            {
                return default!;
            }

            throw new IpcException(
                Protocol.ErrInternal,
                $"IPC method '{method}' returned binary {payload.TypedValue?.GetType().Name ?? "null"}, not {typeof(TResult).Name}.");
        }

        var element = payload.JsonElement ?? default;
        if (element.ValueKind == JsonValueKind.Undefined || element.ValueKind == JsonValueKind.Null)
        {
            if (default(TResult) is null)
            {
                return default!;
            }

            throw new IpcException(Protocol.ErrInternal, $"IPC method '{method}' returned no result.");
        }

        if (typeof(TResult) == typeof(string))
        {
            var text = element.ValueKind == JsonValueKind.String
                ? element.GetString() ?? ""
                : element.GetRawText();
            return (TResult)(object)text;
        }

        return element.Deserialize<TResult>(IpcJson.Options)
            ?? throw new IpcException(Protocol.ErrInternal, $"IPC method '{method}' returned no result.");
    }

    private int AllocateId()
    {
        return Interlocked.Increment(ref _nextId);
    }

    private static object BuildListDirectoryParams(string path, ListDirectoryOptions? options)
    {
        if (options is null)
        {
            return new PathParams { Path = path };
        }

        return new ListDirectoryParams
        {
            Path = path,
            Mode = options.Mode,
            FinalEntries = options.FinalEntries,
            SortBy = options.SortBy,
            SortAscending = options.SortAscending,
            Filter = options.Filter,
            IncludeHidden = options.IncludeHidden,
        };
    }

    private static DirectoryListingChunk NormalizeListingChunk(DirectoryListingChunk chunk)
    {
        NormalizeEntries(chunk.Path, chunk.Entries);
        return chunk;
    }

    private static void NormalizeListing(DirectoryListing listing)
    {
        NormalizeEntries(listing.Path, listing.Entries);
    }

    private static void NormalizeEntries(string basePath, IReadOnlyList<FileEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry.Path))
            {
                entry.Path = JoinEntryPath(basePath, entry.Name);
            }

            if (!entry.IsDir && string.IsNullOrEmpty(entry.Extension))
            {
                entry.Extension = System.IO.Path.GetExtension(entry.Name).TrimStart('.');
            }
        }
    }

    private static string JoinEntryPath(string basePath, string name)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return name;
        }

        var trimmed = basePath.Trim();
        if (trimmed == "/")
        {
            return "/" + name;
        }

        var clean = trimmed.TrimEnd('\\', '/');
        var separator = clean.Contains('/') && !clean.Contains('\\') ? '/' : '\\';
        return $"{clean}{separator}{name}";
    }

    private async Task ReceiveLoopAsync()
    {
        Exception? fault = null;
        try
        {
            while (_disposed == 0 && !_loopCts.IsCancellationRequested)
            {
                await ReceiveFrameAsync(_loopCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_disposed != 0 || _loopCts.IsCancellationRequested)
        {
            // Clean shutdown.
        }
        catch (Exception exception)
        {
            fault = exception;
        }
        finally
        {
            _connected = false;
            if (_disposed == 0)
            {
                FailAllPending(IpcException.Transport("IPC pipe closed.", fault));
                try
                {
                    Disconnected?.Invoke(this, fault);
                }
                catch
                {
                    // Subscriber failures must not escape the receive loop.
                }
            }
            else
            {
                FailAllPending(new ObjectDisposedException(nameof(NamedPipeJsonClient)));
            }
        }
    }

    private void HandlePayload(ReadOnlyMemory<byte> payload)
    {
        var sw = Stopwatch.StartNew();
        var isBinary = false;

        try
        {
            if (BinaryFrameCodec.TryDecode(payload.Span, out var binaryMessage))
            {
                isBinary = true;
                HandleBinaryPayload(binaryMessage!);
                return;
            }

            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;

            if (IsInboundRequest(root, out var inboundId))
            {
                DispatchInboundRequest(root, inboundId);
                return;
            }

            if (IsNotification(root))
            {
                DispatchNotification(root);
                return;
            }

            if (!root.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.Number
                || !idElement.TryGetInt32(out var id))
            {
                return;
            }

            // Decode before removing the completion. If decoding throws, receive-loop cleanup
            // must still be able to fault this request, including calls without a deadline.
            if (!_pending.ContainsKey(id))
            {
                return;
            }

            if (root.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind != JsonValueKind.Null)
            {
                IpcException error;
                if (errorElement.ValueKind == JsonValueKind.Object
                    && errorElement.TryGetProperty("code", out var codeElement)
                    && codeElement.ValueKind == JsonValueKind.Number
                    && codeElement.TryGetInt32(out var code)
                    && errorElement.TryGetProperty("message", out var messageElement)
                    && messageElement.ValueKind == JsonValueKind.String)
                {
                    JsonElement? data = errorElement.TryGetProperty("data", out var dataElement)
                        ? dataElement.Clone()
                        : null;
                    error = new IpcException(code, messageElement.GetString()!, data);
                }
                else
                {
                    error = new IpcException(Protocol.ErrParse, "Malformed IPC error response.");
                }
                if (_pending.TryRemove(id, out var failed)) failed.TrySetException(error);
                return;
            }

            var resultElement = root.TryGetProperty("result", out var resElement)
                ? resElement.Clone()
                : default;
            if (_pending.TryRemove(id, out var pending))
                pending.TrySetResult(IpcResultPayload.FromJson(resultElement));
        }
        finally
        {
            sw.Stop();
            if (sw.ElapsedMilliseconds > 2)
                System.Diagnostics.Debug.WriteLine($"[IPC] deserialize time={sw.ElapsedMilliseconds}ms binary={isBinary}");
        }
    }

    private void HandleBinaryPayload(BinaryFrameMessage message)
    {
        if (message.ResponseId is int responseId)
        {
            if (_pending.TryRemove(responseId, out var pending))
            {
                pending.TrySetResult(IpcResultPayload.FromTyped(message.Payload));
            }

            return;
        }

        if (!string.IsNullOrEmpty(message.EventName))
        {
            DispatchTypedNotification(message.EventName, message.Payload);
        }
    }

    private static bool IsInboundRequest(JsonElement root, out int id)
    {
        id = 0;
        return root.TryGetProperty("method", out var method)
            && method.ValueKind == JsonValueKind.String
            && root.TryGetProperty("id", out var idElement)
            && idElement.ValueKind == JsonValueKind.Number
            && idElement.TryGetInt32(out id)
            && !root.TryGetProperty("result", out _)
            && !root.TryGetProperty("error", out _);
    }

    private void DispatchInboundRequest(JsonElement root, int id)
    {
        var method = root.GetProperty("method").GetString() ?? "";
        var paramsElement = root.TryGetProperty("params", out var p) ? p.Clone() : default;
        var token = _loopCts.Token;

        InboundRequestHandler? handler;
        lock (_handlersLock)
        {
            _requestHandlers.TryGetValue(method, out handler);
        }

        _ = Task.Run(async () =>
        {
            object reply;
            try
            {
                if (handler is null)
                {
                    reply = ErrorReply(id, Protocol.ErrMethodNotFound, $"Unknown host method '{method}'.");
                }
                else
                {
                    var result = await handler(paramsElement, token).ConfigureAwait(false);
                    reply = new { jsonrpc = Protocol.JsonRpc, id, result };
                }
            }
            catch (IpcException ex)
            {
                reply = ErrorReply(id, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                reply = ErrorReply(id, Protocol.ErrInternal, ex.Message);
            }

            try
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(reply, ReplyJsonOptions);
                await WriteFrameAsync(payload, token).ConfigureAwait(false);
            }
            catch
            {
                // Client disposed or pipe closed, or the result was unserializable; nothing more to do.
            }
        });
    }

    // IpcJson.Options drops null properties; a reply must always carry result or error.
    private static readonly JsonSerializerOptions ReplyJsonOptions = new(IpcJson.Options)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    private static object ErrorReply(int id, int code, string message) =>
        new { jsonrpc = Protocol.JsonRpc, id, error = new { code, message } };

    private static bool IsNotification(JsonElement root)
    {
        if (!root.TryGetProperty("method", out var method)
            || method.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        if (!root.TryGetProperty("id", out var id) || id.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        return !root.TryGetProperty("result", out _) && !root.TryGetProperty("error", out _);
    }

    private void DispatchNotification(JsonElement root)
    {
        var method = root.GetProperty("method").GetString();
        if (string.IsNullOrEmpty(method))
        {
            return;
        }

        if (!root.TryGetProperty("params", out var paramsElement))
        {
            paramsElement = default;
        }

        Subscription[] snapshot;
        lock (_handlersLock)
        {
            if (!_handlers.TryGetValue(method, out var list) || list.Count == 0)
            {
                return;
            }

            snapshot = [.. list];
        }

        foreach (var subscription in snapshot)
        {
            try
            {
                subscription.Invoke(paramsElement);
            }
            catch
            {
                // A handler must not tear down the receive loop.
            }
        }
    }

    private void DispatchTypedNotification(string eventName, object? payload)
    {
        Subscription[] snapshot;
        lock (_handlersLock)
        {
            if (!_handlers.TryGetValue(eventName, out var list) || list.Count == 0)
            {
                return;
            }

            snapshot = [.. list];
        }

        foreach (var subscription in snapshot)
        {
            try
            {
                subscription.Invoke(payload);
            }
            catch
            {
                // A handler must not tear down the receive loop.
            }
        }
    }

    private void FailAllPending(Exception exception)
    {
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.TrySetException(exception);
            }
        }
    }

    /// <summary>
    /// Writes one frame. <paramref name="caller"/> ends the wait for a turn to write, and a frame whose
    /// caller gave up while it waited is not sent. Once the write has begun only the session can stop it:
    /// half a frame would leave the pipe unreadable for every call after it.
    /// </summary>
    private async Task WriteFrameAsync(byte[] payload, CancellationToken cancellationToken,
        CancellationToken caller = default, bool streamTransfer = false)
    {
        if (streamTransfer && payload.Length > FrameCodec.MaxTransferRequestBytes)
            throw new InvalidOperationException("The transfer selection exceeds the maximum request size.");
        var frame = streamTransfer ? null : FrameCodec.Encode(payload);
        if (caller.CanBeCanceled)
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, caller);
            try
            {
                await _writeLock.WaitAsync(either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested)
            {
                throw new OperationCanceledException(caller);
            }
        }
        else
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            caller.ThrowIfCancellationRequested();
            if (frame is not null)
            {
                await _pipe.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Keep one write turn across the whole request. Even cancellation commands
                // follow the last part, so the service can register the pass before cancelling.
                try
                {
                    foreach (var part in FrameCodec.EncodeTransferRequest(payload))
                        await _pipe.WriteAsync(part, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await _pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            await _pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // The reader owns the bytes only until synchronous decoding finishes.
    // Escaping JSON elements are cloned and binary data has its own storage.
    // Pool ordinary frames, including listing pages, but do not keep a large
    // preview buffer or return readable plugin data to another pool user.
    private async Task ReceiveFrameAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_headerBuffer, cancellationToken).ConfigureAwait(false);
        var length = checked((int)FrameCodec.DecodeLength(_headerBuffer));
        var pool = length <= 1024 * 1024;
        var buffer = pool ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
        try
        {
            var frame = buffer.AsMemory(0, length);
            await ReadExactAsync(frame, cancellationToken).ConfigureAwait(false);
            HandlePayload(frame);
        }
        finally
        {
            if (pool) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private async Task ReadExactAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var remaining = buffer;
        while (!remaining.IsEmpty)
        {
            var read = await _pipe.ReadAsync(remaining, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("IPC pipe closed while reading a frame.");
            }

            remaining = remaining[read..];
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await _receiveLoop.ConfigureAwait(false);
        }
        catch
        {
        }

        FailAllPending(new ObjectDisposedException(nameof(NamedPipeJsonClient)));
        _connected = false;
        await _pipe.DisposeAsync().ConfigureAwait(false);
        _writeLock.Dispose();
        _loopCts.Dispose();
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_handlersLock)
        {
            if (_handlers.TryGetValue(subscription.EventName, out var list))
            {
                list.Remove(subscription);
                if (list.Count == 0)
                {
                    _handlers.Remove(subscription.EventName);
                }
            }
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly NamedPipeJsonClient _client;
        private readonly Action<JsonElement> _jsonHandler;
        private readonly Action<object?> _typedHandler;
        private int _disposed;

        public Subscription(
            NamedPipeJsonClient client,
            string eventName,
            Action<JsonElement> jsonHandler,
            Action<object?> typedHandler)
        {
            _client = client;
            EventName = eventName;
            _jsonHandler = jsonHandler;
            _typedHandler = typedHandler;
        }

        public string EventName { get; }

        public void Invoke(JsonElement payload)
        {
            if (_disposed != 0)
            {
                return;
            }

            _jsonHandler(payload);
        }

        public void Invoke(object? payload)
        {
            if (_disposed != 0)
            {
                return;
            }

            _typedHandler(payload);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            _client.Unsubscribe(this);
        }
    }
}
