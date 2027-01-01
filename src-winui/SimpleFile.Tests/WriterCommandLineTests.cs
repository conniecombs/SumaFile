using System.Diagnostics;
using System.Runtime.InteropServices;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class WriterCommandLineTests
{
    [Fact]
    public void EmptyQuotedAndUnicodeArgumentsRoundTripThroughWindows()
    {
        var start = new ProcessStartInfo(@"C:\some place\program.exe");
        string[] values = ["", "plain", "two words", "aa\tbb", "é 日", "trailing \\", "\\\\", "a\"b",
            "before\\\"after", "two\\\\" + "\"then", "unmatched\"", "&&", "%PATH%", "@file"];
        foreach (var arg in values) start.ArgumentList.Add(arg);
        var parsed = CommandLineToArgvW(WriterCommandLine.Build(start).ToString(), out var count);
        Assert.NotEqual(0, parsed);
        try
        {
            Assert.Equal(values.Length + 1, count);
            for (var i = 0; i < count; i++)
                Assert.Equal(i == 0 ? start.FileName : values[i - 1],
                    Marshal.PtrToStringUni(Marshal.ReadIntPtr(parsed, i * IntPtr.Size)));
        }
        finally { LocalFree(parsed); }
    }

    [Fact]
    public void InvalidInputsNeverTurnIntoAShorterOrDifferentCommand()
    {
        Assert.Throws<InvalidOperationException>(() => WriterCommandLine.Build(new("program.exe")));
        var start = new ProcessStartInfo(@"C:\tool.exe", "raw");
        Assert.Throws<InvalidOperationException>(() => WriterCommandLine.Build(start));
        start.Arguments = "";
        start.ArgumentList.Add("one\0two");
        Assert.Throws<ArgumentException>(() => WriterCommandLine.Build(start));
        start.ArgumentList[0] = new string('x', 32767);
        Assert.Throws<ArgumentException>(() => WriterCommandLine.Build(start));
        start.Environment.Clear();
        Assert.Equal("\0\0", new string(WriterCommandLine.EnvironmentBlock(start)));
        start.Environment["Z"] = "1=two";
        start.Environment["a"] = "é";
        Assert.Equal("a=é\0Z=1=two\0\0", new string(WriterCommandLine.EnvironmentBlock(start)));
        start.Environment["a"] = "a\0Z=3";
        Assert.Throws<ArgumentException>(() => WriterCommandLine.EnvironmentBlock(start));
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CommandLineToArgvW(string line, out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
