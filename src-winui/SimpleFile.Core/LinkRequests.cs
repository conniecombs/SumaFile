using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>A link to make: its kind (<c>hard</c>, <c>symbolic</c>, <c>junction</c>), its target and its own path.</summary>
public sealed record LinkRequest(string Kind, string Target, string LinkPath);

/// <summary>A link that was made, with its identity as the file service gave it (for Undo).</summary>
public sealed record LinkMade(LinkRequest Request, string Path, string? Identity);

/// <summary>A link that was not made, and why in words.</summary>
public sealed record LinkNotMade(LinkRequest Request, string Message, bool NeedsElevation, bool NameTaken);

/// <summary>What a batch of links came to.</summary>
public sealed record LinksOutcome(IReadOnlyList<LinkMade> Made, IReadOnlyList<LinkNotMade> NotMade);

/// <summary>How the file service's refusals read for a person.</summary>
public static class LinkMessages
{
    private const string TakenPrefix = "CONFLICT: destination already exists: ";

    /// <summary>The refusal without its protocol prefix: a taken name says so, a missing right says how to get it.</summary>
    public static string ForPerson(string message)
    {
        if (message.StartsWith(TakenPrefix, StringComparison.Ordinal))
        {
            return $"The name is taken: {message[TakenPrefix.Length..]}";
        }

        if (message.StartsWith(Protocol.PrefixNeedsElevation, StringComparison.Ordinal))
        {
            return message[Protocol.PrefixNeedsElevation.Length..].TrimStart();
        }

        return message;
    }
}
