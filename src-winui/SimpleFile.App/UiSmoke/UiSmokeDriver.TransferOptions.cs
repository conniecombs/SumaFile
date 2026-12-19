#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private static void CheckTransferOptionHelp(TransferOptionsForm form, UIElement[] fields, bool copy, bool defaults)
    {
        var seed = form.Seed;
        var options = new Dictionary<string, TransferPolicy>
        {
            [nameof(TransferPolicy.RecycleReplaced)] = seed with { RecycleReplaced = !seed.RecycleReplaced },
            [nameof(TransferPolicy.FlushOnClose)] = seed with { FlushOnClose = !seed.FlushOnClose },
            [nameof(TransferPolicy.DirectIo)] = seed with { DirectIo = !seed.DirectIo },
            [nameof(TransferPolicy.ServerSideCopy)] = seed with { ServerSideCopy = !seed.ServerSideCopy },
        };
        if (copy) options.Add(nameof(TransferPolicy.Inplace), seed with { Inplace = !seed.Inplace });

        var boxes = fields.OfType<CheckBox>().ToArray();
        SmokeAssert(boxes.Any(box => AutomationProperties.GetAutomationId(box) == nameof(TransferPolicy.Inplace)) == copy,
            "Direct writing must be available for individual copy tasks only.");
        foreach (var (id, changed) in options)
        {
            var box = boxes.Single(b => AutomationProperties.GetAutomationId(b) == id);
            var help = AutomationProperties.GetHelpText(box);
            var adjacent = fields.ElementAtOrDefault(Array.IndexOf(fields, box) + 1);
            SmokeAssert(!string.IsNullOrWhiteSpace(help) && adjacent is TextBlock
                { TextWrapping: TextWrapping.Wrap, Visibility: Visibility.Visible } note && note.Text == help,
                $"The visible note and accessible help for {id} must match.");
            if (id == nameof(TransferPolicy.RecycleReplaced))
                SmokeAssert(Equals(box.Content, TransferFailureText.RecycleReplacedSetting),
                    "The failure instructions must name the replacement option.");
            var original = box.IsChecked;
            box.IsChecked = original != true;
            SmokeAssert(form.HasChanges && form.Read() == changed, $"{id} changed the wrong transfer setting.");
            box.IsChecked = original;
            SmokeAssert(!form.HasChanges, $"Resetting {id} left the form dirty.");
        }
        var timing = fields.OfType<TextBlock>().SingleOrDefault(text =>
            AutomationProperties.GetAutomationId(text) == "TransferDefaultsTiming");
        SmokeAssert(defaults ? !string.IsNullOrWhiteSpace(timing?.Text) : timing is null,
            "Only the defaults editor explains when changes apply to other transfers.");
    }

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
        CheckTransferOptionHelp(form, fields, copy: true, defaults: false);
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
            foreach (var defaults in new[] { true, false })
            {
                var editor = new TransferOptionsForm(loaded, backend, forOneTask: !defaults, copyTask: false);
                var controls = Fields(editor.Content).ToArray();
                SmokeAssert(controls.OfType<CheckBox>().Count() == 6 && editor.Read() == loaded,
                    "In-place writing must be available only for one copy task");
                CheckTransferOptionHelp(editor, controls, copy: false, defaults);
            }
        }
        finally { await TransferPolicyStore.SaveAsync(backend, previous); }
        results.Add(new { scenario = "transfer-policy-controls", fields = 25, optionHelp = true, passed = true });
    }
}
#endif
