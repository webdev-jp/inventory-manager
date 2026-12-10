using InventoryManager.Core.Models;
using InventoryManager.Core.RemoteSupport;

namespace InventoryManager.Core.Tests;

public sealed class SplashtopDevicesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "splashtop-tests-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_folder, "splashtop-devices.json");
    private static InventoryItem Device(int id = 1) { var device = new InventoryItem { Id = id, DeviceName = "LAB-DEVICE-" + id, Status = "Current" }; device["SerialNumber"] = "Serial" + id; return device; }

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff")]
    [InlineData("AA-BB-CC-DD-EE-FF")]
    [InlineData("AABBCCDDEEFF")]
    public void UriUsesOnlyValidatedTargetAndEscapesAccount(string mac)
    {
        var uri = SplashtopDevices.ConnectionUri("help+it@example.org", mac);
        Assert.Equal("st-business", uri.Scheme); Assert.Equal("com.splashtop.business", uri.Host);
        Assert.Equal("?account=help%2Bit%40example.org&mac=AABBCCDDEEFF", uri.Query);
    }

    [Theory]
    [InlineData("https://example.org")]
    [InlineData("AABBCCDDEEFF&mac=BAD")]
    [InlineData("000000000000")]
    [InlineData("FFFFFFFFFFFF")]
    public void InvalidMacCannotLaunchOrSave(string mac) => Assert.Throws<ArgumentException>(() => SplashtopDevices.NormalizeMac(mac));

    [Fact]
    public void SeparateAdminsSaveDifferentDevicesWithoutOverwriting()
    {
        var first = new SplashtopDevices(FilePath); var second = new SplashtopDevices(FilePath);
        first.Save(Device(), "AABBCCDDEEFF"); second.Save(Device(2), "112233445566");
        Assert.Equal("AABBCCDDEEFF", second.Find(Device())); Assert.Equal("112233445566", first.Find(Device(2)));
    }

    [Fact]
    public void ReplacedOrRenamedComputerDoesNotReuseOldTarget()
    {
        var store = new SplashtopDevices(FilePath); var device = Device(); store.Save(device, "AABBCCDDEEFF");
        device["SerialNumber"] = "replacement"; Assert.Null(store.Find(device));
        device["SerialNumber"] = "Serial1"; device.DeviceName = "OTHER"; Assert.Null(store.Find(device));
    }

    [Fact]
    public void DamagedMappingIsPreservedInsteadOfOverwritten()
    {
        Directory.CreateDirectory(_folder); File.WriteAllText(FilePath, "broken-json");
        Assert.Throws<System.Text.Json.JsonException>(() => new SplashtopDevices(FilePath).Save(Device(), "AABBCCDDEEFF"));
        Assert.Equal("broken-json", File.ReadAllText(FilePath));
    }

    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }
}
