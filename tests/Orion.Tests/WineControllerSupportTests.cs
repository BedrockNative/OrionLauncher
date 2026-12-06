using Orion.Infrastructure.Runtime;

namespace Orion.Tests;

public sealed class WineControllerSupportTests
{
    private const string Registry = """
        WINE REGISTRY Version 2
        ;; All keys relative to \\Machine

        [System\\ControlSet001\\Services\\winebus] 1796442918
        #time=1dd846c71689138
        "Description"="Wine HID bus driver"
        "Start"=dword:00000002

        [System\\ControlSet001\\Services\\winebus\\Enum] 1796442918
        "Count"=dword:00000001

        """;

    [Fact]
    public void AddsTheOptionInsideTheWineBusKeyOnly()
    {
        var updated = WineControllerSupport.Apply(Registry)!;
        Assert.Contains("\"Start\"=dword:00000002\n" + WineControllerSupport.OptionLine + "\n\n[System\\\\ControlSet001\\\\Services\\\\winebus\\\\Enum]", updated);
        Assert.Single(updated.Split('\n'), l => l == WineControllerSupport.OptionLine);
        Assert.Null(WineControllerSupport.Apply(updated));
    }

    [Theory]
    [InlineData("\"DisableHidraw\"=dword:00000000")]
    [InlineData("\"disablehidraw\"=dword:00000001")]
    public void PreservesAnExplicitChoice(string line) =>
        Assert.Null(WineControllerSupport.Apply(Registry.Replace("\"Start\"=dword:00000002", line)));

    [Fact]
    public void LeavesPrefixesWithoutTheServiceKeyToWine()
    {
        Assert.Null(WineControllerSupport.Apply("WINE REGISTRY Version 2\n\n[Software\\\\Wine] 1\n\"A\"=\"B\"\n"));
        Assert.Null(WineControllerSupport.Apply(Registry.Replace("\\\\winebus] 1796442918", "\\\\winebusx] 1796442918")
            .Replace("\\\\winebus\\\\Enum]", "\\\\other]")));
    }

    [Fact]
    public void EditsADisposablePrefixOnceAndKeepsItsMode()
    {
        using var directory = new TestDirectory();
        var prefix = Path.Combine(directory.Root, "prefix");
        Assert.False(WineControllerSupport.Ensure(prefix));
        Directory.CreateDirectory(prefix);
        var path = Path.Combine(prefix, "system.reg");
        File.WriteAllText(path, Registry + "\"Path\"=\"caf\\xe9\"\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.True(WineControllerSupport.Ensure(prefix));
        var written = File.GetLastWriteTimeUtc(path);
        Assert.False(WineControllerSupport.Ensure(prefix));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Contains(WineControllerSupport.OptionLine, File.ReadAllText(path));
        Assert.EndsWith("\"Path\"=\"caf\\xe9\"\n", File.ReadAllText(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Single(Directory.GetFiles(prefix));
    }
}
