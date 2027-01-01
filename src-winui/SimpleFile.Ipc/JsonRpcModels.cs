using System.Text.Json.Serialization;

namespace SimpleFile.Ipc;

public sealed class JsonRpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = Protocol.JsonRpc;

    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("method")]
    public required string Method { get; set; }

    [JsonPropertyName("params")]
    public object? Params { get; set; }
}

public sealed class HandshakeParams
{
    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; } = Protocol.Version;

    [JsonPropertyName("clientName")]
    public string ClientName { get; set; } = Protocol.ClientName;

    [JsonPropertyName("authToken")]
    public string AuthToken { get; set; } = "";

    [JsonPropertyName("binaryHotFrames")]
    public bool BinaryHotFrames { get; set; } = true;
}

public sealed class HandshakeResult
{
    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; }

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = "";

    [JsonPropertyName("identifier")]
    public string Identifier { get; set; } = "";

    [JsonPropertyName("methodCount")]
    public int MethodCount { get; set; }

    [JsonPropertyName("explorerBrowserMethods")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ExplorerBrowserMethods { get; set; }

    [JsonPropertyName("binaryHotFrames")]
    public bool BinaryHotFrames { get; set; }

    [JsonPropertyName("transferRequestFrames")]
    public bool TransferRequestFrames { get; set; }

    [JsonPropertyName("binaryFrameVersion")]
    public int BinaryFrameVersion { get; set; }
}

public sealed class HealthResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; }

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = "";
}

public sealed class PathParams
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }
}

public sealed class ListDirectoryParams
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("mode")]
    public string? Mode { get; init; }

    [JsonPropertyName("finalEntries")]
    public bool? FinalEntries { get; init; }

    [JsonPropertyName("sortBy")]
    public string? SortBy { get; init; }

    [JsonPropertyName("sortAscending")]
    public bool? SortAscending { get; init; }

    [JsonPropertyName("filter")]
    public string? Filter { get; init; }

    [JsonPropertyName("includeHidden")]
    public bool? IncludeHidden { get; init; }
}

public sealed class OpenListingViewParams
{
    [JsonPropertyName("viewId")]
    public required string ViewId { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("sortBy")]
    public string? SortBy { get; init; }

    [JsonPropertyName("sortAscending")]
    public bool? SortAscending { get; init; }

    [JsonPropertyName("foldersFirst")]
    public bool? FoldersFirst { get; init; }

    [JsonPropertyName("includeHidden")]
    public bool? IncludeHidden { get; init; }

    [JsonPropertyName("filter")]
    public string? Filter { get; init; }

    [JsonPropertyName("locale")]
    public string? Locale { get; init; }

    [JsonPropertyName("numericNames")]
    public bool? NumericNames { get; init; }

    [JsonPropertyName("pageSize")]
    public uint? PageSize { get; init; }

    [JsonPropertyName("reload")]
    public bool? Reload { get; init; }

    [JsonPropertyName("reuse")]
    public bool? Reuse { get; init; }
}

public sealed class SelectDirectoryParams
{
    [JsonPropertyName("defaultPath")]
    public string? DefaultPath { get; init; }
}
