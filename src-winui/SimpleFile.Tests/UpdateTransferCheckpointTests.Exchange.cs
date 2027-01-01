using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class UpdateTransferCheckpointTests
{
    private const string Verified = "b.4.0.3.0.5";
    private const string Original = "b.2.0.1.0.6";

    private string AcceptExchange(Guid id, string path, int layout)
    {
        var operation = id.ToString("N");
        var digest = layout switch
        {
            9 => LocalCopyPilot.Checksum("replace-proposal-v1", operation, Source, Target,
                "a.1.0.1", "b.2.0.2", Revision, Original),
            10 => LocalCopyPilot.Checksum("verified-move-proposal-v1", operation, Source, Target,
                "a.1.0.1", "b.2.0.2", Revision),
            _ => throw new ArgumentOutOfRangeException(nameof(layout)),
        };
        using (var db = new LocalDatabase(path))
        {
            if (layout == 9) db.Execute($"ALTER TABLE proposal ADD COLUMN existing_revision TEXT DEFAULT '{Original}'");
            db.Execute($"PRAGMA user_version={layout}; UPDATE proposal SET checksum='{digest}'");
        }
        var intent = Accept(id, path, layout == 10 ? "local-move-v2:create-only:staged:retain" :
            "local-replace-v1:retain:staged:flush");
        using var ticket = new LocalDatabase(path);
        ticket.Execute("CREATE TABLE replacement_steps(version INTEGER,phase TEXT,original TEXT,replacement TEXT,checksum TEXT)");
        var original = layout == 9 ? Original : Revision;
        var staged = layout == 9 ? "b.4.0.4.0.4" : Verified;
        var parked = original[..^1] + "7";
        Add("prepared", original, staged);
        Add("parked", parked, staged);
        Add("published", parked, layout == 9 ? "b.4.0.4.0.5" : Verified);
        return intent;

        void Add(string phase, string oldFile, string newFile)
        {
            var stamp = LocalCopyPilot.Checksum("replace-step-v1", digest, "0", phase, oldFile, newFile);
            ticket.Execute($"INSERT INTO replacement_steps VALUES(0,'{phase}','{oldFile}','{newFile}','{stamp}')");
        }
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(9, true)]
    [InlineData(10, false)]
    [InlineData(10, true)]
    public void CompletedExchangeRequiresTheFullJournalEvenBeforeAcknowledgement(int layout, bool acknowledged)
    {
        var (path, _) = Complete(acknowledged, layout: layout);
        var before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
        using (var db = new LocalDatabase(path)) db.Execute("DELETE FROM replacement_steps WHERE phase='parked'");
        before = Snapshot();
        Assert.Throws<InvalidDataException>(Verify);
        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public void AStoppedExchangeMayHaveOnePartialJournalButCannotSkipAStage(int layout)
    {
        var (id, path) = Proposal();
        var digest = AcceptExchange(id, path, layout);
        var leaf = layout == 9 ? $".sumafile-{id:N}.ready" : "child";
        using (var db = new LocalDatabase(path)) db.Execute($"""
            DELETE FROM replacement_steps WHERE phase='published';
            INSERT INTO copy_stage VALUES('{digest}', 'Z:\offline\.{leaf}.abcd0123456789ef.sumafile-partial', 'b.4');
            """);
        var before = Snapshot();
        Verify();
        Assert.Equal(before, Snapshot());
        using (var db = new LocalDatabase(path)) db.Execute("DELETE FROM replacement_steps WHERE phase='prepared'");
        Assert.Throws<InvalidDataException>(Verify);
    }
}
