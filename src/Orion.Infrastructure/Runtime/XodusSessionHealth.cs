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
}

/// <summary>The Microsoft session used by Xodus expired; the user must sign in again.</summary>
public sealed class XodusSessionExpiredException()
    : InvalidOperationException("The Microsoft session used by Xodus expired. Sign in again in Accounts.");
