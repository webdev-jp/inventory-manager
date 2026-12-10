using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class ScriptSignatureVerifierTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sigtest_{Guid.NewGuid():N}");

    public ScriptSignatureVerifierTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static string RealScriptPath(string name = "Offboarding2026.ps1")
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException($"{name} not found above the test output folder.");
    }

    [Fact]
    public void MissingFile_IsNotFound()
    {
        var result = ScriptSignatureVerifier.Verify(Path.Combine(_dir, "nope.ps1"), OffboardingScriptSigning.AllowedSignerThumbprints);
        Assert.Equal(ScriptSignatureStatus.NotFound, result.Status);
    }

    [Fact]
    public void UnsignedScript_IsNotSigned_AndNeverValid()
    {
        var path = Path.Combine(_dir, "unsigned.ps1");
        File.WriteAllText(path, "Write-Host 'hello'\r\n");

        var result = ScriptSignatureVerifier.Verify(path, OffboardingScriptSigning.AllowedSignerThumbprints);

        Assert.Equal(ScriptSignatureStatus.NotSigned, result.Status);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void ExportedOffboardingScript_IsUnsigned()
    {
        // Deployment scripts require signing with the operator’s own certificate.
        var signer = ScriptSignatureVerifier.TryGetSignerThumbprint(RealScriptPath());

        Assert.Null(signer);
    }

    [Fact]
    public void ShippedScript_ModifiedBeforeSigning_IsRefused()
    {
        var tampered = Path.Combine(_dir, "tampered.ps1");
        File.WriteAllText(tampered, File.ReadAllText(RealScriptPath()).Replace("Write-GuiLog", "Write-GuiLoG", StringComparison.Ordinal));

        var result = ScriptSignatureVerifier.Verify(tampered, OffboardingScriptSigning.AllowedSignerThumbprints);

        Assert.False(result.IsValid);
        Assert.Equal(ScriptSignatureStatus.NotSigned, result.Status);
    }

    [Fact]
    public void ShippedScript_SignerNotOnAllowList_IsRefused()
    {
        var result = ScriptSignatureVerifier.Verify(RealScriptPath(), ["0000000000000000000000000000000000000000"]);

        Assert.False(result.IsValid);
    }

    // The User Access Viewer ("View User's Access...") ships beside the offboarding script under
    // the same pinned-signature rule - re-signing it with another cert must fail here.
    [Fact]
    public void ExportedUserAccessViewer_IsUnsigned()
    {
        var signer = ScriptSignatureVerifier.TryGetSignerThumbprint(RealScriptPath("UserAccessViewer-GUI.ps1"));

        Assert.Null(signer);
    }

    [Fact]
    public void ShippedUserAccessViewer_ModifiedBeforeSigning_IsRefused()
    {
        var tampered = Path.Combine(_dir, "viewer-tampered.ps1");
        File.WriteAllText(tampered, File.ReadAllText(RealScriptPath("UserAccessViewer-GUI.ps1")).Replace("Write-Log", "Write-LoG", StringComparison.Ordinal));

        var result = ScriptSignatureVerifier.Verify(tampered, OffboardingScriptSigning.AllowedSignerThumbprints);

        Assert.False(result.IsValid);
        Assert.Equal(ScriptSignatureStatus.NotSigned, result.Status);
    }
}
