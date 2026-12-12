namespace Orion.Infrastructure.Runtime;

/// <summary>Recognizes Xodus output that means its stored Microsoft device session can no longer be used.</summary>
public static class XodusSessionHealth
{
    // Xodus re-authenticates the device only when its token is missing. When
    // login.live.com rejects a stored token, the service panics on the SOAP
    // Fault instead of renewing it, and the game cannot sign in. Signing out
    // (which removes the device token) and in again is the supported recovery.
    public static bool IndicatesExpiredSession(string output) =>
        output.Contains("Exchange token supports only singular token", StringComparison.Ordinal)
        && output.Contains("Fault", StringComparison.Ordinal);

    // `xodus-cli login` reuses the stored device token too. When Microsoft
    // rejects it, the fault response has no WS-Addressing Action header and the
    // CLI panics while deserializing it, so retrying the same sign-in cannot work.
    public static bool IndicatesRejectedLogin(string output) =>
        output.Contains("failed to login", StringComparison.Ordinal)
        && output.Contains("missing field `wsa:Action`", StringComparison.Ordinal);
}

/// <summary>The Microsoft session used by Xodus expired; the user must sign in again.</summary>
public sealed class XodusSessionExpiredException()
    : InvalidOperationException("The Microsoft session used by Xodus expired. Sign in again in Accounts.");
