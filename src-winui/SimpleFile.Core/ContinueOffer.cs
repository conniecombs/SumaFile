namespace SimpleFile.Core;

/// <summary>
/// The offer to continue interrupted transfers, as the message bar shows it: a message with a Continue button.
/// The file service offers a transfer once in its life and the bar holds one message, so the offer outlives the
/// messages that take the bar from it: it waits behind them and is shown again when the bar is closed. It ends
/// when it is used, or when it is closed while it is the message shown.
/// </summary>
/// <typeparam name="T">What Continue starts.</typeparam>
public sealed class ContinueOffer<T>
    where T : class
{
    /// <summary>What the bar shows for the offer; <c>Severity</c> is the bar's own number for it.</summary>
    public sealed record Shown(string Title, string Message, int Severity, T What);

    private Shown? _offer;
    private bool _shown;

    /// <summary>Whether the bar shows the offer now, with its button.</summary>
    public bool IsShown => _offer is not null && _shown;

    /// <summary>The offer, while it is the message the bar is to show; null while it waits, and when it is gone.</summary>
    public Shown? Current => IsShown ? _offer : null;

    /// <summary>Makes the offer; the caller shows what is returned, with the button.</summary>
    public Shown Offer(string title, string message, int severity, T what)
    {
        _offer = new Shown(title, message, severity, what);
        _shown = true;
        return _offer;
    }

    /// <summary>
    /// The bar's text changed to <paramref name="message"/>. True when another message took the bar from the
    /// offer: the caller takes the button away, and the offer waits.
    /// </summary>
    public bool MessageChanged(string? message)
    {
        if (!IsShown || string.Equals(message, _offer!.Message, StringComparison.Ordinal))
        {
            return false;
        }

        _shown = false;
        return true;
    }

    /// <summary>
    /// The bar was closed. Closed while it showed the offer, the offer is gone, and null is returned. Closed
    /// while the offer waited behind another message, the offer is returned to be shown again.
    /// </summary>
    public Shown? Closed()
    {
        if (_offer is null)
        {
            return null;
        }

        if (_shown)
        {
            _offer = null;
            _shown = false;
            return null;
        }

        _shown = true;
        return _offer;
    }

    /// <summary>Continue was pressed: what to start, once. Null when the offer is not the message shown.</summary>
    public T? Use()
    {
        if (!IsShown)
        {
            return null;
        }

        var what = _offer!.What;
        _offer = null;
        _shown = false;
        return what;
    }
}
