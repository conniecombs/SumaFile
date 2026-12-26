using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData("1.b.3.4.5.7", true)]
    [InlineData("2.a.3.4.5.7", true)]
    [InlineData("1.a.3.4.5.7", false)]
    [InlineData("1.b.9.4.5.7", false)]
    [InlineData("1.b.3.9.5.7", false)]
    [InlineData("1.b.3.4.9.7", false)]
    public void LocalVerifiedMoveRequiresNewIdentityAndPreservedFileMetadata(string revision, bool valid)
    {
        var id = Guid.NewGuid();
        var operation = id.ToString("N");
        var receipt = new LocalCopyReceipt
        {
            OperationId = operation, AttemptId = operation + "-1", ReceiptId = operation + "-1-terminal",
            IntentDigest = new string('a', 64), Sequence = 2, Status = "completed", Reason = "verifiedMove",
            Source = "input", Destination = "output", SourceRevision = "1.a.3.4.5.6",
            Revision = revision, UndoEligible = true,
        };
        if (valid) LocalCopyPilot.ValidateReceiptShape(id, receipt);
        else Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ValidateReceiptShape(id, receipt));
    }

    [Fact]
    public void LocalVerifiedMoveHidesOnlyServiceRecoveryNamesInBothPilotFolders()
    {
        var f = new ProfileFixture();
        try
        {
            const string stem = ".sumafile-abcdef1234567890abcdef1234567890";
            string[] visible = [stem + ".undo.txt", stem + "0.ready", stem[..^1] + ".undo",
                stem[..^1] + "z.ready", "document.undo", ".sumafile-not-a-ticket.ready"];
            foreach (var name in visible.Append(stem + ".undo").Append(stem.ToUpperInvariant() + ".READY"))
            {
                File.WriteAllText(f.Input(name), "input");
                File.WriteAllText(f.Output(name), "output");
            }
            foreach (var input in new[] { true, false })
            {
                var folder = PilotDesktopController.ListFolder(f.Profile, input, default);
                Assert.True(folder.Available);
                Assert.Equal(visible.Order(StringComparer.OrdinalIgnoreCase), folder.Files.Select(file => file.Name));
            }
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }

    [Theory]
    [InlineData(".sumafile-abcdef1234567890abcdef1234567890.ready")]
    [InlineData(".SUMAFILE-ABCDEF1234567890ABCDEF1234567890.UNDO")]
    public void LocalVerifiedMoveRejectsRecoverySelectionsButReadsExistingTickets(string name)
    {
        var f = new ProfileFixture();
        try
        {
            var source = f.Input(Path.Combine("nested", name));
            var destination = f.Output(Path.Combine("nested", name));
            Assert.False(LocalCopyScope.Accepts(f.Input(""), f.Output(""), source, f.Output("nested")));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReserveShared(f.Profile, source, destination));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReserveMove(f.Profile, source, destination, "rev"));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReserveVerifiedMove(f.Profile, source, destination, "rev"));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReserveReplace(f.Profile, source, destination, "rev", "old"));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReserveKeepBoth(f.Profile, f.Input("file"), destination, "rev", "old"));
            Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReserveShared(f.Profile, f.Input(name), f.Output(name)));
            var queue = Path.Combine(f.Profile, "transfer-queue");
            Assert.Empty(Directory.EnumerateFiles(queue));

            var id = Guid.NewGuid();
            LocalCopyPilot.CreateProposal(Path.Combine(queue, $"{id:N}.queue"), id.ToString("N"), f.Input(name), f.Output(name));
            Assert.Equal((f.Input(name), f.Output(name), false), LocalCopyPilot.ReadProposal(f.Profile, id, default));
            Assert.True(LocalCopyScope.Nested(f.Profile, source, destination));
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }
}
