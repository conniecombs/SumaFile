using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Model a sector lost after publication while NTFS metadata survived.
    // Only touch a fixture file. Reproduce the recorded revision exactly
    // so a rejection based on a timestamp would fail the test.
    private static void DamageVerifiedPayload(string path)
    {
        const int basic = 0;
        var before = FileRevision.Read(path);
        var bytes = File.ReadAllBytes(path);
        var info = new byte[40]; // FILE_BASIC_INFO
        using (var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(ReadMoveMetadata(file, basic, info, (uint)info.Length));
            RandomAccess.Write(file, new byte[] { (byte)(bytes[^1] ^ 1) }, bytes.Length - 1);
            RandomAccess.FlushToDisk(file);
        }
        using (var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(RestoreMoveMetadata(file, basic, info, (uint)info.Length));
        Assert.Equal(before, FileRevision.Read(path));
        Assert.NotEqual(bytes, File.ReadAllBytes(path));
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadMoveMetadata(SafeFileHandle handle, int kind, [Out] byte[] data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle")]
    private static extern bool RestoreMoveMetadata(SafeFileHandle handle, int kind, byte[] data, uint size);

    [LocalCopyServiceTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LocalVerifiedMoveRejectsDataLossWithIntactMetadata(bool redo, bool damageOriginal)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        var receipt = await f.PublishAsync(undo: redo);
        var original = redo ? f.Source : f.Retained;
        var copy = redo ? f.Parked : f.Target;
        DamageVerifiedPayload(damageOriginal ? original : copy);
        await AssertDamagedHistoryRefusedAsync(f.Profile, receipt, redo, f.Source, f.Target, f.Retained, f.Parked);
        Assert.Equal("verified move contents", File.ReadAllText(damageOriginal ? copy : original));
    }
}
