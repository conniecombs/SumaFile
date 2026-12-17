using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>What a transfer row says about the files it is copying right now.</summary>
public sealed class TransferActiveFilesTests
{
    private static TransferOperationViewModel Operation()
    {
        var operation = new TransferOperationViewModel(false, [@"D:\Movies"], @"V:\sync",
            (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        operation.SetOperationId("job");
        return operation;
    }

    private static TuningUpdate Active(params string[] paths) => new()
    {
        OperationId = "job",
        Concurrency = paths.Length,
        ActiveFiles = [.. paths.Select(path => new ActiveFile { Path = path, Current = 1, Total = 10 })],
    };

    // Path.Combine, so the formatter finds the file name with either platform's separator.
    private static readonly string MovieA = Path.Combine("Movies", "Movie A.mkv");

    private static ProgressUpdate Running(string currentItem) => new()
    {
        OperationId = "job",
        Status = "running",
        Current = 10,
        Total = 100,
        CurrentItem = currentItem,
    };

    [Fact]
    public void AnActiveFileSplitsIntoItsFolderAndItsNameOnAnyPlatform()
    {
        var windows = new ActiveTransferFile(@"D:\Movies\2024\Movie A.mkv");
        Assert.Equal("Movie A.mkv", windows.Name);
        Assert.Equal(@"D:\Movies\2024\", windows.Folder);

        var share = new ActiveTransferFile(@"\\nas\media\clip.mp4");
        Assert.Equal("clip.mp4", share.Name);
        Assert.Equal(@"\\nas\media\", share.Folder);

        var forward = new ActiveTransferFile("/home/user/a.txt");
        Assert.Equal("a.txt", forward.Name);
        Assert.Equal("/home/user/", forward.Folder);

        var bare = new ActiveTransferFile("image.jpg");
        Assert.Equal("image.jpg", bare.Name);
        Assert.Equal("", bare.Folder);
    }

    [Fact]
    public void ActiveFilesAreGroupedByFolderWithFoldersAndNamesInOrder()
    {
        var operation = Operation();
        operation.ApplyTuning(Active(
            @"D:\Movies\2024\Movie B.mkv",
            @"D:\Movies\2023\Movie C.mkv",
            @"D:\Movies\2024\Movie A.mkv",
            @"D:\Movies\2024\movie a2.mkv"));

        Assert.Equal([@"D:\Movies\2023\", @"D:\Movies\2024\"], operation.ActiveFolders.Select(folder => folder.Folder));
        Assert.Equal(["Movie C.mkv"], operation.ActiveFolders[0].Files.Select(file => file.Name));
        Assert.Equal(["Movie A.mkv", "movie a2.mkv", "Movie B.mkv"], operation.ActiveFolders[1].Files.Select(file => file.Name));
        // The flat list is unchanged: one row per file, in the order the service reported them.
        Assert.Equal(4, operation.ActiveFiles.Count);
        Assert.Same(operation.ActiveFiles[1], operation.ActiveFolders[0].Files[0]);
    }

    [Fact]
    public void FoldersThatDifferOnlyInCaseAreOneGroup()
    {
        var operation = Operation();
        operation.ApplyTuning(Active(@"D:\Movies\a.mkv", @"d:\movies\b.mkv"));

        var folder = Assert.Single(operation.ActiveFolders);
        Assert.Equal(["a.mkv", "b.mkv"], folder.Files.Select(file => file.Name));
    }

    [Fact]
    public void AnUpdateKeepsTheRowsThatAreStillActiveAndDropsEmptyFolders()
    {
        var operation = Operation();
        operation.ApplyTuning(Active(@"D:\a\1.bin", @"D:\a\2.bin", @"D:\b\3.bin"));
        var folderA = operation.ActiveFolders[0];
        var second = folderA.Files[1];

        operation.ApplyTuning(Active(@"D:\a\2.bin", @"D:\a\0.bin", @"D:\c\4.bin"));

        Assert.Equal([@"D:\a\", @"D:\c\"], operation.ActiveFolders.Select(folder => folder.Folder));
        Assert.Same(folderA, operation.ActiveFolders[0]);
        Assert.Equal(["0.bin", "2.bin"], folderA.Files.Select(file => file.Name));
        Assert.Same(second, folderA.Files[1]);
    }

    [Fact]
    public void CompletionEmptiesTheFolders()
    {
        var operation = Operation();
        operation.ApplyTuning(Active(@"D:\a\1.bin", @"D:\b\2.bin"));
        operation.Complete(TransferOperationStatus.Completed);

        Assert.Empty(operation.ActiveFolders);
        Assert.Empty(operation.ActiveFiles);
    }

    [Fact]
    public void TheRowNamesOneFileAndCountsTheOthers()
    {
        var operation = Operation();
        operation.ApplyProgress(Running(MovieA));
        Assert.Equal("Movie A.mkv", operation.CurrentItemText);
        Assert.Equal("", operation.CurrentItemSuffix);

        operation.ApplyTuning(Active(Enumerable.Range(0, 8).Select(i => $@"D:\Movies\Movie {i}.mkv").ToArray()));
        Assert.Equal(" and 7 more files", operation.CurrentItemSuffix);
        Assert.Equal("Movie A.mkv and 7 more files", operation.CurrentItemLine);

        operation.ApplyTuning(Active(@"D:\Movies\Movie 0.mkv", @"D:\Movies\Movie 1.mkv"));
        Assert.Equal(" and 1 more file", operation.CurrentItemSuffix);

        operation.ApplyTuning(Active(@"D:\Movies\Movie 0.mkv"));
        Assert.Equal("", operation.CurrentItemSuffix);
        Assert.Equal("Movie A.mkv", operation.CurrentItemLine);
    }

    [Fact]
    public void TheCountIsOfEveryActiveFileNotOnlyTheRowsShown()
    {
        var operation = Operation();
        operation.ApplyProgress(Running(MovieA));
        operation.ApplyTuning(Active(Enumerable.Range(0, 40).Select(i => $@"D:\many\{i}.bin").ToArray()));

        Assert.Equal(32, operation.ActiveFiles.Count);
        Assert.Equal(" and 39 more files", operation.CurrentItemSuffix);
    }

    [Fact]
    public void TheCountIsNotAddedToAStatusLine()
    {
        var operation = Operation();
        // No current item yet: the line is a status ("Preparing transfer"), not a file name.
        operation.ApplyProgress(Running(""));
        operation.ApplyTuning(Active(@"D:\a\1.bin", @"D:\a\2.bin"));
        Assert.Equal("", operation.CurrentItemSuffix);

        operation.ApplyProgress(Running(MovieA));
        Assert.Equal(" and 1 more file", operation.CurrentItemSuffix);

        operation.Complete(TransferOperationStatus.Completed);
        Assert.Equal("Transfer complete", operation.CurrentItemText);
        Assert.Equal("", operation.CurrentItemSuffix);
        Assert.Equal("Transfer complete", operation.CurrentItemLine);
    }

    [Fact]
    public void ChangingTheCountRaisesTheLineSoTheWindowRedrawsIt()
    {
        var operation = Operation();
        operation.ApplyProgress(Running(MovieA));
        var raised = new List<string?>();
        operation.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        operation.ApplyTuning(Active(@"D:\a\1.bin", @"D:\a\2.bin"));

        Assert.Contains(nameof(TransferOperationViewModel.CurrentItemSuffix), raised);
        Assert.Contains(nameof(TransferOperationViewModel.CurrentItemLine), raised);
    }

    private const ulong Mb = 1024 * 1024;

    private static ActiveFile File(string path, ulong current, ulong total, bool saving = false) =>
        new() { Path = path, Current = current, Total = total, Saving = saving };

    /// <summary>
    /// A file that is being flushed says "Saving to disk" where its bytes stand, once a second of updates has
    /// found it so with its bytes where they were. Its bytes come back when they move or the flush is over.
    /// </summary>
    [Fact]
    public void AFileLineSaysSavingToDiskWhileTheFileIsBeingFlushed()
    {
        var start = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset At(int milliseconds) => start.AddMilliseconds(milliseconds);
        var line = new ActiveTransferFile(@"D:\Movies\Movie A.mkv");
        Assert.Equal("Starting", line.Progress);

        line.Update(File(line.Path, 100 * Mb, 400 * Mb), At(0));
        Assert.Equal("100 MB / 400 MB", line.Progress);

        // The flush begins: the bytes stay for a second of it.
        line.Update(File(line.Path, 120 * Mb, 400 * Mb, saving: true), At(200));
        Assert.Equal("120 MB / 400 MB", line.Progress);
        line.Update(File(line.Path, 120 * Mb, 400 * Mb, saving: true), At(400));
        line.Update(File(line.Path, 120 * Mb, 400 * Mb, saving: true), At(1200));
        Assert.Equal("120 MB / 400 MB", line.Progress);
        line.Update(File(line.Path, 120 * Mb, 400 * Mb, saving: true), At(1400));
        Assert.Equal("Saving to disk", line.Progress);
        line.Update(File(line.Path, 120 * Mb, 400 * Mb, saving: true), At(9000));
        Assert.Equal("Saving to disk", line.Progress);

        // Bytes again, with the next flush already begun.
        line.Update(File(line.Path, 140 * Mb, 400 * Mb, saving: true), At(9200));
        Assert.Equal("140 MB / 400 MB", line.Progress);
        line.Update(File(line.Path, 140 * Mb, 400 * Mb, saving: true), At(9400));
        line.Update(File(line.Path, 140 * Mb, 400 * Mb, saving: true), At(11000));
        Assert.Equal("Saving to disk", line.Progress);

        // The flush is over: the bytes, although they have not moved.
        line.Update(File(line.Path, 140 * Mb, 400 * Mb), At(11200));
        Assert.Equal("140 MB / 400 MB", line.Progress);
    }

    /// <summary>
    /// A large file is flushed a step at a time while it is written. Most updates then find it being flushed,
    /// and its bytes move between them: the line shows the bytes throughout.
    /// </summary>
    [Fact]
    public void AFileLineKeepsItsBytesThroughShortFlushes()
    {
        var start = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var line = new ActiveTransferFile(@"D:\Movies\Movie A.mkv");

        for (var tick = 1; tick <= 50; tick++)
        {
            // Four updates of five find bytes written; every one finds the file being flushed.
            var written = (ulong)(tick - (tick / 5)) * 4 * Mb;
            line.Update(File(line.Path, written, 400 * Mb, saving: true), start.AddMilliseconds(tick * 200));
            Assert.Equal($"{written / Mb} MB / 400 MB", line.Progress);
        }
    }

    /// <summary>A file without bytes keeps "Finishing", also while its end is flushed.</summary>
    [Fact]
    public void AFileLineWithoutBytesSaysFinishingAlsoWhileItIsFlushed()
    {
        var start = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var line = new ActiveTransferFile(@"D:\Movies\empty.txt");

        line.Update(File(line.Path, 0, 0, saving: true), start);
        line.Update(File(line.Path, 0, 0, saving: true), start.AddSeconds(1));
        line.Update(File(line.Path, 0, 0, saving: true), start.AddSeconds(5));

        Assert.Equal("Finishing", line.Progress);
    }

    private static ProgressUpdate Written(string pass, ulong written) => new()
    {
        OperationId = pass,
        OperationType = "copy",
        Status = "running",
        Current = written,
        Transferred = written,
        Total = 1000 * Mb,
        CurrentItem = MovieA,
    };

    private static TuningUpdate Listed(params ActiveFile[] files) =>
        new() { OperationId = "job", Concurrency = files.Length, ActiveFiles = files };

    /// <summary>
    /// A row at 10 MB/s with 50 MB of 1000 MB written, on a clock the test moves a fifth of a second at a time.
    /// </summary>
    private sealed class SteadyRow
    {
        private DateTimeOffset _now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        private ulong _written;

        public SteadyRow()
        {
            Row = new TransferOperationViewModel(false, [@"D:\Movies"], @"V:\sync",
                (_, _) => Task.FromResult(TransferOperationStatus.Completed), () => _now);
            Row.SetOperationId("job");
            Row.ApplyProgress(Written("job", 0));
            for (var beat = 1; beat <= 25; beat++)
            {
                _now = _now.AddMilliseconds(200);
                _written += 2 * Mb;
                Row.ApplyProgress(Written("job", _written));
            }

            Assert.Equal("10 MB/s", Row.SpeedText);
            Assert.Equal("1m 35s remaining", Row.EtaText);
        }

        public TransferOperationViewModel Row { get; }

        /// <summary>
        /// A fifth of a second without a byte more: the bytes are told first, then the files in progress when
        /// given, as the file service sends them.
        /// </summary>
        public void Beat(TuningUpdate? files = null, string pass = "job")
        {
            _now = _now.AddMilliseconds(200);
            Row.ApplyProgress(Written(pass, _written));
            if (files is not null)
            {
                Row.ApplyTuning(files);
            }
        }
    }

    /// <summary>
    /// When every file a task is copying is being flushed and nothing is written, the row says "Saving to disk"
    /// where its speed stands, with the time remaining it showed, and Details says so on each file's line.
    /// </summary>
    [Fact]
    public void TheRowSaysSavingToDiskWhileEveryFileIsBeingFlushed()
    {
        var steady = new SteadyRow();
        var row = steady.Row;
        var flushed = Listed(
            File(@"D:\Movies\Movie A.mkv", 30 * Mb, 600 * Mb, saving: true),
            File(@"D:\Movies\Movie B.mkv", 20 * Mb, 400 * Mb, saving: true));

        // The row learns of the flush after the first beat, and for a second from the next the speed stays and
        // the lines keep their bytes.
        for (var beat = 1; beat <= 6; beat++)
        {
            steady.Beat(flushed);
            Assert.Equal("10 MB/s", row.SpeedText);
        }

        Assert.Equal(["30 MB / 600 MB", "20 MB / 400 MB"], row.ActiveFiles.Select(file => file.Progress));

        // Ten seconds of it, far beyond a stall.
        for (var beat = 1; beat <= 50; beat++)
        {
            steady.Beat(flushed);
            Assert.Equal("Saving to disk", row.SpeedText);
            Assert.Equal("1m 35s remaining", row.EtaText);
        }

        Assert.Equal(["Saving to disk", "Saving to disk"], row.ActiveFiles.Select(file => file.Progress));

        // One file is written again: the row no longer does nothing but flush.
        steady.Beat(Listed(
            File(@"D:\Movies\Movie A.mkv", 30 * Mb, 600 * Mb, saving: true),
            File(@"D:\Movies\Movie B.mkv", 20 * Mb, 400 * Mb)));
        steady.Beat();
        Assert.Equal("10 MB/s", row.SpeedText);
        Assert.Equal(["Saving to disk", "20 MB / 400 MB"], row.ActiveFiles.Select(file => file.Progress));
    }

    /// <summary>
    /// With one of several files being flushed and nothing written, the row keeps its speed for as long as the
    /// flush takes. Without a flush, three seconds of that are a stall.
    /// </summary>
    [Fact]
    public void TheRowKeepsItsSpeedWhileOneOfItsFilesIsBeingFlushed()
    {
        var steady = new SteadyRow();
        var row = steady.Row;
        var one = Listed(
            File(@"D:\Movies\Movie A.mkv", 30 * Mb, 600 * Mb, saving: true),
            File(@"D:\Movies\Movie B.mkv", 20 * Mb, 400 * Mb));
        for (var beat = 1; beat <= 50; beat++)
        {
            steady.Beat(one);
            Assert.Equal("10 MB/s", row.SpeedText);
        }

        var none = Listed(
            File(@"D:\Movies\Movie A.mkv", 30 * Mb, 600 * Mb),
            File(@"D:\Movies\Movie B.mkv", 20 * Mb, 400 * Mb));
        for (var beat = 1; beat <= 10; beat++)
        {
            steady.Beat(none);
            Assert.Equal("10 MB/s", row.SpeedText);
        }

        for (var beat = 1; beat <= 10; beat++)
        {
            steady.Beat(none);
        }

        Assert.Equal("Calculating speed", row.SpeedText);
        Assert.Equal("Estimating time", row.EtaText);
    }

    /// <summary>
    /// What the files of one pass said about being flushed does not reach the next pass: its row says
    /// "Calculating speed" until its own bytes give a speed.
    /// </summary>
    [Fact]
    public void ANewPassForgetsThatFilesWereBeingFlushed()
    {
        var steady = new SteadyRow();
        var row = steady.Row;
        var flushed = Listed(File(@"D:\Movies\Movie A.mkv", 50 * Mb, 600 * Mb, saving: true));
        for (var beat = 1; beat <= 10; beat++)
        {
            steady.Beat(flushed);
        }

        Assert.Equal("Saving to disk", row.SpeedText);

        row.SetOperationId("job-2");
        for (var beat = 1; beat <= 10; beat++)
        {
            steady.Beat(pass: "job-2");
            Assert.Equal("Calculating speed", row.SpeedText);
        }
    }

    /// <summary>A row that ended says neither a speed nor "Saving to disk", and lists no file.</summary>
    [Fact]
    public void ARowThatEndedWhileItsFilesWereFlushedSaysNothingOfIt()
    {
        var steady = new SteadyRow();
        var row = steady.Row;
        var flushed = Listed(File(@"D:\Movies\Movie A.mkv", 50 * Mb, 600 * Mb, saving: true));
        for (var beat = 1; beat <= 10; beat++)
        {
            steady.Beat(flushed);
        }

        row.Complete(TransferOperationStatus.Completed);

        Assert.Equal("", row.SpeedText);
        Assert.Equal("Transfer complete", row.StatusDetailText);
        Assert.Empty(row.ActiveFiles);
    }
}
