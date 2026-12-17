using System;
using System.IO;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class PreviewPathSupportTests
{
    [Fact]
    public void IsPathBackedPreviewType_CoversImagesPdfAudioAndVideoOnly()
    {
        Assert.True(PreviewPathSupport.IsPathBackedPreviewType("image"));
        Assert.True(PreviewPathSupport.IsPathBackedPreviewType("pdf"));
        Assert.True(PreviewPathSupport.IsPathBackedPreviewType("AUDIO"));
        Assert.True(PreviewPathSupport.IsPathBackedPreviewType("video"));

        Assert.False(PreviewPathSupport.IsPathBackedPreviewType("text"));
        Assert.False(PreviewPathSupport.IsPathBackedPreviewType("archive"));
        Assert.False(PreviewPathSupport.IsPathBackedPreviewType(null));
    }

    [Fact]
    public async Task CanUsePathBackedPreview_RequiresExistingFilesystemPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sumafile-preview-{Guid.NewGuid():N}.pdf");
        File.WriteAllText(path, "%PDF-1.7");

        try
        {
            Assert.True(await PreviewPathSupport.CanUsePathBackedPreviewAsync(path, "pdf"));
            Assert.True(await PreviewPathSupport.CanUsePathBackedPreviewAsync(path, "image"));
            Assert.False(await PreviewPathSupport.CanUsePathBackedPreviewAsync(path + ".missing", "pdf"));
            Assert.False(await PreviewPathSupport.CanUsePathBackedPreviewAsync("", "video"));
            Assert.False(await PreviewPathSupport.CanUsePathBackedPreviewAsync(Path.GetTempPath(), "image"));
            Assert.False(await PreviewPathSupport.CanUsePathBackedPreviewAsync(path, "text"));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                PreviewPathSupport.CanUsePathBackedPreviewAsync(path, "video", canceled.Token));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
