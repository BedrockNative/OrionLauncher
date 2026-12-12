using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Orion.Application;
using Orion.Domain;
using Orion.Infrastructure.Releases;

namespace Orion.Tests;

public sealed class LauncherUpdaterTests
{
    private sealed class Releases(Release release) : IReleaseClient
    {
        public Task<Release> GetLatestAsync(Repository repository, CancellationToken ct = default)
        {
            Assert.Equal("BedrockNative/OrionLauncher", repository.ToString());
            return Task.FromResult(release);
        }
    }

    private static Release ReleaseWith(string tag, params (string Name, byte[] Bytes, bool Digest)[] assets) =>
        new(tag, new($"https://github.com/BedrockNative/OrionLauncher/releases/tag/{tag}"), assets.Select((a, i) => new ReleaseAsset(i + 1, a.Name,
            new($"https://github.com/BedrockNative/OrionLauncher/releases/download/{tag}/{a.Name}"), a.Bytes.Length,
            a.Digest ? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(a.Bytes)) : null)).ToArray());

    private static LauncherUpdater Updater(Release release, LauncherInstallation installation, string logs, params (string Name, byte[] Bytes)[] files)
    {
        var http = new HttpClient(new ReleaseTests.Handler(request =>
        {
            var file = files.Single(f => request.RequestUri!.AbsolutePath.EndsWith("/" + f.Name, StringComparison.Ordinal));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.Bytes) };
        }));
        return new(new Releases(release), new(http), http, installation, "1.0.5", logs);
    }

    [Theory]
    [InlineData("1.0.6", "1.0.5", true)]
    [InlineData("v1.1.0", "1.0.9", true)]
    [InlineData("1.0.10", "1.0.9", true)]
    [InlineData("2.0.0", "1.99.99", true)]
    [InlineData("1.0.5", "1.0.5", false)]
    [InlineData("1.0.4", "1.0.5", false)]
    [InlineData("1.0.5", "1.0.5-rc.1", true)]
    [InlineData("1.0.5-rc.2", "1.0.5", false)]
    [InlineData("latest", "1.0.5", false)]
    [InlineData("1.0.6", "dev", false)]
    public void ComparesReleaseVersions(string candidate, string current, bool newer) =>
        Assert.Equal(newer, LauncherUpdater.IsNewer(candidate, current));

    [Fact]
    public void CurrentVersionIsTheReleaseVersion()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        Assert.Equal(File.ReadAllText(Path.Combine(root, "RELEASE_VERSION")).Trim(), LauncherUpdater.CurrentVersion());
    }

    [Fact]
    public void ParsesTheChecksumOfTheExactAsset()
    {
        var hash = new string('a', 64);
        var sums = $"{new string('b', 64)}  OrionLauncher-1.0.6-linux-x64.tar.gz\n{hash} *OrionLauncher-1.0.6-linux-x64.AppImage\n";
        Assert.Equal(hash, LauncherUpdater.ParseChecksum(sums, "OrionLauncher-1.0.6-linux-x64.AppImage"));
        Assert.Null(LauncherUpdater.ParseChecksum(sums, "OrionLauncher-1.0.6-linux-x64.AppImage.zsync"));
        Assert.Null(LauncherUpdater.ParseChecksum("short  OrionLauncher-1.0.6-linux-x64.AppImage", "OrionLauncher-1.0.6-linux-x64.AppImage"));
    }

    [Fact]
    public void DetectsAppImagePortableAndManagedInstallations()
    {
        using var directory = new TestDirectory();
        var image = Path.Combine(directory.Root, "Orion.AppImage");
        File.WriteAllText(image, "");
        Assert.Equal(new LauncherInstallation(LauncherInstallKind.AppImage, image), LauncherUpdater.Detect(image, "/unused/"));
        var bundle = Path.Combine(directory.Root, "OrionLauncher-1.0.5-linux-x64");
        var app = Path.Combine(bundle, "usr/lib/orion");
        Directory.CreateDirectory(Path.Combine(app, "runtimes"));
        File.WriteAllText(Path.Combine(bundle, "AppRun"), "");
        Assert.Equal(new LauncherInstallation(LauncherInstallKind.Portable, bundle), LauncherUpdater.Detect(null, app + "/"));
        Assert.Equal(LauncherInstallKind.Managed, LauncherUpdater.Detect(null, directory.Root).Kind);
        Assert.Equal(LauncherInstallKind.Managed, LauncherUpdater.Detect("/opt/orion/Orion.AppImage", directory.Root).Kind);
    }

    [Fact]
    public async Task ManagedInstallationsAreOnlyNotified()
    {
        using var directory = new TestDirectory();
        var release = ReleaseWith("v1.0.6", ("OrionLauncher-1.0.6-linux-x64.AppImage", [1], true));
        var updater = Updater(release, new(LauncherInstallKind.Managed, "/opt/orionlauncher"), directory.Root);
        var update = await updater.CheckAsync(default);
        Assert.True(update.Available);
        Assert.False(update.Installation.CanUpdate);
        await Assert.ThrowsAsync<InvalidOperationException>(() => updater.PrepareAsync(update, null, default));
    }

    [Fact]
    public async Task ReplacesTheAppImageOnlyAfterItsChecksumMatches()
    {
        using var directory = new TestDirectory();
        var image = Path.Combine(directory.Root, "OrionLauncher-1.0.5-linux-x64.AppImage");
        File.WriteAllText(image, "old");
        File.SetUnixFileMode(image, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var installation = new LauncherInstallation(LauncherInstallKind.AppImage, image);
        byte[] payload = "new image"u8.ToArray();
        const string name = "OrionLauncher-1.0.6-linux-x64.AppImage";

        var tampered = ReleaseWith("v1.0.6", (name, payload, false), ("SHA256SUMS", [], false));
        var wrongSums = System.Text.Encoding.ASCII.GetBytes($"{new string('0', 64)}  {name}\n");
        var rejecting = Updater(tampered, installation, directory.Root, (name, payload), ("SHA256SUMS", wrongSums));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await rejecting.PrepareAsync(await rejecting.CheckAsync(default), null, default));
        Assert.Equal("old", File.ReadAllText(image));
        Assert.Single(Directory.GetFiles(directory.Root));

        var sums = System.Text.Encoding.ASCII.GetBytes($"{Convert.ToHexStringLower(SHA256.HashData(payload))}  {name}\n");
        var updater = Updater(ReleaseWith("v1.0.6", (name, payload, false), ("SHA256SUMS", sums, false)), installation, directory.Root,
            (name, payload), ("SHA256SUMS", sums));
        var prepared = await updater.PrepareAsync(await updater.CheckAsync(default), null, default);
        Assert.Equal("new image", File.ReadAllText(image));
        Assert.True(File.GetUnixFileMode(image).HasFlag(UnixFileMode.UserExecute));
        Assert.Single(Directory.GetFiles(directory.Root));
        Assert.Null(prepared.StagedBundle);
        var restart = updater.RestartCommand(prepared, 1);
        Assert.Equal(image, restart.ArgumentList[^1]);
        Assert.DoesNotContain("APPIMAGE", restart.Environment.Keys);
    }

    [Fact]
    public async Task StagesAPortableBundleAndSwapsItAfterOrionExits()
    {
        using var directory = new TestDirectory();
        var apps = Path.Combine(directory.Root, "apps");
        var bundle = Path.Combine(apps, "OrionLauncher-1.0.5-linux-x64");
        Directory.CreateDirectory(bundle);
        File.WriteAllText(Path.Combine(bundle, "AppRun"), "old");
        var archive = await PortableArchiveAsync("OrionLauncher-1.0.6-linux-x64");
        const string name = "OrionLauncher-1.0.6-linux-x64.tar.gz";
        var installation = new LauncherInstallation(LauncherInstallKind.Portable, bundle);
        var updater = Updater(ReleaseWith("v1.0.6", (name, archive, true)), installation, Path.Combine(directory.Root, "logs"), (name, archive));
        var prepared = await updater.PrepareAsync(await updater.CheckAsync(default), null, default);
        Assert.Equal("old", File.ReadAllText(Path.Combine(bundle, "AppRun")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(prepared.StagedBundle!, "AppRun")));

        // A process that has already exited stands in for Orion; AppRun is replaced by a marker command.
        using var exited = Process.Start("true")!;
        await exited.WaitForExitAsync();
        var info = updater.RestartCommand(prepared, exited.Id);
        var marker = Path.Combine(apps, "started");
        info.ArgumentList[^1] = "/bin/sh";
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add($"echo started > '{marker}'");
        using (var helper = Process.Start(info)!) await helper.WaitForExitAsync();
        Assert.Equal("new", File.ReadAllText(Path.Combine(bundle, "AppRun")));
        Assert.Equal("started\n", File.ReadAllText(marker));
        Assert.Equal(new[] { "OrionLauncher-1.0.5-linux-x64", "started" },
            Directory.EnumerateFileSystemEntries(apps).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray());
        Assert.Contains("Installed", File.ReadAllText(Path.Combine(directory.Root, "logs", "launcher-update.log")));
    }

    [Fact]
    public void RemovesLeftoversOfAnInterruptedPortableUpdateOnly()
    {
        using var directory = new TestDirectory();
        var apps = Path.Combine(directory.Root, "apps");
        var bundle = Path.Combine(apps, "OrionLauncher");
        foreach (var folder in new[] { bundle, ".orion-update-1.0.6/files", ".orion-previous-12", ".orion-keep" })
            Directory.CreateDirectory(Path.Combine(apps, folder));
        Updater(ReleaseWith("v1.0.6"), new(LauncherInstallKind.Portable, bundle), directory.Root).CleanupInterrupted();
        Assert.Equal(new[] { ".orion-keep", "OrionLauncher" },
            Directory.GetDirectories(apps).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray());
    }

    private static async Task<byte[]> PortableArchiveAsync(string root)
    {
        using var memory = new MemoryStream();
        await using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        await using (var writer = new TarWriter(gzip))
        {
            async Task Add(string path, string text)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, $"{root}/{path}")
                { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), Mode = (UnixFileMode)0x1ED };
                await writer.WriteEntryAsync(entry);
            }
            await Add("AppRun", "new");
            await Add("usr/lib/orion/OrionLauncher", "binary");
        }
        return memory.ToArray();
    }
}
