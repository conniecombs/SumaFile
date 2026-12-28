using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

// Linked only by the staged desktop. Each entry point gets seven turns,
// rotating the order rather than always measuring the same command cold.
internal sealed class MenuProbe(ListView list, ExplorerPane pane, Button[] headings,
    CommandPalettePresenter palette, Action<string> status, MenuPluginProbe? plugins)
{
    internal sealed record Visit(string Label, double OpenMs, double CloseMs, bool CopyPending);
    internal sealed record Sample(int Entries, bool Copying, double ListingMs, double Scale,
        Visit[] Visits, double[] DispatcherMs, int ProgressReports, long VerifiedBytes,
        int HandlesBefore, int HandlesAfter, long WorkingSetBefore, long WorkingSetAfter, double CpuMs);

    internal async Task<Sample[]> RunAsync(BackendSession backend)
    {
        if (ServiceLocator.FindServiceExecutable() != Path.Combine(AppContext.BaseDirectory, "simplefile-service.exe"))
            throw new IOException("Expected the staged file service.");
        await backend.StartAsync();
        var client = backend.Client ?? throw new IOException("No local service.");
        if (plugins is not null) await plugins.StartAsync(client);
        return await MenuCorpus.RunAsync(async corpus =>
        {
            var samples = new List<Sample>();
            foreach (var count in new[] { 10_000, 100_000 })
            {
                await Task.Run(() => corpus.Populate(count));
                var started = Stopwatch.GetTimestamp();
                var page = await client.OpenListingViewAsync(new()
                {
                    ViewId = Guid.NewGuid().ToString("N"), Path = corpus.Folder, Reload = true, PageSize = 256
                });
                var listingMs = Elapsed(started);
                try
                {
                    Present(page, count);
                    await Task.Delay(250);
                    foreach (var copying in new[] { false, true })
                        samples.Add(await SampleAsync(corpus, client, count, listingMs, copying));
                }
                finally
                {
                    list.ItemsSource = null;
                    await client.CloseListingViewAsync(page.ViewId);
                }
            }
            return samples.ToArray();
        });
    }

    private void Present(ListingViewPage page, int count)
    {
        if (page.Total != count || page.Entries.Count < 64 || page.Offset != 0 || page.IsNetwork)
            throw new IOException("The test folder was not fully enumerated.");
        pane.Path = page.Path;
        pane.Entries = page.Entries;
        var rows = page.Entries.Select(entry => FileRow.From(entry)).ToArray();
        var view = new VirtualFileRows(PaneId.Primary, _ => { });
        view.Publish(new object(), page.Path, "", count, Enumerable.Range(0, rows.Length).ToArray(), rows, null);
        list.ItemsSource = view;
        list.UpdateLayout();
        if (list.Items.Count != count) throw new IOException("The virtual list did not attach.");
    }

    private async Task<Sample> SampleAsync(MenuCorpus corpus, ISimpleFileIpc client,
        int count, double listingMs, bool copying)
    {
        var visits = new List<Visit>();
        var reports = 0;
        var progress = new Progress<ProgressUpdate>(update =>
        {
            if (update.Transferred > 0) reports++;
            status($"Copying {update.Current:N0} of {update.Total:N0}");
        });
        using var process = Process.GetCurrentProcess();
        var before = (process.HandleCount, process.WorkingSet64, process.TotalProcessorTime);
        using var stop = new CancellationTokenSource();
        var dispatcher = list.DispatcherQueue;
        var ping = Task.Run(() => MeasureDispatcherAsync(dispatcher, stop.Token));
        try
        {
            for (var pass = 0; pass < 7; ++pass)
            for (var slot = 0; slot <= headings.Length; ++slot)
            {
                list.SelectedIndex = visits.Count;
                if (list.SelectedItem is not FileRow { IsPending: false })
                    throw new IOException("Selection was not materialized.");
                var index = (slot + pass) % (headings.Length + 1);
                var copy = copying ? corpus.CopyAsync(client, progress) : Task.CompletedTask;
                try
                {
                    var pending = !copy.IsCompleted;
                    var visit = index == headings.Length ? await PaletteAsync() : await MenuAsync(headings[index]);
                    visits.Add(visit with { CopyPending = pending });
                }
                finally { await copy; }
            }
            await DispatchAsync(dispatcher);
        }
        finally { stop.Cancel(); }
        var samples = await ping;
        process.Refresh();
        if (samples.Length == 0 || copying && (reports == 0 || !visits.Any(v => v.CopyPending)))
            throw new IOException("Missing dispatcher or transfer evidence.");
        return new(count, copying, listingMs, list.XamlRoot.RasterizationScale, visits.ToArray(), samples,
            reports, copying ? (long)visits.Count * MenuCorpus.CopyBytes : 0, before.HandleCount,
            process.HandleCount, before.WorkingSet64, process.WorkingSet64,
            (process.TotalProcessorTime - before.TotalProcessorTime).TotalMilliseconds);
    }

    private async Task<Visit> PaletteAsync()
    {
        var start = Stopwatch.GetTimestamp();
        palette.Open("");
        list.XamlRoot.Content.UpdateLayout();
        await DispatchAsync(list.DispatcherQueue);
        if (!palette.IsOpen || palette.Commands.Count == 0) throw new IOException("Empty command palette.");
        var open = Elapsed(start);
        plugins?.CheckPalette(palette.Commands);
        start = Stopwatch.GetTimestamp();
        palette.Close();
        list.XamlRoot.Content.UpdateLayout();
        await DispatchAsync(list.DispatcherQueue);
        return new("Commands", open, Elapsed(start), false);
    }

    private async Task<Visit> MenuAsync(Button button)
    {
        var menu = (MenuFlyout)button.Flyout;
        var opened = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Opened(object? sender, object args) => opened.TrySetResult(Stopwatch.GetTimestamp());
        void Closed(object? sender, object args) => closed.TrySetResult(Stopwatch.GetTimestamp());
        menu.Opened += Opened;
        menu.Closed += Closed;
        try
        {
            var start = Stopwatch.GetTimestamp();
            menu.ShowAt(button);
            var ready = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!menu.IsOpen || menu.Items.Count == 0) throw new IOException("Empty menu.");
            if (button.Content is "Plugins") plugins?.CheckMenu(menu);
            var hiding = Stopwatch.GetTimestamp();
            menu.Hide();
            var done = await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            MenuLayoutProbe.CheckClosed(menu);
            return new((string)button.Content, Stopwatch.GetElapsedTime(start, ready).TotalMilliseconds,
                Stopwatch.GetElapsedTime(hiding, done).TotalMilliseconds, false);
        }
        finally
        {
            menu.Opened -= Opened;
            menu.Closed -= Closed;
        }
    }

    private static async Task<double[]> MeasureDispatcherAsync(DispatcherQueue dispatcher, CancellationToken ct)
    {
        var samples = new List<double>();
        while (!ct.IsCancellationRequested)
        {
            samples.Add(await DispatchAsync(dispatcher));
            await Task.Delay(10);
        }
        return samples.ToArray();
    }

    private static Task<double> DispatchAsync(DispatcherQueue dispatcher)
    {
        var completion = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = Stopwatch.GetTimestamp();
        if (!dispatcher.TryEnqueue(() => completion.SetResult(Elapsed(start))))
            throw new IOException("Window dispatcher unavailable.");
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
