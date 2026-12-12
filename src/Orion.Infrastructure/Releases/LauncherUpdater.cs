using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Orion.Application;
using Orion.Domain;
using Orion.Infrastructure.Linux;

namespace Orion.Infrastructure.Releases;

public enum LauncherInstallKind { AppImage, Portable, Managed }

/// <summary>How this copy of Orion was installed. Path is the AppImage file or the portable bundle root.</summary>
public sealed record LauncherInstallation(LauncherInstallKind Kind, string Path)
{
    public bool CanUpdate => Kind != LauncherInstallKind.Managed;
}

public sealed record LauncherUpdate(string Current, string Latest, Release Release, LauncherInstallation Installation)
{
    public bool Available => LauncherUpdater.IsNewer(Latest, Current);
}

/// <summary>A downloaded, verified update that is applied after Orion exits.</summary>
public sealed record PreparedLauncherUpdate(LauncherInstallation Installation, string Version, string? StagedBundle, string? StagingRoot);

/// <summary>
/// Updates the official AppImage or portable tar.gz from the latest stable GitHub release.
/// Package-manager installations (for example /opt or /usr) are only notified.
/// </summary>
public sealed class LauncherUpdater(IReleaseClient releases, AssetDownloader downloader, HttpClient http,
    LauncherInstallation installation, string current, string logDirectory)
{
    public static Repository Repository { get; } = new("BedrockNative", "OrionLauncher");
    public LauncherInstallation Installation => installation;
    public string Current => current;

    public static string CurrentVersion()
    {
        var assembly = typeof(LauncherUpdater).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        // Source Link appends +<commit>; it is not part of the release version.
        var metadata = version.IndexOf('+');
        return metadata < 0 ? version : version[..metadata];
    }

    public static LauncherInstallation Detect(string? appImage, string baseDirectory)
    {
        if (appImage is not null && Path.IsPathFullyQualified(appImage) && File.Exists(appImage))
            return new(Updatable(Path.GetDirectoryName(appImage)!, appImage) ? LauncherInstallKind.AppImage : LauncherInstallKind.Managed, appImage);
        var root = Path.GetFullPath(Path.Combine(baseDirectory, "../../.."));
        if (File.Exists(Path.Combine(root, "AppRun")) && Directory.Exists(Path.Combine(baseDirectory, "runtimes")))
            return new(Updatable(Path.GetDirectoryName(root)!, root) ? LauncherInstallKind.Portable : LauncherInstallKind.Managed, root);
        return new(LauncherInstallKind.Managed, Path.GetFullPath(baseDirectory));
    }

    // System locations belong to a package manager even when they happen to be writable.
    private static bool Updatable(string directory, string target)
    {
        foreach (var system in new[] { "/usr/", "/opt/", "/nix/", "/snap/", "/app/" })
            if ((target + "/").StartsWith(system, StringComparison.Ordinal)) return false;
        var probe = Path.Combine(directory, ".orion-write-" + Guid.NewGuid().ToString("N"));
        try { using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { } return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static readonly Regex VersionPattern = new(@"\Av?(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?\z");

    /// <summary>Semantic-version comparison of release versions; unparsable versions are never newer.</summary>
    public static bool IsNewer(string candidate, string current)
    {
        var a = VersionPattern.Match(candidate.Trim()); var b = VersionPattern.Match(current.Trim());
        if (!a.Success || !b.Success) return false;
        for (var i = 1; i <= 3; i++)
        {
            var compared = long.Parse(a.Groups[i].Value).CompareTo(long.Parse(b.Groups[i].Value));
            if (compared != 0) return compared > 0;
        }
        // A stable release is newer than a pre-release of the same version.
        return !a.Groups[4].Success && b.Groups[4].Success;
    }

    public async Task<LauncherUpdate> CheckAsync(CancellationToken ct)
    {
        var release = await releases.GetLatestAsync(Repository, ct);
        return new(current, release.Tag.TrimStart('v'), release, installation);
    }

    public static ReleaseAsset SelectAsset(Release release, LauncherInstallKind kind)
    {
        var suffix = kind switch
        {
            LauncherInstallKind.AppImage => "-linux-x64.AppImage",
            LauncherInstallKind.Portable => "-linux-x64.tar.gz",
            _ => throw new InvalidOperationException("This Orion installation is managed by a package manager."),
        };
        var expected = $"OrionLauncher-{release.Tag.TrimStart('v')}{suffix}";
        return release.Assets.SingleOrDefault(a => a.Name == expected)
            ?? throw new InvalidDataException($"Release {release.Tag} has no {expected} asset.");
    }

    /// <summary>Downloads and verifies the update next to the installation, without touching the running copy.</summary>
    public async Task<PreparedLauncherUpdate> PrepareAsync(LauncherUpdate update, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (!update.Available) throw new InvalidOperationException("Orion is already up to date.");
        var asset = await WithChecksumAsync(update.Release, SelectAsset(update.Release, installation.Kind), ct);
        var directory = Path.GetDirectoryName(installation.Path)!;
        if (installation.Kind == LauncherInstallKind.AppImage)
        {
            var staged = Path.Combine(directory, "." + Path.GetFileName(installation.Path) + ".orion-update");
            progress?.Report(new($"Downloading Orion {update.Latest}"));
            try
            {
                await downloader.DownloadAsync(asset, staged, progress, ct);
                File.SetUnixFileMode(staged, File.GetUnixFileMode(installation.Path) | UnixFileMode.UserExecute | UnixFileMode.UserRead);
                // The running image keeps its open file; replacing the path is atomic and keeps shortcuts valid.
                File.Move(staged, installation.Path, overwrite: true);
            }
            catch { File.Delete(staged); throw; }
            finally { File.Delete(staged + ".json"); }
            return new(installation, update.Latest, null, null);
        }
        var stage = Path.Combine(directory, $".orion-update-{update.Latest}");
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        Directory.CreateDirectory(stage);
        try
        {
            var archive = Path.Combine(stage, "download.tar.gz");
            progress?.Report(new($"Downloading Orion {update.Latest}"));
            await downloader.DownloadAsync(asset, archive, progress, ct);
            var extracted = Path.Combine(stage, "files");
            progress?.Report(new($"Extracting Orion {update.Latest}"));
            await Task.Run(() => TarArchive.ExtractAsync(archive, extracted, ct), ct);
            File.Delete(archive); File.Delete(archive + ".json");
            var roots = Directory.GetDirectories(extracted);
            if (roots.Length != 1 || Directory.EnumerateFileSystemEntries(extracted).Count() != 1
                || !File.Exists(Path.Combine(roots[0], "AppRun")) || !File.Exists(Path.Combine(roots[0], "usr/lib/orion/OrionLauncher")))
                throw new InvalidDataException("The downloaded Orion archive does not contain a portable bundle.");
            return new(installation, update.Latest, roots[0], stage);
        }
        catch { Directory.Delete(stage, recursive: true); throw; }
    }

    private async Task<ReleaseAsset> WithChecksumAsync(Release release, ReleaseAsset asset, CancellationToken ct)
    {
        if (asset.Digest is not null) return asset;
        // Older GitHub metadata has no digest; the release's SHA256SUMS is then required.
        var sums = release.Assets.SingleOrDefault(a => a.Name == "SHA256SUMS")
            ?? throw new InvalidDataException($"Release {release.Tag} has no checksum for {asset.Name}.");
        if (sums.Download.Scheme != "https") throw new InvalidDataException("Downloads require HTTPS.");
        var text = await http.GetStringAsync(sums.Download, ct);
        var hash = ParseChecksum(text, asset.Name) ?? throw new InvalidDataException($"SHA256SUMS does not list {asset.Name}.");
        return asset with { Digest = "sha256:" + hash };
    }

    public static string? ParseChecksum(string sums, string name)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == name && Regex.IsMatch(parts[0], @"\A[0-9a-fA-F]{64}\z"))
                return parts[0];
        }
        return null;
    }

    // Runs after this process exits so the single-instance lock is free and a
    // portable bundle is never replaced underneath the running runtime.
    public const string RestartScript = """
        exec >>"$5" 2>&1
        pid=$1 target=$2 staged=$3 stage=$4
        shift 5
        waited=0
        while kill -0 "$pid" 2>/dev/null && [ "$waited" -lt 600 ]; do sleep 0.1; waited=$((waited + 1)); done
        if [ -n "$staged" ]; then
          previous="$(dirname -- "$target")/.orion-previous-$$"
          if mv -T -- "$target" "$previous"; then
            if mv -T -- "$staged" "$target"; then echo "Installed $staged as $target"; rm -rf -- "$previous"
            else echo "Could not install the update; restoring the previous bundle"; mv -T -- "$previous" "$target"; fi
          else echo "Could not move $target aside; keeping the current version"; fi
          rm -rf -- "$stage"
        fi
        exec "$@"
        """;

    /// <summary>Starts a detached helper that waits for this process, applies the update and starts Orion again.</summary>
    public ProcessStartInfo RestartCommand(PreparedLauncherUpdate prepared, int processId)
    {
        Directory.CreateDirectory(logDirectory);
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var argument in new[] { "-c", RestartScript, "orion-update", processId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            prepared.Installation.Path, prepared.StagedBundle ?? "", prepared.StagingRoot ?? "", Path.Combine(logDirectory, "launcher-update.log") })
            info.ArgumentList.Add(argument);
        info.ArgumentList.Add(prepared.Installation.Kind == LauncherInstallKind.AppImage
            ? prepared.Installation.Path : Path.Combine(prepared.Installation.Path, "AppRun"));
        // The new copy sets up its own bundle environment.
        DesktopFolderLauncher.CleanEnvironment(info.Environment);
        return info;
    }

    public void Restart(PreparedLauncherUpdate prepared) =>
        Process.Start(RestartCommand(prepared, Environment.ProcessId))?.Dispose();

    /// <summary>Removes leftovers of an interrupted portable update.</summary>
    public void CleanupInterrupted()
    {
        if (installation.Kind != LauncherInstallKind.Portable) return;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(Path.GetDirectoryName(installation.Path)!, ".orion-*"))
            {
                var name = Path.GetFileName(folder);
                if (name.StartsWith(".orion-update-", StringComparison.Ordinal) || name.StartsWith(".orion-previous-", StringComparison.Ordinal))
                    Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
