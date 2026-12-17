using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

/// <summary>Owns a window's accelerator registrations and synchronously claims the keys it handles.</summary>
internal sealed class ShortcutAcceleratorBinder(
    UIElement root,
    UiActionRunner actions,
    Func<ShortcutContext> readContext,
    Func<string, bool> providerShortcut,
    Func<string, ShortcutContext, Task> execute,
    Func<int, Task> jumpToTab)
{
    internal void Apply(IReadOnlyList<KeyboardShortcutAssignment> assignments,
        IReadOnlyList<Workflow> workflows, HashSet<Guid> activeWorkflowShortcuts)
    {
        root.KeyboardAccelerators.Clear();
        var registered = new HashSet<(string Command, VirtualKey Key, VirtualKeyModifiers Modifiers)>();
        foreach (var assignment in assignments.Where(item => item.IsEditable))
        {
            foreach (var shortcut in assignment.Shortcuts)
            {
                // The list owns an unmodified Enter. Old imports may also shadow a fixed binding.
                if (assignment.Id == "file.open" && !assignment.IsModified && shortcut == "Enter") continue;
                if (!KeyboardShortcutMap.TryParseShortcut(shortcut, out var gesture, out _) || gesture is null
                    || (assignment.IsModified && KeyboardShortcutMap.FixedBinding(gesture) != null)
                    || !TryMapVirtualKey(gesture.Key, out var key)) continue;

                var modifiers = ToVirtualKeyModifiers(gesture);
                if (registered.Add((assignment.Id, key, modifiers)))
                    root.KeyboardAccelerators.Add(CreateCommandAccelerator(assignment.Id, key, modifiers));

                // Ctrl+/ must work on the numpad's Divide as well as the main keyboard.
                foreach (var code in KeyboardShortcutMap.VirtualKeyCodesFor(gesture.Key).Skip(1))
                {
                    if (registered.Add((assignment.Id, (VirtualKey)code, modifiers)))
                        root.KeyboardAccelerators.Add(CreateCommandAccelerator(assignment.Id, (VirtualKey)code, modifiers));
                }
            }
        }

        AddFixedTabJumpAccelerators();
        activeWorkflowShortcuts.Clear();
        foreach (var recipe in workflows)
        {
            if (recipe.Shortcut.Length == 0 || recipe.ShortcutConflict(assignments) != null
                || !KeyboardShortcutMap.TryParseShortcut(recipe.Shortcut, out var gesture, out _) || gesture is null
                || !TryMapVirtualKey(gesture.Key, out var key)) continue;
            var modifiers = ToVirtualKeyModifiers(gesture);
            if (root.KeyboardAccelerators.Any(item => item.Key == key && item.Modifiers == modifiers)) continue;
            root.KeyboardAccelerators.Add(CreateCommandAccelerator(recipe.CommandId, key, modifiers));
            activeWorkflowShortcuts.Add(recipe.Id);
        }
    }

    private KeyboardAccelerator CreateCommandAccelerator(string commandId, VirtualKey key, VirtualKeyModifiers modifiers)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        var label = KeyboardShortcutMap.Find(commandId)?.Label ?? "Workflow";
        var bareKey = (modifiers & ~VirtualKeyModifiers.Shift) == VirtualKeyModifiers.None;
        // RunAsync enters its delegate synchronously. Never retain args past dispatch.
        accelerator.Invoked += (sender, args) => _ = actions.RunAsync(label, () =>
        {
            var context = readContext();
            var target = ShortcutController.Route(commandId, bareKey, context);
            if (target == ShortcutTarget.Yield) return Task.CompletedTask;
            if (target == ShortcutTarget.Provider)
            {
                args.Handled = providerShortcut(commandId);
                return Task.CompletedTask;
            }
            args.Handled = true;
            return execute(commandId, context);
        });
        return accelerator;
    }

    private void AddFixedTabJumpAccelerators()
    {
        for (var index = 1; index <= 9; index++)
        {
            var tabIndex = index;
            var accelerator = new KeyboardAccelerator
            {
                Key = (VirtualKey)((int)VirtualKey.Number0 + tabIndex),
                Modifiers = VirtualKeyModifiers.Control,
            };
            accelerator.Invoked += (sender, args) => _ = actions.RunAsync("Tab", () =>
            {
                var context = readContext();
                if (ShortcutController.Route("tabs.jump", false, context) != ShortcutTarget.Window)
                    return Task.CompletedTask;
                args.Handled = true;
                return context.EditingPath ? Task.CompletedTask : jumpToTab(tabIndex);
            });
            root.KeyboardAccelerators.Add(accelerator);
        }
    }

    private static VirtualKeyModifiers ToVirtualKeyModifiers(KeyboardShortcutGesture gesture)
    {
        var modifiers = VirtualKeyModifiers.None;
        if (gesture.Control)
        {
            modifiers |= VirtualKeyModifiers.Control;
        }

        if (gesture.Alt)
        {
            modifiers |= VirtualKeyModifiers.Menu;
        }

        if (gesture.Shift)
        {
            modifiers |= VirtualKeyModifiers.Shift;
        }

        if (gesture.Windows)
        {
            modifiers |= VirtualKeyModifiers.Windows;
        }

        return modifiers;
    }

    private static bool TryMapVirtualKey(string key, out VirtualKey virtualKey)
    {
        // Digits, punctuation and PrintScreen come from the table Core shares with the Settings
        // recorder (the main keyboard's code first); every other key name is a VirtualKey member.
        var codes = KeyboardShortcutMap.VirtualKeyCodesFor(key);
        virtualKey = codes.Count > 0
            ? (VirtualKey)codes[0]
            : Enum.TryParse<VirtualKey>(key, out var parsed) ? parsed : default;

        return virtualKey != default;
    }
}
