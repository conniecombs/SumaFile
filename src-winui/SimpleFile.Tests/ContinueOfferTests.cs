using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// After a crash, the message about interrupted transfers has a Continue button. The file service offers a
/// transfer once in its life, and the message bar holds one message: any other message that arrives (a plugin's
/// warning, a copy's result) used to take the button with it, a second after it appeared. The offer now waits
/// behind such a message and comes back when it is closed, until it is used or closed itself.
/// </summary>
public class ContinueOfferTests
{
    private static ContinueOffer<string> Offered(out ContinueOffer<string>.Shown shown)
    {
        var offer = new ContinueOffer<string>();
        shown = offer.Offer("Transfers", "A copy was cut short and can be continued.", severity: 1, "the transfers");
        return offer;
    }

    [Fact]
    public void AnOfferIsShownWithItsButton()
    {
        var offer = Offered(out var shown);

        Assert.Equal(("Transfers", "A copy was cut short and can be continued.", 1, "the transfers"),
            (shown.Title, shown.Message, shown.Severity, shown.What));
        Assert.True(offer.IsShown);
    }

    [Fact]
    public void AnotherMessageTakesTheButtonAndTheOfferComesBackWhenItIsClosed()
    {
        var offer = Offered(out var shown);

        // The bar still shows the offer's own text: nothing changes.
        Assert.False(offer.MessageChanged(shown.Message));
        Assert.True(offer.MessageChanged("The plugin was updated."));
        Assert.False(offer.IsShown);
        // A third message over the second changes nothing more.
        Assert.False(offer.MessageChanged("Copied 3 items."));

        var again = offer.Closed();

        Assert.Equal(shown, again);
        Assert.True(offer.IsShown);
        // Shown once more, it waits behind the next message as before.
        Assert.True(offer.MessageChanged("Something else."));
        Assert.Equal(shown, offer.Closed());
    }

    [Fact]
    public void AnOfferThatIsClosedItselfIsGone()
    {
        var offer = Offered(out _);

        Assert.Null(offer.Closed());

        Assert.False(offer.IsShown);
        Assert.False(offer.MessageChanged("Another message."));
        Assert.Null(offer.Closed());
    }

    [Fact]
    public void AnOfferThatWasUsedIsGoneAlsoFromBehindAnotherMessage()
    {
        var offer = Offered(out var shown);
        Assert.Equal("the transfers", offer.Use());
        Assert.Null(offer.Closed());
        Assert.Null(offer.Use());

        var waiting = Offered(out _);
        waiting.MessageChanged("Another message.");
        // Nothing to press while it waits.
        Assert.Null(waiting.Use());
        Assert.NotNull(waiting.Closed());
        Assert.Equal("the transfers", waiting.Use());
        Assert.Null(waiting.Closed());
        Assert.Equal("A copy was cut short and can be continued.", shown.Message);
    }

    [Fact]
    public void WithNothingOfferedEveryQuestionIsAnsweredWithNothing()
    {
        var offer = new ContinueOffer<string>();

        Assert.False(offer.IsShown);
        Assert.False(offer.MessageChanged("A message."));
        Assert.Null(offer.Closed());
        Assert.Null(offer.Use());
    }
}
