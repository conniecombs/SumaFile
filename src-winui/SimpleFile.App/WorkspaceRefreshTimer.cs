using Microsoft.UI.Dispatching;
using SimpleFile.Core;

namespace SimpleFile.App;

/// <summary>Use the window dispatcher, including when a tick schedules the next refresh.</summary>
internal sealed class WorkspaceRefreshTimer(DispatcherQueue dispatcher) : IWorkspaceRefreshTimer
{
    private DispatcherQueueTimer? _timer;
    private Action? _tick;

    public void Start(TimeSpan interval, Action tick)
    {
        if (_timer is null)
        {
            _timer = dispatcher.CreateTimer();
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) =>
            {
                var callback = _tick;
                _tick = null;
                callback?.Invoke();
            };
        }
        _tick = tick;
        _timer.Interval = interval;
        _timer.Start();
    }

    public void Stop()
    {
        _tick = null;
        _timer?.Stop();
    }
}
