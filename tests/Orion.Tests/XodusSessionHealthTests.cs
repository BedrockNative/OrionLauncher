using System.Net.Sockets;
using Orion.Domain;
using Orion.Infrastructure.Runtime;

namespace Orion.Tests;

public sealed class XodusSessionHealthTests
{
    private const string Panic = "not implemented: Exchange token supports only singular token right now Fault(Fault)";

    [Theory]
    [InlineData(Panic, true)]
    [InlineData(Panic + "\n", true)]
    [InlineData("thread 'tokio-rt-worker' (19452) panicked at crates/xodus/src/api/live/mod.rs:80:14:", false)]
    [InlineData("ERROR xodus_service::connection::xml: Failed parsing message: dns error", false)]
    [InlineData("", false)]
    public void RecognizesOnlyTheRejectedSessionPanic(string output, bool expired) =>
        Assert.Equal(expired, XodusSessionHealth.IndicatesExpiredSession(output));

    [Theory]
    [InlineData("failed to login: Custom { kind: Other, error: \"Error deserializing response Custom(\\\"missing field `wsa:Action`\\\")\" }", true)]
    [InlineData("thread 'main' (5944) panicked at crates/xodus-cli/src/commands/login.rs:21:10:", false)]
    [InlineData("Didn't log in", false)]
    [InlineData("failed to login: Custom { kind: Other, error: \"dns error\" }", false)]
    public void RecognizesOnlyTheRejectedLoginPanic(string output, bool rejected) =>
        Assert.Equal(rejected, XodusSessionHealth.IndicatesRejectedLogin(output));

    [Fact]
    public async Task ServiceReportsAnExpiredSessionOnceAndSessionsNameTheAccount()
    {
        using var directory = new TestDirectory();
        var runtime = Path.Combine(directory.Root, "xodus");
        Directory.CreateDirectory(runtime);
        var executable = Path.Combine(runtime, "xodus-service");
        // A synthetic service repeats the panic for several token requests; no
        // real account, keyring or Microsoft endpoint is involved.
        await File.WriteAllTextAsync(executable,
            $"#!/bin/sh\nsleep 1\nfor i in 1 2 3; do echo '{Panic}' >&2; done\nexec sleep 60\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var sessions = new XodusSessions(directory.Paths, new());
        var account = new string('a', 64);
        var reports = new List<string?>();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.SessionExpired += id => { lock (reports) reports.Add(id); reported.TrySetResult(); };
        var environment = XodusEnvironment.ForAccount(directory.Paths, account);
        Directory.CreateDirectory(directory.Paths.Runtime);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var start = sessions.GetAsync(new RuntimeInstallation("xodus", "test", runtime), account, CancellationToken.None);
        await Task.Delay(300);
        // The service removes stale socket files before starting; bind after that.
        socket.Bind(new UnixDomainSocketEndPoint(environment.SocketPath));
        socket.Listen(1);
        var session = await start.WaitAsync(TimeSpan.FromSeconds(10));
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);
        Assert.True(session.Service.SessionExpired);
        lock (reports) Assert.Equal([account], reports);
    }
}
