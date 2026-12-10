using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Security;

/// <summary>Keep Windows UI/file identity separate from the authenticated AD credential.</summary>
public static class OperatorProcessIdentity
{
    private static string? _sid;
    private static string? _adSid;
    private static AdCredentialContext? _adCredentials;
    public static void BindAdCredentials(AdCredentialContext credentials, string sid)
    {
        _ = new SecurityIdentifier(sid);
        if (_adSid is not null && _adSid != sid) throw new InvalidOperationException("The signed-in AD operator cannot change within this session.");
        _adCredentials = credentials; _adSid = sid;
    }
    public static void AssertAdCredentials(AdCredentialContext? credentials)
    {
        if (_adCredentials is null) return; // Bootstrap has not authenticated an AD operator yet.
        if (credentials is null) throw new UnauthorizedAccessException("SU credentials are required for AD actions. Windows-account AD fallback is disabled.");
        if (ReferenceEquals(credentials, _adCredentials)) return;
        var name = credentials.Username;
        if (!name.Contains('\\') && !name.Contains('@') && !string.IsNullOrWhiteSpace(credentials.Domain)) name += "@" + credentials.Domain;
        RequireMatch(_adSid!, ((SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier))).Value);
    }
    public static bool IsConfigured => _sid is not null;
    public static string ExpectedSid => _sid ?? throw new InvalidOperationException("A verified Windows session is required.");
    public static Action<string, int, string>? ProcessStarted { get; set; }
    public static void Configure(string expectedSid)
    {
        RequireMatch(expectedSid, GetProcessSid(Environment.ProcessId));
        if (_sid is not null && _sid != expectedSid) throw new InvalidOperationException("The operator identity cannot change during a session.");
        _sid = expectedSid;
        Environment.SetEnvironmentVariable("INVMGR_OPERATOR_SID", expectedSid);
    }
    public static void RequireMatch(string expected, string actual)
    {
        if (!new SecurityIdentifier(expected).Equals(new SecurityIdentifier(actual)))
            throw new UnauthorizedAccessException("The account SID does not match the required identity. The operation was stopped.");
    }
    public static void AssertCurrent()
    {
        RequireMatch(ExpectedSid, GetProcessSid(Environment.ProcessId));
        using var effective = WindowsIdentity.GetCurrent();
        RequireMatch(ExpectedSid, effective.User?.Value ?? "");
    }
    public static void AssertAccount(string username, string? domain = null)
    {
        AssertCurrent();
        var account = username.Contains('\\') || username.Contains('@') || string.IsNullOrWhiteSpace(domain) ? username : domain + "\\" + username;
        RequireMatch(ExpectedSid, ((SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier))).Value);
    }
    public static void ValidateStart(ProcessStartInfo start)
    {
        AssertCurrent();
        if (start.UseShellExecute || !string.IsNullOrEmpty(start.UserName) || !string.IsNullOrEmpty(start.Verb))
            throw new InvalidOperationException("Helpers must inherit the verified Windows session; shell or alternate-account launches are not allowed.");
        if (!Path.IsPathFullyQualified(start.FileName)) throw new InvalidOperationException("Helpers require an absolute executable path.");
    }
    public static Process Start(ProcessStartInfo start)
    {
        ValidateStart(start);
        start.Environment["INVMGR_OPERATOR_SID"] = ExpectedSid;
        var process = Process.Start(start) ?? throw new IOException("Could not start the Windows-session helper.");
        try
        {
            RequireMatch(ExpectedSid, GetProcessSid(process.Id));
            ProcessStarted?.Invoke(Path.GetFileName(start.FileName), process.Id, ExpectedSid);
            return process;
        }
        catch { try { if (!process.HasExited) process.Kill(); } catch { } process.Dispose(); throw; }
    }
    public static IDisposable BindLifetime(Process process)
    {
        AssertCurrent();RequireMatch(ExpectedSid,GetProcessSid(process.Id));
        return new Offboarding.OffboardingProcessJob(process);
    }
    public static string GetProcessSid(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!OpenProcessToken(process, 8, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User?.Value ?? throw new UnauthorizedAccessException("Windows process has no user SID.");
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}
