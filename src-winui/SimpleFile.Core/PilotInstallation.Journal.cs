using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleFile.Core;

internal sealed partial class PilotInstallation
{
    // A same-length rewrite can land inside one filesystem timestamp tick.
    // Keep the bounded protected bytes as well as the identity and times.
    private sealed record JournalSnapshot(string Stamp, byte[] Bytes)
    {
        internal void RequireSame(JournalSnapshot other)
        {
            if (Stamp != other.Stamp || !Bytes.AsSpan().SequenceEqual(other.Bytes))
                throw new IOException("The update selection changed during this transition.");
        }
    }

    private JournalSnapshot WriteSelection(PilotSelection state, JournalSnapshot? expected)
    {
        using var portable = PilotPortable.Validate(_root, state);
        if (PilotInventory.InstallIdentity(_root) != _identity || !Members().SequenceEqual(state.Members))
            throw new InvalidDataException("The installation or its owner set changed.");
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(state, Strict), _entropy,
            DataProtectionScope.CurrentUser);
        if (data.Length > 512 * 1024) throw new InvalidDataException("Selection record too large.");
        var identity = FileRevision.PublishSelectionRecord(Path.Combine(_root, Journal), data,
            expected is null ? null : () => expected.RequireSame(ReadJournal()));
        var confirmed = ReadJournal();
        if (!confirmed.Stamp.StartsWith(identity, StringComparison.Ordinal) ||
            !confirmed.Bytes.AsSpan().SequenceEqual(data))
            throw new IOException("The published selection could not be confirmed.");
        return confirmed;
    }

    // WritePilotRecord renames its exclusive handle, then closes it. A
    // concurrent Settings refresh can see the new name between those calls.
    // Retry only that sharing violation, never a missing or invalid journal.
    private FileStream OpenJournal()
    {
        var path = Path.Combine(_root, Journal);
        for (var attempt = 0; ; attempt++)
        {
            try { return FileRevision.OpenOrdinaryFile(path, allowRename: true); }
            catch (IOException error) when (attempt < 10 &&
                error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 32 })
            {
                Thread.Sleep(10);
            }
        }
    }

    // A reader can delay replacement on Windows even with delete sharing.
    // Release the handle as soon as the bounded snapshot is in memory.
    // Authentication and membership checks still apply to every read.
    private JournalSnapshot ReadJournal()
    {
        using var file = OpenJournal();
        if (file.Length is <= 0 or > 512 * 1024 || !FileRevision.IsPlainInventoryFile(file.SafeFileHandle))
            throw new InvalidDataException("Expected a single ordinary selection record.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var stamp = FileRevision.ViewerVersion(file);
        if (stamp.Length == 0) throw new IOException("Cannot identify the selection record.");
        return new(stamp, bytes);
    }

    internal PilotSelection Read() => DecodeSelection(ReadJournal());

    private PilotSelection DecodeSelection(JournalSnapshot journal)
    {
        var state = JsonSerializer.Deserialize<PilotSelection>(
            ProtectedData.Unprotect(journal.Bytes, _entropy, DataProtectionScope.CurrentUser), Strict);
        if (state is not { Version: >= 1 and <= PilotSelection.Latest, Revision: > 0 } ||
            state.InstallId != _identity ||
            state.Selected.Sequence > state.SequenceFloor || !Enum.IsDefined(state.Phase) ||
            !Members().SequenceEqual(state.Members))
            throw new InvalidDataException("Invalid installation selection or membership.");
        state.Publishers?.Validate(state);
        using var portable = PilotPortable.Validate(_root, state);
        return state;
    }

    // Each transition owns its lock and the exact revision it last read or
    // published. A fresh recovery takes a new authenticated snapshot. A worker
    // already in flight cannot adopt a replacement, even with identical bytes.
    private sealed class SelectionWriter(PilotInstallation owner) : IDisposable
    {
        private readonly IDisposable _lease = FileRevision.AcquirePilotTransitionLock(owner._root, "selection.lock");
        private JournalSnapshot? _current;

        private JournalSnapshot Current => _current ?? throw new InvalidOperationException("Read the selection first.");
        internal string Stamp => Current.Stamp;

        internal PilotSelection Read()
        {
            var snapshot = owner.ReadJournal();
            _current?.RequireSame(snapshot);
            var state = owner.DecodeSelection(snapshot);
            _current = snapshot;
            RequireCurrent();
            return state;
        }

        internal void RequireCurrent() => Current.RequireSame(owner.ReadJournal());

        internal void Save(PilotSelection state) => _current = owner.WriteSelection(state, Current);

        internal PilotSelection Publish(PilotSelection state, PilotPhase phase, string result)
        {
            var next = state with { Phase = phase, Result = result };
            Save(next);
            return next;
        }

        public void Dispose() => _lease.Dispose();
    }
}
