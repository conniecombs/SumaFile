using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed record SessionSnapshot(
    string Choice, int BudgetMiB, bool Low, SessionCacheStats[] Rows, int Thumbnails, int Icons);

/// <summary>One controller per service session. Calls run on the window dispatcher.</summary>
internal sealed class SessionMemory : IDisposable
{
    private readonly FileOperationService _ops;
    private readonly FileNameCatalog _names;
    private readonly FileContainerCache _containers;
    private readonly DispatcherQueueTimer _timer;
    private readonly SemaphoreSlim _change = new(1, 1);
    private readonly SafeFileHandle _low = CreateMemoryResourceNotification(0);
    private readonly CancellationTokenSource _closed = new();
    private string? _choice;
    private bool _pressure;
    private SessionCacheLimits? _applied;
    private bool _disposed;

    internal SessionMemory(DispatcherQueue dispatcher, FileOperationService ops, FileNameCatalog names, FileContainerCache containers)
    {
        _ops = ops;
        _names = names;
        _containers = containers;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(10);
        _timer.Tick += OnTick;
        _timer.Start();
    }

    internal void Reload() => _ = UpdateInBackgroundAsync(reload: true);

    private void OnTick(DispatcherQueueTimer timer, object args)
    {
        if (_change.CurrentCount != 0) _ = UpdateInBackgroundAsync(reload: false);
    }

    private async Task UpdateInBackgroundAsync(bool reload)
    {
        try { await UpdateAsync(reload: reload, monitor: true); }
        catch (Exception error)
        {
            // A disconnected service gets a fresh policy when WireBackendClient replaces its client.
            System.Diagnostics.Debug.WriteLine($"Session memory update failed. {error.Message}");
        }
    }

    internal async Task<SessionSnapshot?> UpdateAsync(
        string? save = null, bool clear = false, bool reload = false, bool monitor = false)
    {
        var token = _closed.Token;
        await _change.WaitAsync(token);
        try
        {
            if (reload)
            {
                _choice = null;
                _applied = null;
            }
            if (save is not null)
            {
                var choice = SessionCachePolicy.Normalize(save);
                await _ops.SetSettingAsync(SessionCachePolicy.Setting, choice, token);
                _choice = choice;
            }
            else if (_choice is null || !monitor)
            {
                _choice = SessionCachePolicy.Normalize(await _ops.GetSettingAsync(SessionCachePolicy.Setting, token));
            }
            token.ThrowIfCancellationRequested();
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            var physical = GlobalMemoryStatusEx(ref status) ? status.TotalPhys : 0;
            bool low = !_low.IsInvalid && QueryMemoryResourceNotification(_low, out bool signal) && signal;
            _pressure = SessionCachePolicy.IsLow(low, physical, status.AvailPhys, _pressure);
            var limits = SessionCachePolicy.Limits(_choice, physical, _pressure);
            bool resize = limits != _applied;
            if (!resize && monitor && !clear) return null;
            if (resize || clear)
            {
                FileListThumbnailHost.SetCacheLimits(limits.Images, limits.Videos, clear);
                ShellIconLoader.SetCacheLimit(limits.Icons, clear);
                _names.SetCacheLimit(limits.Search, clear);
                _containers.Trim(_pressure || limits.Total == 0);
            }

            // On an IPC failure keep the old applied marker so a future tick retries the change.
            var service = await _ops.SessionCacheAsync(resize ? (ulong)limits.Service : null, clear, token);
            _applied = limits;
            if (monitor) return null;
            return new(_choice, SessionCachePolicy.BudgetMiB(_choice, physical), _pressure,
                [Client("images", FileListThumbnailHost.ImageCacheStats),
                 Client("videos", FileListThumbnailHost.VideoCacheStats),
                 Client("icons", ShellIconLoader.CacheStats),
                 Client("names", _names.CacheStats), .. service],
                FileListThumbnailHost.ActiveRequests, ShellIconLoader.ActiveRequests);
        }
        finally { _change.Release(); }
    }

    private static SessionCacheStats Client(string name, BoundedLruCacheStats stats) => new()
    {
        Name = name,
        Count = stats.Count,
        MaxEntries = stats.MaxEntries,
        EstimatedBytes = stats.EstimatedBytes,
        MaxBytes = stats.MaxBytes,
        Hits = stats.Hits,
        Misses = stats.Misses,
        Evictions = stats.Evictions,
        Bypasses = stats.Bypasses
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _closed.Cancel();
        _low.Dispose();
        _closed.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length, Load;
        internal long TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll")]
    private static extern SafeFileHandle CreateMemoryResourceNotification(int notificationType);

    [DllImport("kernel32.dll")]
    private static extern bool QueryMemoryResourceNotification(SafeFileHandle notification, out bool signalled);
}
