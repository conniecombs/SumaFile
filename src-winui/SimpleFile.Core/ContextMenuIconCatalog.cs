namespace SimpleFile.Core;

public static class ContextMenuIconCatalog
{
    public const string Edit = "\uE70F";
    public const string Settings = "\uE713";
    public const string Filter = "\uE71C";
    public const string Search = "\uE721";
    public const string Delete = "\uE74D";
    public const string CommandPrompt = "\uE756";
    public const string EraseTool = "\uE75C";
    public const string Paste = "\uE77F";
    public const string OpenWith = "\uE7AC";
    public const string Package = "\uE7B8";
    public const string Admin = "\uE7EF";
    public const string ClosePane = "\uE89F";
    public const string OpenPane = "\uE8A0";
    public const string Document = "\uE8A5";
    public const string ViewAll = "\uE8A9";
    public const string Switch = "\uE8AB";
    public const string Rename = "\uE8AC";
    public const string SelectAll = "\uE8B3";
    public const string Import = "\uE8B5";
    public const string Folder = "\uE8B7";
    public const string Cut = "\uE8C6";
    public const string Copy = "\uE8C8";
    public const string MoveToFolder = "\uE8DE";
    public const string OpenFile = "\uE8E5";
    public const string NewFolder = "\uE8F4";
    public const string BulletedList = "\uE8FD";
    public const string Preview = "\uE8FF";
    public const string Label = "\uE932";
    public const string Favorite = "\uE734";
    public const string Save = "\uE74E";
    public const string NewTab = "\uE8BB";
    public const string Info = "\uE946";
    public const string AreaChart = "\uE9D2";
    public const string List = "\uEA37";
    public const string Tiles = "\uECA5";
    public const string Branch = "\uE8EF";
    public const string Refresh = "\uE72C";
    public const string Link = "\uE71B";

    public static string? GlyphFor(string commandId)
    {
        return commandId switch
        {
            "ctx-restore" => Import,
            "ctx-empty-recycle-bin" => EraseTool,
            "ctx-open" => OpenFile,
            "ctx-open-tab" => NewTab,
            "ctx-open-other-pane" => OpenPane,
            "ctx-go-to-target" => Link,
            "ctx-paste-as" => Link,
            "ctx-clipboard-menu" or "ctx-paste-options-menu" => Paste,
            "ctx-organize-menu" => Label,
            "ctx-more-actions-menu" => "\uE712",
            "ctx-storage-menu" => "\uEDA2",
            "ctx-workflows-menu" => BulletedList,
            "ctx-open-with" or "ctx-open-with-choose" => OpenWith,
            "ctx-customize-toolbar" => Settings,
            "ctx-toggle-toolbar-labels" => ViewAll,
            "ctx-preview" => Preview,
            "ctx-compare" => Switch,
            "ctx-terminal" => CommandPrompt,
            "ctx-powershell-admin" => Admin,
            "ctx-rate-files" => Favorite,
            "ctx-color-label" => Label,
            "ctx-folder-metrics" => AreaChart,
            "ctx-file-parts" or "ctx-checksums" or "ctx-export-file-list" => BulletedList,
            "ctx-collection-add" or "ctx-collection-remove" or "ctx-collections" => List,
            "ctx-edit-metadata" => Edit,
            "ctx-cleanup" => EraseTool,
            "ctx-duplicates" => SelectAll,
            "ctx-rename" => Rename,
            "ctx-create-shortcut" => Link,
            "ctx-advanced-rename" => Edit,
            "ctx-copy" or "ctx-copy-to-pane" or "ctx-copy-path" => Copy,
            "ctx-bookmark" => Favorite,
            "ctx-cut" => Cut,
            "ctx-paste" or "ctx-paste-as-file" => Paste,
            "ctx-send-to-menu" => MoveToFolder,
            "ctx-move-to-pane" => MoveToFolder,
            "ctx-tools-menu" => AreaChart,
            "ctx-pack" => Folder,
            "ctx-unpack" => Import,
            "ctx-archive-menu" => Package,
            "ctx-compress" or "ctx-view-archive" => Package,
            "ctx-extract-menu" or "ctx-extract-to" => Import,
            "ctx-info" or "ctx-folder-info" => Info,
            "ctx-close-left-pane" or "ctx-close-dual-pane" => ClosePane,
            "ctx-refresh" => Refresh,
            "overflow-search" => Search,
            "overflow-filter" => Filter,
            "overflow-new" => NewFolder,
            "overflow-dual-pane" => OpenPane,
            "overflow-profiles" => Switch,
            "overflow-view" => ViewAll,
            "overflow-settings" => Settings,
            "view:details" => BulletedList,
            "view:list" => List,
            "view:tiles" => Tiles,
            "view:content" => Document,
            _ => null,
        };
    }
}
