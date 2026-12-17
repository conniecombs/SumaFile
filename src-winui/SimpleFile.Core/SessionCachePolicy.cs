namespace SimpleFile.Core;

/// <summary>Limits apply to reusable data, never the working set of an open view or transfer.</summary>
internal readonly record struct SessionCacheLimits(long Service, long Images, long Videos, long Icons, long Search)
{
    internal long Total => Service + Images + Videos + Icons + Search;
}

internal static class SessionCachePolicy
{
    internal const long MiB = 1024 * 1024;
    internal const string Setting = "performance.sessionCache.v1";
    internal const string Auto = "Auto";
    internal const string Off = "Off";
    internal static readonly string[] Choices = [Auto, Off, "64", "128", "256", "512", "1024"];

    internal static string Normalize(string? choice) =>
        choice is not null && Choices.Contains(choice, StringComparer.Ordinal) ? choice : Auto;

    internal static int BudgetMiB(string? choice, long physicalBytes) => Normalize(choice) switch
    {
        Off => 0,
        Auto => (physicalBytes / MiB) switch
        {
            <= 0 => 128,
            < 4_096 => 64,
            < 8_192 => 96,
            < 16_384 => 160,
            < 32_768 => 256,
            < 65_536 => 384,
            _ => 512
        },
        var size => int.Parse(size, System.Globalization.CultureInfo.InvariantCulture)
    };

    // Hysteresis prevents eviction loops if another app is briefly allocating large buffers.
    internal static bool IsLow(bool lowSignal, long physicalBytes, long availableBytes, bool wasLow)
    {
        if (lowSignal) return true;
        if (physicalBytes <= 0 || availableBytes < 0) return false;
        var low = Math.Clamp(physicalBytes / 16, 192 * MiB, 1024 * MiB);
        return availableBytes < (wasLow ? low * 2 : low);
    }

    internal static SessionCacheLimits Limits(string? choice, long physicalBytes, bool low)
    {
        long total = BudgetMiB(choice, physicalBytes) * MiB;
        if (low)
        {
            // Discard decoded images and videos first. Keep a small allowance for navigation.
            var remaining = Math.Min(total / 4, 48 * MiB);
            var icons = Math.Min(remaining / 8, MiB);
            return new(remaining - icons, 0, 0, icons, 0);
        }
        const long weights = 168 + 96 + 32 + 16 + 8;
        long images = total * 96 / weights, videos = total * 32 / weights, shell = total * 16 / weights;
        long search = total * 8 / weights;
        return new(total - images - videos - shell - search, images, videos, shell, search);
    }
}
