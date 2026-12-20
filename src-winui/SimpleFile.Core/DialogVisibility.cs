using System.Globalization;

namespace SimpleFile.Core;

/// <summary>
/// Whether a dialog shows what is in it. A dialog cuts off what does not fit, without a scroll bar or any other
/// sign of it: a check box below the last line that fits is simply not there, and a button too narrow for its
/// text shows the beginning of it. The UI smoke looks at every dialog that is open while it runs and holds it to
/// the rules here; the looking is in the app, which has the dialogs, and the rules are here, where they have
/// tests.
/// </summary>
public static class DialogVisibility
{
    /// <summary>A rectangle in the units of a layout, in whatever the two boxes compared are both measured in.</summary>
    public readonly record struct Box(double X, double Y, double Width, double Height)
    {
        /// <summary>The right edge.</summary>
        public double Right => X + Width;

        /// <summary>The lower edge.</summary>
        public double Bottom => Y + Height;

        internal bool HasSize =>
            double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Width) && double.IsFinite(Height) && Width > 0 && Height > 0;
    }

    /// <summary>
    /// What of <paramref name="control"/> lies outside <paramref name="view"/>, the part of the dialog that shows
    /// it, in words that begin with <paramref name="what"/>; null when all of it is shown. A side is left out with
    /// <paramref name="across"/> or <paramref name="down"/> false: what can be scrolled to that way is not cut
    /// off that way. <paramref name="tolerance"/> units over are rounding. A box without a size says nothing.
    /// </summary>
    public static string? CutOff(string what, Box control, Box view, bool across = true, bool down = true, double tolerance = 1)
    {
        if (!control.HasSize || !view.HasSize)
        {
            return null;
        }

        // Not shown at all comes before shown in part, and down before across: a dialog that is too long is the
        // usual case.
        if (down && control.Y - view.Bottom > tolerance)
        {
            return NotShown(what, "begins", control.Y - view.Bottom, "below");
        }

        if (down && view.Y - control.Bottom > tolerance)
        {
            return NotShown(what, "ends", view.Y - control.Bottom, "above");
        }

        if (across && control.X - view.Right > tolerance)
        {
            return NotShown(what, "begins", control.X - view.Right, "to the right of");
        }

        if (across && view.X - control.Right > tolerance)
        {
            return NotShown(what, "ends", view.X - control.Right, "to the left of");
        }

        if (down && control.Bottom - view.Bottom > tolerance)
        {
            return Reaches(what, control.Bottom - view.Bottom, "below");
        }

        if (down && view.Y - control.Y > tolerance)
        {
            return Reaches(what, view.Y - control.Y, "above");
        }

        if (across && control.Right - view.Right > tolerance)
        {
            return Reaches(what, control.Right - view.Right, "to the right of");
        }

        if (across && view.X - control.X > tolerance)
        {
            return Reaches(what, view.X - control.X, "to the left of");
        }

        return null;
    }

    /// <summary>
    /// What is wrong when the button that says <paramref name="label"/> has <paramref name="room"/> units for a
    /// text that is <paramref name="textWidth"/> wide; null when the text fits, or when either is not a width.
    /// </summary>
    public static string? TextCutOff(string label, double textWidth, double room, double tolerance = 0.5)
    {
        if (!double.IsFinite(textWidth) || !double.IsFinite(room) || textWidth <= 0 || room <= 0)
        {
            return null;
        }

        return textWidth - room > tolerance
            ? string.Create(CultureInfo.InvariantCulture, $"the button \"{label}\" has {Units(room)} units for a text of {Units(textWidth)}")
            : null;
    }

    private static string NotShown(string what, string edge, double by, string side) =>
        string.Create(CultureInfo.InvariantCulture, $"{what} is not shown: it {edge} {Units(by)} units {side} what the dialog shows");

    private static string Reaches(string what, double by, string side) =>
        string.Create(CultureInfo.InvariantCulture, $"{what} reaches {Units(by)} units {side} what the dialog shows");

    // Whole units: a finding is the same finding when it is seen again, also when a fraction of a unit moved.
    private static string Units(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>
    /// A finding must persist across observations of the same dialog. The timer and a dialog's opening
    /// check can both see the same animation frame, before the control slides into place.
    /// </summary>
    public sealed class Looks
    {
        // Shorter than both the 150 ms hold and the 250 ms timer. A clean look always breaks the streak.
        private const int ConfirmationMs = 100;
        private readonly Func<long> _milliseconds;
        private readonly Dictionary<object, Seen> _dialogs = new(ReferenceEqualityComparer.Instance);
        private readonly List<Seen> _inOrder = [];
        private readonly List<string> _findings = [];
        private readonly HashSet<string> _told = new(StringComparer.Ordinal);

        public Looks() : this(static () => Environment.TickCount64) { }

        internal Looks(Func<long> milliseconds) => _milliseconds = milliseconds;

        /// <summary>The findings that count, each as "title: finding", in the order they first counted.</summary>
        public IReadOnlyList<string> Findings => _findings;

        /// <summary>How many dialogs were looked at.</summary>
        public int Dialogs => _inOrder.Count;

        /// <summary>Dialogs observed over at least the confirmation interval.</summary>
        public int DialogsLookedAtTwice => _inOrder.Count(seen => seen.Covered);

        /// <summary>The titles of those, each once, in the order they were first looked at.</summary>
        public IReadOnlyList<string> TitlesLookedAtTwice =>
            [.. _inOrder.Where(seen => seen.Covered).Select(seen => seen.Title).Distinct(StringComparer.Ordinal)];

        /// <summary>The controls held to the rules: the most any one look found in each dialog looked at twice.</summary>
        public int Controls => _inOrder.Where(seen => seen.Covered).Sum(seen => seen.Controls);

        /// <summary>
        /// One look at <paramref name="dialog"/>: what it found, and how many controls it held to the rules.
        /// </summary>
        public void Look(object dialog, string title, IReadOnlyCollection<string> findings, int controls = 0)
        {
            ArgumentNullException.ThrowIfNull(dialog);
            ArgumentNullException.ThrowIfNull(findings);
            var now = _milliseconds();
            if (!_dialogs.TryGetValue(dialog, out var seen))
            {
                seen = new Seen(string.IsNullOrWhiteSpace(title) ? "A dialog without a title" : title.Trim(), now);
                _dialogs.Add(dialog, seen);
                _inOrder.Add(seen);
            }

            // Carry forward the first observation of each uninterrupted finding. Comparing only
            // adjacent timestamps would miss a real defect when observations are frequent.
            var current = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var finding in findings)
            {
                var since = seen.Since.GetValueOrDefault(finding, now);
                current[finding] = since;
                if (now - since >= ConfirmationMs && _told.Add(seen.Title + ": " + finding))
                {
                    _findings.Add(seen.Title + ": " + finding);
                }
            }

            seen.Since = current;
            seen.Covered = now - seen.FirstLook >= ConfirmationMs;
            seen.Controls = Math.Max(seen.Controls, controls);
        }

        private sealed class Seen(string title, long firstLook)
        {
            public string Title { get; } = title;

            public long FirstLook { get; } = firstLook;

            public Dictionary<string, long> Since { get; set; } = new(StringComparer.Ordinal);

            public bool Covered { get; set; }

            public int Controls { get; set; }
        }
    }
}
