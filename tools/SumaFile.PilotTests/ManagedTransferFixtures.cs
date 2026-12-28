using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private enum TrialReader { Move, KeepBoth, Replace, VerifiedMove, FolderCreation, ReviewLedger }

    private sealed partial class ManagedSetup
    {
        internal (int Sequence, TrialReader Reader)? MissingReader { get; init; }

        // Model an otherwise valid trial missing one required reader declaration.
        // Only change this fixture's private copy, before describing and signing it.
        private string LegacyReaderSource(string source, TrialReader missing)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Root, "legacy-reader")).FullName;
            foreach (var path in Directory.GetFiles(source))
                File.Copy(path, Path.Combine(folder, Path.GetFileName(path)));
            var assembly = Path.Combine(folder, "SumaFile.PilotTrial.dll");
            var bytes = File.ReadAllBytes(assembly);
            ReadOnlySpan<byte> key = missing switch
            {
                TrialReader.Move => "SumaFile.PilotTrial.MoveTicket"u8,
                TrialReader.KeepBoth => "SumaFile.PilotTrial.KeepBothTicket"u8,
                TrialReader.Replace => "SumaFile.PilotTrial.ReplaceTicket"u8,
                TrialReader.VerifiedMove => "SumaFile.PilotTrial.VerifiedMoveTicket"u8,
                TrialReader.FolderCreation => "SumaFile.PilotTrial.FolderTicket"u8,
                TrialReader.ReviewLedger => "SumaFile.PilotTrial.ReviewLedger"u8,
                _ => throw new ArgumentOutOfRangeException(nameof(missing)),
            };
            var offset = bytes.AsSpan().IndexOf(key);
            Assert.True(offset >= 0);
            Assert.Equal(-1, bytes.AsSpan(offset + key.Length).IndexOf(key));
            bytes[offset] = (byte)'X';
            File.WriteAllBytes(assembly, bytes);
            return folder;
        }
    }

    private static async Task<string> OpenManagedAdmission(NamedPipeJsonClient client, CancellationToken ct)
    {
        var state = await client.GetLocalCopyAdmissionAsync(ct);
        Assert.True(state.Frozen && state.Drained);
        await client.SetLocalCopyAdmissionAsync(state.Epoch, HistoryCommand(), state.Version, false, ct);
        return state.Epoch;
    }

    private sealed class EnrolledMove
    {
        private readonly ProfileFixture _files;
        private readonly string _sourceHash;
        internal readonly string Source, Target, Original;
        internal readonly Guid Id;
        internal string Kept => Path.Combine(_files.Profile, $"undo-{Id:N}.kept");
        internal string Retained => Path.Combine(_files.Profile, $"move-{Id:N}.kept");
        internal string Parked => Path.Combine(Path.GetDirectoryName(Target)!, $".sumafile-{Id:N}.undo");

        internal EnrolledMove(ProfileFixture files, bool nested = false, bool verified = false,
            string? output = null, byte[]? payload = null)
        {
            _files = files;
            Source = files.Input(nested ? @"inbox\move.txt" : "move.txt");
            Target = Path.Combine(output ?? files.Output(""), nested ? @"archive\move.txt" : "move.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
            using (var stream = new FileStream(Source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(payload is null ? "original managed file"u8 : payload.AsSpan());
            _sourceHash = Hash(Source);
            Original = FileRevision.Read(Source);
            Id = verified ? LocalCopyPilot.ReserveVerifiedMove(files.Profile, Source, Target, Original)
                : LocalCopyPilot.ReserveMove(files.Profile, Source, Target, Original);
        }

        internal Task<LocalCopyReceipt> Submit(NamedPipeJsonClient client, string epoch, CancellationToken ct) =>
            LocalCopyPilot.SubmitMoveAsync(client, _files.Profile, Id, epoch, ct);

        internal void Check(bool undone)
        {
            var path = undone ? Source : Target;
            Assert.False(File.Exists(undone ? Target : Source));
            Assert.Equal("original managed file", File.ReadAllText(path));
            Assert.Equal(Original.Split('.').Take(5), FileRevision.Read(path).Split('.').Take(5));
            Assert.False(File.Exists(Kept));
        }

        internal void CheckVerified(LocalCopyReceipt receipt, bool undone)
        {
            Assert.Equal("verifiedMove", receipt.Reason);
            Assert.Equal(Original, receipt.SourceRevision);
            Assert.True(receipt.UndoEligible);
            var original = undone ? Source : Retained;
            var copy = undone ? Parked : Target;
            Assert.False(File.Exists(undone ? Retained : Source));
            Assert.False(File.Exists(undone ? Target : Parked));
            Assert.False(File.Exists(Kept));
            Assert.True(LocalCopyPilot.SameMovedFile(Original, FileRevision.Read(original)));
            var revision = Assert.IsType<string>(receipt.Revision);
            Assert.False(LocalCopyPilot.SameMovedFile(Original, revision));
            Assert.True(LocalCopyPilot.SameMovedFile(revision, FileRevision.Read(copy)));
            Assert.Equal(_sourceHash, Hash(original));
            Assert.Equal(_sourceHash, Hash(copy));
        }
    }

    private sealed class ManagedConflict
    {
        private readonly ProfileFixture _files;
        private readonly string _original, _selected;
        internal readonly string Source, Occupied, Destination;

        internal ManagedConflict(ProfileFixture files, bool nested = false)
        {
            _files = files;
            Source = files.Input(nested ? @"nested\name.txt" : "name.txt");
            Occupied = files.Output(nested ? @"nested\name.txt" : "name.txt");
            Destination = files.Output(nested ? @"nested\name (2).txt" : "name (2).txt");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Occupied)!);
            File.WriteAllText(Source, "new contents");
            File.WriteAllText(Occupied, "old contents");
            _selected = FileRevision.Read(Source);
            _original = FileRevision.Read(Occupied);
        }

        internal Guid Reserve() =>
            LocalCopyPilot.ReserveKeepBoth(_files.Profile, Source, Destination, _selected, _original);

        internal Guid ReserveReplacement() =>
            LocalCopyPilot.ReserveReplace(_files.Profile, Source, Occupied, _selected, _original);

        internal string Retained(Guid id, bool undone) =>
            Path.Combine(_files.Profile, undone ? $"undo-{id:N}.kept" : $"replace-{id:N}.kept");

        internal void CheckReplacement(LocalCopyReceipt receipt, bool undone)
        {
            var id = Guid.ParseExact(receipt.OperationId, "N");
            Assert.Equal(Occupied, receipt.Destination);
            Assert.Equal(_selected, FileRevision.Read(Source));
            Assert.Equal(_selected, receipt.SourceRevision);
            Assert.True(receipt.UndoEligible);
            Assert.Equal("published", receipt.Reason);
            var oldFile = undone ? Occupied : Retained(id, false);
            var newFile = undone ? Retained(id, true) : Occupied;
            Assert.True(LocalCopyPilot.SameMovedFile(_original, FileRevision.Read(oldFile)));
            Assert.True(LocalCopyPilot.SameMovedFile(Assert.IsType<string>(receipt.Revision), FileRevision.Read(newFile)));
            Assert.Equal("old contents", File.ReadAllText(oldFile));
            Assert.Equal("new contents", File.ReadAllText(newFile));
            Assert.False(File.Exists(Retained(id, !undone)));
        }

        internal void Check(bool published)
        {
            Assert.Equal(_selected, FileRevision.Read(Source));
            Assert.Equal("new contents", File.ReadAllText(Source));
            Assert.Equal(_original, FileRevision.Read(Occupied));
            Assert.Equal("old contents", File.ReadAllText(Occupied));
            if (published) Assert.Equal(Hash(Source), Hash(Destination));
            else Assert.False(File.Exists(Destination));
        }
    }
}
