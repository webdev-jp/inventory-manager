using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InventoryManager.Core.Offboarding;

namespace InventoryManager.Core.Security;

public interface ISigningCertificateStore
{
    bool Contains(StoreName store, X509Certificate2 certificate);
    void AddToCurrentUser(StoreName store, X509Certificate2 certificate);
}

public static class SigningCertificateTrust
{
    public const string PublicCertificateSha256 = "593B5E2CD88314B8392722FB656B34CE563572EA2210EBA7A822B44FB8196EB5";

    public static byte[] GetPublicCertificateBytes()
    {
        using var stream = typeof(SigningCertificateTrust).Assembly.GetManifestResourceStream("InventoryManager.Core.Security.ExampleSigning.cer")
            ?? throw new InvalidOperationException("The bundled signing certificate is missing.");
        using var output = new MemoryStream(); stream.CopyTo(output); return output.ToArray();
    }

    public static void ValidatePublicCertificate(byte[] bytes)
    {
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(PublicCertificateSha256, StringComparison.Ordinal))
            throw new InvalidOperationException("The public signing certificate does not match the pinned SHA-256 fingerprint.");
        using var certificate = new X509Certificate2(bytes);
        if (certificate.HasPrivateKey || !OffboardingScriptSigning.AllowedSignerThumbprints.Contains(certificate.Thumbprint, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected signing certificate.");
        if (certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            throw new InvalidOperationException("The signing certificate is not currently valid. Install a renewed Inventory Manager release.");
        if (!certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.3")))
            throw new InvalidOperationException("The certificate is not intended for code signing.");
    }

    /// <summary>Install only this assembly's pinned PUBLIC certificate. Never trust a certificate
    /// taken from a script or network path. Script content/digest verification remains mandatory.</summary>
    public static int EnsureCurrentUserTrust(ISigningCertificateStore? store = null)
    {
        var bytes = GetPublicCertificateBytes(); ValidatePublicCertificate(bytes);
        using var certificate = new X509Certificate2(bytes);
        store ??= new WindowsSigningCertificateStore();
        int added = 0;
        foreach (var name in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            if (store.Contains(name, certificate)) continue;
            store.AddToCurrentUser(name, certificate);
            if (!store.Contains(name, certificate)) throw new InvalidOperationException($"Windows did not retain the certificate in {name}. Check certificate policy.");
            added++;
        }
        return added;
    }

    private sealed class WindowsSigningCertificateStore : ISigningCertificateStore
    {
        public bool Contains(StoreName name, X509Certificate2 certificate)
        {
            foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
            {
                using var store = new X509Store(name, location); store.Open(OpenFlags.ReadOnly);
                if (store.Certificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, false)
                    .Cast<X509Certificate2>().Any(c => c.RawData.AsSpan().SequenceEqual(certificate.RawData))) return true;
            }
            return false;
        }

        public void AddToCurrentUser(StoreName name, X509Certificate2 certificate)
        {
            using var store = new X509Store(name, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite); store.Add(certificate);
        }
    }
}
