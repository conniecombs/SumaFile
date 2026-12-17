using System;
using System.IO;
using System.Threading.Tasks;

public static class SumaFileTestFolders
{
    // Disjoint filenames and CreateNew ensure a reused or unexpected path fails.
    public static void Create(string root, bool albums) => Create(root, albums, false);

    public static void CreatePeer(string root) => Create(root, false, true);

    private static void Create(string root, bool albums, bool peer)
    {
        int parts = albums ? 300 : 5;
        int count = albums ? 2000000 : 100000;
        Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = 5 }, part =>
        {
            var folder = Directory.CreateDirectory(albums
                ? Path.Combine(root, "album-" + part.ToString("D3")) : root).FullName;
            for (int i = part; i < count; i += parts)
            {
                var name = albums ? "photo-" + i.ToString("D7") + ".jpg" :
                    (peer ? "other-" : "row-") + i.ToString("D6") + ".txt";
                using var handle = File.OpenHandle(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write);
            }
        });
    }
}
