using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SimpleFile.Core;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

/// <summary>
/// Shared by the two plugin surfaces of a window. Keep the dispatcher and queue for the window's lifetime,
/// but read the current workspace, runtime and token every time a new action starts or a provider completes.
/// </summary>
internal sealed record PluginPresentationContext(
    DispatcherQueue Dispatcher,
    PluginBodyLoadQueue BodyLoads,
    UiActionRunner Actions,
    Func<ExplorerWorkspace?> Workspace,
    Func<PluginManager?> Manager,
    Func<CancellationToken> Token,
    Func<string, Task> RunCommandAsync,
    Func<string, Style?> ChromeStyle);
