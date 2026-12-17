#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    // Exercise every editor in the real copy form, including the collapsed tuning
    // section. The visible dialog walk separately exercises focus, switching and Save.
    private static async Task SmokePolicyFieldsAsync(ISettingsBackend backend, List<object> results)
    {
        static IEnumerable<UIElement> Fields(UIElement element)
        {
            if (element is Panel panel)
            {
                foreach (var child in panel.Children)
                    foreach (var field in Fields(child))
                        yield return field;
            }
            else if (element is Expander { Content: UIElement content })
            {
                foreach (var field in Fields(content)) yield return field;
            }
            else yield return element;
        }

        var form = new TransferOptionsForm(new TransferPolicy(), backend, forOneTask: true);
        var fields = Fields(form.Content).ToArray();
        var choices = new Dictionary<string, int>
        {
            ["Mode"] = 3, ["Transfer speed"] = 1, ["Transfer order"] = 3,
            ["Decide a file is already up to date by"] = 2,
        };
        var values = new Dictionary<string, double>
        {
            ["Files at once"] = 5, ["Bandwidth limit (MiB/s)"] = 17,
            ["Folder scanners at the source (0 = as Folder scanners)"] = 3,
            ["Folder scanners at the destination (0 = as Folder scanners)"] = 2,
            ["Most files at once in automatic modes"] = 9, ["Folder scanners"] = 6,
            ["Maximum queued items"] = 2048, ["Stream buffer size (KiB)"] = 512,
            ["Copy buffer budget (MiB)"] = 128, ["Multi-thread cutoff (MiB)"] = 32,
            ["Streams per large file"] = 4, ["Retry a failing file up to"] = 7,
            ["Retry rounds for the whole task"] = 2, ["Wait before retrying (seconds)"] = 1.25,
        };
        var cloudFolders = fields.OfType<TextBox>().Single(box => Equals(box.Header, "Mounted cloud folders"));
        cloudFolders.Text = "X:\\Cloud\r\\\\server\\share\\folder";
        var boxes = fields.OfType<CheckBox>().ToArray();
        SmokeAssert(boxes.Length == 7 && fields.OfType<ComboBox>().Count() == choices.Count
            && fields.OfType<NumberBox>().Count() == values.Count, "Update the transfer editor test inventory");
        foreach (var (header, index) in choices)
            fields.OfType<ComboBox>().Single(c => Equals(c.Header, header)).SelectedIndex = index;
        foreach (var (header, value) in values)
            fields.OfType<NumberBox>().Single(c => Equals(c.Header, header)).Value = value;
        foreach (var box in boxes) box.IsChecked = box.IsChecked != true;

        var expected = new TransferPolicy
        {
            Mode = "manual", ManualConcurrency = 5, MaxConcurrency = 9, BandwidthMib = 17,
            OrderBy = "name", CheckMode = "ignore_times", Checkers = 6, CheckersSource = 3,
            CheckersDestination = 2, MaxBacklog = 2048, BufferSizeKib = 512, MemoryBudgetMb = 128,
            MultiThreadCutoffMib = 32, MultiThreadStreams = 4, LowLevelRetries = 7, HighLevelRetries = 2,
            RetrySleepMs = 1250, VerifyContents = true, Inplace = true, RecycleReplaced = false,
            Preallocate = false, FlushOnClose = true, DirectIo = true, ServerSideCopy = false,
            MountedCloudFolders = "X:\\Cloud\n\\\\server\\share\\folder",
        };
        var read = form.Read();
        SmokeAssert(form.Validate() && read == expected, $"Transfer controls produced {read}, expected {expected}");
        SmokeAssert(new TransferOptionsForm(read, backend, forOneTask: true).Read() == expected,
            "Reopening a copy override changed it");
        var previous = await TransferPolicyStore.LoadAsync(backend);
        try
        {
            await TransferPolicyStore.SaveAsync(backend, read);
            var loaded = await TransferPolicyStore.LoadAsync(backend);
            SmokeAssert(loaded == (expected with { Inplace = false }), "Default policy round trip or task isolation failed");
            foreach (var editor in new[] { new TransferOptionsForm(loaded, backend, false),
                new TransferOptionsForm(loaded, backend, true, copyTask: false) })
            {
                SmokeAssert(Fields(editor.Content).OfType<CheckBox>().Count() == 6 && editor.Read() == loaded,
                    "In-place writing must be available only for one copy task");
            }
        }
        finally { await TransferPolicyStore.SaveAsync(backend, previous); }
        results.Add(new { scenario = "transfer-policy-controls", fields = 25, passed = true });
    }
}
#endif
