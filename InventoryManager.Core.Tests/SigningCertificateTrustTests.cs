using System.Security.Cryptography.X509Certificates;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class SigningCertificateTrustTests
{
    private sealed class Store : ISigningCertificateStore
    {
        public readonly HashSet<StoreName> Trusted = [];
        public readonly List<StoreName> Added = [];
        public bool DenyPublisher;
        public bool Contains(StoreName name, X509Certificate2 certificate) => Trusted.Contains(name);
        public void AddToCurrentUser(StoreName name, X509Certificate2 certificate)
        {
            Assert.False(certificate.HasPrivateKey);
            Assert.Equal("6D786FF0381BD59A3969E028C0910F0BB49D50F9", certificate.Thumbprint);
            if (name == StoreName.TrustedPublisher && DenyPublisher) throw new UnauthorizedAccessException("Blocked by policy");
            Added.Add(name); Trusted.Add(name);
        }
    }

    [Fact]
    public void MissingTrustInstallsBothStoresAndIsIdempotent()
    {
        var store = new Store();
        Assert.Equal(2, SigningCertificateTrust.EnsureCurrentUserTrust(store));
        Assert.Equal(new[] { StoreName.Root, StoreName.TrustedPublisher }, store.Added);
        Assert.Equal(0, SigningCertificateTrust.EnsureCurrentUserTrust(store)); Assert.Equal(2, store.Added.Count);
    }

    [Fact]
    public void ExistingMachineOrUserTrustDoesNotGetRewritten()
    {
        var store = new Store(); store.Trusted.Add(StoreName.Root);
        Assert.Equal(1, SigningCertificateTrust.EnsureCurrentUserTrust(store));
        Assert.Equal(StoreName.TrustedPublisher, Assert.Single(store.Added));
    }

    [Fact]
    public void PolicyFailureIsReportedAndMissingStoreCanBeRetried()
    {
        var store = new Store { DenyPublisher = true };
        Assert.Throws<UnauthorizedAccessException>(() => SigningCertificateTrust.EnsureCurrentUserTrust(store));
        Assert.Contains(StoreName.Root, store.Trusted); Assert.DoesNotContain(StoreName.TrustedPublisher, store.Trusted);
        store.DenyPublisher = false; Assert.Equal(1, SigningCertificateTrust.EnsureCurrentUserTrust(store));
    }

    [Fact]
    public void BundledCertificateIsPublicAndPinnedAndTamperingIsRejected()
    {
        var bytes = SigningCertificateTrust.GetPublicCertificateBytes(); SigningCertificateTrust.ValidatePublicCertificate(bytes);
        using var certificate = new X509Certificate2(bytes); Assert.False(certificate.HasPrivateKey);
        bytes[^1] ^= 1;
        Assert.Throws<InvalidOperationException>(() => SigningCertificateTrust.ValidatePublicCertificate(bytes));
    }
}
