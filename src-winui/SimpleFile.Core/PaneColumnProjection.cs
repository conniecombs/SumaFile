namespace SimpleFile.Core;

/// <summary>One derived layout per pane. Only the source layout is edited and saved.</summary>
internal sealed class PaneColumnProjection
{
    private ColumnLayout? _effective;
    private (double Width, bool Dual, bool Decorations, bool Search) _view;
    private string[] _visible = [];
    private (FileListColumn Column, double Width)[] _columns = [];

    private bool Matches(ColumnLayout layout)
    {
        if (!ReferenceEquals(layout.Rules, _effective?.Rules) || _columns.Length != layout.Columns.Count
            || _visible.Length != layout.VisibleIds.Count) return false;
        for (var i = 0; i < _columns.Length; i++)
            if (!ReferenceEquals(layout.Columns[i], _columns[i].Column) || layout.Columns[i].Width != _columns[i].Width)
                return false;
        for (var i = 0; i < _visible.Length; i++)
            if (layout.VisibleIds[i] != _visible[i]) return false;
        return true;
    }

    internal ColumnLayout Resolve(ColumnLayout source, double width, bool dual, bool decorations, bool search)
    {
        var view = (width, dual, decorations, search);
        if (_effective is not null && _view == view && Matches(source)) return _effective;
        var visible = source.EffectiveForPaneWidth(width, dual, decorations);
        if (search && !visible.IsVisible("parent") && !visible.IsVisible("path"))
        {
            var ids = visible.VisibleIds.ToList();
            ids.Insert(Math.Min(1, ids.Count), "parent");
            visible.RestoreVisibleIds(ids);
        }
        _view = view;
        _visible = [.. source.VisibleIds];
        _columns = source.Columns.Select(column => (column, column.Width)).ToArray();
        return _effective = visible;
    }
}
