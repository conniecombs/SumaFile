namespace SimpleFile.Core;

/// <summary>What a click on a row of a file list does besides selecting it.</summary>
public static class ItemActivation
{
    /// <summary>
    /// True when a single click opens the row it landed on: the setting is on, no key that extends or changes the
    /// selection is held, the click is not in a name being edited, and the click left exactly that one row selected.
    /// Everything else only selects, as a click does with the setting off.
    /// </summary>
    public static bool OpensOnTap(
        bool singleClickOpen,
        bool control,
        bool shift,
        bool alt,
        bool onTextBox,
        int selectedRows) =>
        singleClickOpen && !control && !shift && !alt && !onTextBox && selectedRows == 1;
}
