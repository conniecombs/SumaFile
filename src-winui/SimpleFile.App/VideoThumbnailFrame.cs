namespace SimpleFile.App;

internal readonly record struct VideoThumbnailFrame(int Percent)
{
    public const int DefaultPercent = 25;

    public static VideoThumbnailFrame Default => new(DefaultPercent);

    public string CacheToken => Percent.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
