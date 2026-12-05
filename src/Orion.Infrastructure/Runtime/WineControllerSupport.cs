using System.Text;

namespace Orion.Infrastructure.Runtime;

/// <summary>Lets Wine present PlayStation and other SDL-supported controllers as XInput/GameInput gamepads.</summary>
public static class WineControllerSupport
{
    private const string WineBusKey = @"[System\\ControlSet001\\Services\\winebus]";
    private const string Option = "\"DisableHidraw\"";
    public const string OptionLine = Option + "=dword:00000001";

    // winebus passes DualShock 4/DualSense controllers through hidraw by default.
    // The game then sees a raw Sony HID device, which GameInput and XInput do not
    // treat as a gamepad. Without hidraw, Wine's SDL backend maps the controller
    // and exposes an XInput-compatible (IG_) device. The prefix's system.reg is
    // edited directly, only while its private wineserver is stopped, instead of
    // running `wine reg add` before each launch. An explicit value is preserved,
    // so setting DisableHidraw to 0 in the prefix opts out.
    /// <returns>True when the prefix registry was changed.</returns>
    public static bool Ensure(string prefix)
    {
        var path = Path.Combine(prefix, "system.reg");
        // A new prefix is created by Wine on first launch; it is configured on the next one.
        if (!File.Exists(path)) return false;
        var text = File.ReadAllText(path, Encoding.Latin1);
        var updated = Apply(text);
        if (updated is null) return false;
        var temporary = path + ".orion-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, updated, Encoding.Latin1);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return true;
    }

    /// <summary>Returns the registry text with the option added, or null when no change is needed or possible.</summary>
    public static string? Apply(string registry)
    {
        var lines = registry.Split('\n');
        var header = Array.FindIndex(lines, l => l.StartsWith(WineBusKey, StringComparison.OrdinalIgnoreCase)
            && (l.Length == WineBusKey.Length || l[WineBusKey.Length] == ' '));
        // wineboot creates the service key; a prefix without it is left to Wine.
        if (header < 0) return null;
        var end = header + 1;
        while (end < lines.Length && !lines[end].StartsWith('[')) end++;
        for (var i = header + 1; i < end; i++)
            if (lines[i].StartsWith(Option + "=", StringComparison.OrdinalIgnoreCase)) return null;
        // Insert after the last value or metadata line, before the blank separator.
        var insert = end;
        while (insert > header + 1 && lines[insert - 1].Trim().Length == 0) insert--;
        var result = new List<string>(lines);
        result.Insert(insert, OptionLine);
        return string.Join('\n', result);
    }
}
