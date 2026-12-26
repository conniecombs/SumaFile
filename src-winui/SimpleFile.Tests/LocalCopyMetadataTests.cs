using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetEaFile(SafeFileHandle file, [Out] nuint[] io, byte[] record, uint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryEaFile(SafeFileHandle file, [Out] nuint[] io, [Out] byte[] record, uint length,
        byte singleEntry, byte[] names, uint namesLength, nint index, byte restart);

    // A single FILE_FULL_EA_INFORMATION entry. Use binary data longer than
    // the service's initial query buffer, including embedded zero bytes.
    private static byte[] WriteTestEa(string path, byte seed)
    {
        const int size = 1024;
        var record = new byte[8 + 8 + 1 + size];
        record[5] = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), size);
        "SUMAFILE"u8.CopyTo(record.AsSpan(8));
        new Random(seed).NextBytes(record.AsSpan(17));
        record[18] = 0;
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
        Assert.Equal(0, NtSetEaFile(file, new nuint[2], record, (uint)record.Length));
        return record;
    }

    private static void AssertTestEa(string path, byte[] expected)
    {
        // Ask specifically for the user EA so Windows' own attributes do
        // not affect the result. IO_STATUS_BLOCK contains two native words.
        var names = new byte[5 + 8 + 1];
        names[4] = 8;
        "SUMAFILE"u8.CopyTo(names.AsSpan(5));
        var io = new nuint[2];
        var actual = new byte[expected.Length + 3];
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(0, NtQueryEaFile(file, io, actual, (uint)actual.Length, 1, names, (uint)names.Length, 0, 1));
        Assert.InRange(io[1], (nuint)expected.Length, (nuint)actual.Length);
        Assert.Equal(expected, actual[..expected.Length]);
    }

    [LocalCopyServiceTheory]
    [InlineData("copy")]
    [InlineData("move")]
    [InlineData("keepBoth")]
    public async Task EngineFileFidelityPreservesBinaryExtendedAttributesThroughHistory(string action)
    {
        var f = new ProfileFixture();
        var move = action == "move";
        var source = f.Input("item.txt");
        var original = f.Output("item.txt");
        var target = action == "keepBoth" ? f.Output("item (2).txt") : original;
        File.WriteAllText(source, "selected");
        var expected = WriteTestEa(source, 1);
        byte[]? existing = null;
        if (action == "keepBoth")
        {
            File.WriteAllText(original, "occupied");
            existing = WriteTestEa(original, 2);
        }
        var id = action switch
        {
            "move" => LocalCopyPilot.ReserveMove(f.Profile, source, target, FileRevision.Read(source)),
            "keepBoth" => LocalCopyPilot.ReserveKeepBoth(f.Profile, source, target, FileRevision.Read(source), FileRevision.Read(original)),
            _ => LocalCopyPilot.ReserveShared(f.Profile, source, target),
        };
        var retained = move ? source : Path.Combine(f.Profile, $"undo-{id:N}.kept");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        Assert.Equal(move ? 0 : 1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = move ? await LocalCopyPilot.SubmitMoveAsync(client, f.Profile, id, epoch, ct)
                : await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal(move ? "moved" : "published", receipt.Reason);
            AssertTestEa(target, expected);
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct)).State);
            AssertTestEa(retained, expected);
            Assert.Equal("restored", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct)).State);
            AssertTestEa(target, expected);
        }, ct, shared: true));
        if (!move) AssertTestEa(source, expected);
        if (existing is not null) AssertTestEa(original, existing);
        Directory.Delete(f.Root, recursive: true);
    }

    private static string OwnerAndAccess(string path)
    {
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        return new FileInfo(path).GetAccessControl(sections).GetSecurityDescriptorSddlForm(sections);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EngineFileFidelityRespectsNtfsSecurityThroughUndoAndRedo(bool move)
    {
        var f = new ProfileFixture();
        var output = Directory.CreateDirectory(f.Output("album"));
        var source = f.Input("photo.bin");
        var target = Path.Combine(output.FullName, "photo.bin");
        File.WriteAllText(source, "private photo");

        // The only custom permissions are in this disposable workspace.
        // Give the input a protected DACL and the destination an inheritable
        // rule. A normal new file here is the reference for a fresh copy.
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User!;
        var fileRules = new FileSecurity();
        fileRules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        fileRules.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(source).SetAccessControl(fileRules);
        var folderRules = new DirectorySecurity();
        folderRules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        folderRules.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        output.SetAccessControl(folderRules);
        var sibling = Path.Combine(output.FullName, "reference.bin");
        File.WriteAllText(sibling, "destination reference");
        var original = OwnerAndAccess(source);
        var inherited = OwnerAndAccess(sibling);
        Assert.NotEqual(original, inherited);
        var expected = move ? original : inherited;
        var id = move ? LocalCopyPilot.ReserveMove(f.Profile, source, target, FileRevision.Read(source))
            : LocalCopyPilot.ReserveShared(f.Profile, source, target);
        var returnPath = move ? source : Path.Combine(f.Profile, $"undo-{id:N}.kept");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        Assert.Equal(move ? 0 : 1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = move ? await LocalCopyPilot.SubmitMoveAsync(client, f.Profile, id, epoch, ct)
                : await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal(move ? "moved" : "published", receipt.Reason);
            Assert.Equal(expected, OwnerAndAccess(target));
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct)).State);
            Assert.Equal(expected, OwnerAndAccess(returnPath));
            Assert.Equal("restored", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct)).State);
            Assert.Equal(expected, OwnerAndAccess(target));
        }, ct, shared: true));
        Assert.Equal("private photo", File.ReadAllText(target));
        Assert.False(File.Exists(returnPath));
        if (!move) Assert.Equal(original, OwnerAndAccess(source));
        Assert.Equal(inherited, OwnerAndAccess(sibling));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EngineMoveFidelityRejectsStreamsAndLinksEvenWithCurrentRevision(bool link)
    {
        var f = new ProfileFixture();
        var source = f.Input("selected.bin");
        var target = f.Output("selected.bin");
        File.WriteAllText(source, "selected");
        var extra = link ? f.Input("link.bin") : source + ":notes";
        if (link) Assert.True(CreateHardLinkW(extra, source, IntPtr.Zero));
        else File.WriteAllText(extra, "stream");

        // Bind the proposal after the change. A stale revision check on its
        // own cannot protect against a submitter that missed the metadata.
        var id = LocalCopyPilot.ReserveMove(f.Profile, source, target, FileRevision.Read(source));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitMoveAsync(client, f.Profile, id, epoch, ct));
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct)).State);
            Assert.Empty((await client.GetLocalCopyPageAsync(epoch, 0, 0, 64, ct)).Entries);
        }, ct, shared: true));
        Assert.Equal("selected", File.ReadAllText(source));
        Assert.Equal(link ? "selected" : "stream", File.ReadAllText(extra));
        Assert.False(File.Exists(target));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EngineMoveFidelityRefusesNewStreamsAndLinksDuringReview(bool link) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var first = f.Input("first.bin");
            var last = f.Input("last.bin");
            File.WriteAllText(first, "first");
            File.WriteAllText(last, "last");
            var extra = link ? f.Input("link.bin") : last + ":notes";
            await Assert.ThrowsAsync<IOException>(() => route.EnqueueMoveAsync(manager, [first, last], route.Output, items =>
            {
                Assert.Equal(new[] { first, last }, items.Select(item => item.Source));
                if (link) Assert.True(CreateHardLinkW(extra, last, IntPtr.Zero));
                else File.WriteAllText(extra, "stream");
                return Task.FromResult(true);
            }));
            Assert.Equal(link ? "last" : "stream", File.ReadAllText(extra));
            Assert.Equal("last", File.ReadAllText(last));
            Assert.Equal("first", File.ReadAllText(first));
            Assert.Empty(Directory.GetFiles(route.Output));
            Assert.Empty(manager.Operations);
            Assert.Empty(Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            Assert.Empty((await peer.Client.GetLocalCopyPageAsync(peer.Epoch, 0, 0, 64, ct)).Entries);
        });

    [LocalCopyServiceTheory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task EngineFileFidelityHistoryRefusesAddedStreamsAndLinks(bool move, bool redo, bool link)
    {
        var f = new ProfileFixture();
        var source = f.Input("owned.bin");
        var target = f.Output("owned.bin");
        File.WriteAllText(source, "untouched");
        var id = move ? LocalCopyPilot.ReserveMove(f.Profile, source, target, FileRevision.Read(source))
            : LocalCopyPilot.ReserveShared(f.Profile, source, target);
        var other = move ? source : Path.Combine(f.Profile, $"undo-{id:N}.kept");
        var from = redo ? other : target;
        var vacant = redo ? target : other;
        var extra = link ? f.Input("link.bin") : from + ":notes";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        Assert.Equal(move ? 0 : 1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = move ? await LocalCopyPilot.SubmitMoveAsync(client, f.Profile, id, epoch, ct)
                : await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.True(receipt.UndoEligible);
            if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
            var before = await client.GetLocalCopyHistoryAsync(epoch, receipt.OperationId, ct);
            if (link) Assert.True(CreateHardLinkW(extra, from, IntPtr.Zero));
            else File.WriteAllText(extra, "stream");
            await Assert.ThrowsAsync<IpcException>(() => ApplyHistory(client, epoch, receipt,
                HistoryCommand(), before.Version, redo ? "redo" : "undo", ct));
            Assert.Equal(before, await client.GetLocalCopyHistoryAsync(epoch, receipt.OperationId, ct));
        }, ct, shared: true));
        Assert.False(File.Exists(vacant));
        Assert.Equal("untouched", File.ReadAllText(from));
        Assert.Equal(link ? "untouched" : "stream", File.ReadAllText(extra));
        if (!move) Assert.Equal("untouched", File.ReadAllText(source));
        Directory.Delete(f.Root, recursive: true);
    }
}
