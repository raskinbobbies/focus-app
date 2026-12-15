using System.Reflection;

namespace FocusApp.Outlook;

/// Pure classification of Outlook COM attach errors (shared by OutlookCom.TryAttach and Focus.Tests).
public static class OutlookAttachRule
{
    public const int MK_E_UNAVAILABLE = unchecked((int)0x800401E3);
    public const int E_ACCESSDENIED = unchecked((int)0x80070005);
    public const int CO_E_SERVER_EXEC_FAILURE = unchecked((int)0x80080005);
    public const int RPC_E_CALL_REJECTED = unchecked((int)0x80010001);
    public const int RPC_E_SERVERCALL_RETRYLATER = unchecked((int)0x8001010A);

    public static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;

    public static bool IsStartingHResult(int hr) =>
        hr is MK_E_UNAVAILABLE or RPC_E_CALL_REJECTED or RPC_E_SERVERCALL_RETRYLATER;

    public static bool IsDeniedHResult(int hr) =>
        hr is E_ACCESSDENIED or CO_E_SERVER_EXEC_FAILURE;
}
