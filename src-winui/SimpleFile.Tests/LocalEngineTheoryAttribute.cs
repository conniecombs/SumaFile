using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalEngineTheoryAttribute : TheoryAttribute
{
    public LocalEngineTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")) ||
            string.IsNullOrEmpty(LocalCopyServiceTheoryAttribute.Service))
            Skip = "Build and stage the isolated engine pilot to run this test.";
    }
}
