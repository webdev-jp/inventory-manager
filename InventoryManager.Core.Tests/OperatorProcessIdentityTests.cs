using System.Diagnostics;
using System.Security.Principal;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

[CollectionDefinition("Operator process identity", DisableParallelization = true)]
public class OperatorProcessIdentityCollection { }

[Collection("Operator process identity")]
public class OperatorProcessIdentityTests
{
    private static readonly string Sid = WindowsIdentity.GetCurrent().User!.Value;
    private static string PowerShell => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
    public OperatorProcessIdentityTests() => OperatorProcessIdentity.Configure(Sid);

    [Fact] public void CurrentProcessSidComesFromWindowsToken()
    {
        Assert.Equal(Sid, OperatorProcessIdentity.GetProcessSid(Environment.ProcessId));
        OperatorProcessIdentity.AssertCurrent();
    }
    [Fact] public void DifferentSidCannotConfigureOrReplaceSession()
    {
        Assert.Throws<UnauthorizedAccessException>(() => OperatorProcessIdentity.Configure("S-1-5-18"));
        Assert.Equal(Sid, OperatorProcessIdentity.ExpectedSid);
    }
    [Fact] public void DifferentAccountCannotBeUsedForAdOverride()
    {
        Assert.Throws<UnauthorizedAccessException>(() => OperatorProcessIdentity.AssertAccount("NT AUTHORITY\\SYSTEM"));
    }
    [Fact] public void WindowsFileIdentityAndAdCredentialIdentityCanDifferWithoutAdFallback()
    {
        var su = InventoryManager.Core.Ad.AdCredentialContext.FromPlainText("su-test@example.test", "test-only");
        OperatorProcessIdentity.BindAdCredentials(su, "S-1-5-21-100000001-100000002-100000003-4444");
        var ad = new InventoryManager.Core.Ad.AdService("example.test", su);
        Assert.Same(su, ad.Credentials);
        Assert.Equal(Sid, OperatorProcessIdentity.ExpectedSid);
        Assert.Throws<UnauthorizedAccessException>(() => new InventoryManager.Core.Ad.AdService("example.test"));
    }
    [Theory]
    [InlineData(true, "", "", "absolute")]
    [InlineData(false, "other-admin", "", "absolute")]
    [InlineData(false, "", "runas", "absolute")]
    [InlineData(false, "", "", "relative")]
    public void UnsafeLaunchIsRejectedBeforeStarting(bool shell, string user, string verb, string path)
    {
        var start = new ProcessStartInfo(path == "absolute" ? PowerShell : "powershell.exe") { UseShellExecute = shell, UserName = user, Verb = verb };
        Assert.Throws<InvalidOperationException>(() => OperatorProcessIdentity.ValidateStart(start));
    }
    [Fact] public async Task ActualHelperUsesSameSidAndReceivesRequiredIdentity()
    {
        var start = new ProcessStartInfo(PowerShell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value; $env:INVMGR_OPERATOR_SID; Start-Sleep -Milliseconds 700" }) start.ArgumentList.Add(arg);
        using var process = OperatorProcessIdentity.Start(start);
        Assert.Equal(Sid, OperatorProcessIdentity.GetProcessSid(process.Id));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(new[] { Sid, Sid }, (await process.StandardOutput.ReadToEndAsync()).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }
    [Theory]
    [InlineData("")]
    [InlineData("S-1-5-18")]
    public async Task PowerShellHelperRefusesMissingOrWrongIdentity(string expected)
    {
        var start = new ProcessStartInfo(PowerShell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["INVMGR_OPERATOR_SID"] = expected;
        start.Environment["INVMGR_TEST_HELPER"] = Path.Combine(AppContext.BaseDirectory, "OperatorIdentity.ps1");
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "$ErrorActionPreference='Stop'; . $env:INVMGR_TEST_HELPER; Write-Output 'SHOULD-NOT-RUN'" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeout.Token);
        Assert.NotEqual(0, process.ExitCode);
        Assert.DoesNotContain("SHOULD-NOT-RUN", await process.StandardOutput.ReadToEndAsync());
    }
    [Fact] public async Task PowerShellHelperVerifiesItsOwnRealChildToken()
    {
        var start = new ProcessStartInfo(PowerShell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["INVMGR_OPERATOR_SID"] = Sid;
        start.Environment["INVMGR_TEST_HELPER"] = Path.Combine(AppContext.BaseDirectory, "OperatorIdentity.ps1");
        var code = "$ErrorActionPreference='Stop'; . $env:INVMGR_TEST_HELPER; $p=Start-OperatorProcess \"$env:SystemRoot\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" @('-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 1'); [InventoryOperatorToken]::Sid($p.Id); $p.WaitForExit(); exit $p.ExitCode";
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", code }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(timeout.Token);
        Assert.True(process.ExitCode == 0, await error);
        Assert.Equal(Sid, (await output).Trim());
    }
}
