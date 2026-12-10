using System.Security.Principal;
using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tests;

public class AdAttributeTests
{
    [Fact]
    public void MultipleValuesAndEmptyAttributesHaveClearDisplay()
    {
        var groups = new AdAttributeInfo("memberOf", ["CN=Team A,DC=x", "CN=Team B,DC=x"]);
        Assert.True(groups.IsSet); Assert.Contains("CN=Team A", groups.DisplayValue); Assert.Contains("CN=Team B", groups.DisplayValue);
        var blank = new AdAttributeInfo("extensionAttribute1", []);
        Assert.False(blank.IsSet); Assert.Contains("not readable", blank.DisplayValue);
    }

    [Theory]
    [InlineData("unicodePwd")]
    [InlineData("USERPASSWORD")]
    [InlineData("msDS-ManagedPassword")]
    [InlineData("msLAPS-Password")]
    [InlineData("supplementalCredentials")]
    public void CredentialAttributesDoNotExposeValues(string name)
    {
        var value = AdAttributeFormatter.Format(name, "not-for-display");
        Assert.DoesNotContain("not-for-display", value); Assert.Contains("not displayed", value);
    }

    [Fact]
    public void FiletimeShowsRawValueAndUtcDate()
    {
        var time = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
        var value = AdAttributeFormatter.Format("pwdLastSet", time);
        Assert.Contains(time.ToString(), value); Assert.Contains("2026-10-20 12:00:00 UTC", value);
        Assert.Contains("never expires", AdAttributeFormatter.Format("accountExpires", long.MaxValue));
        Assert.Contains("never expires", AdAttributeFormatter.Format("accountExpires", 0L));
    }

    [Fact]
    public void BinaryGuidSidAndLargeValuesAreReadable()
    {
        var guid = Guid.NewGuid(); Assert.Equal(guid.ToString(), AdAttributeFormatter.Format("objectGUID", guid.ToByteArray()));
        var sid = new SecurityIdentifier("S-1-5-21-1-2-3-1100"); var bytes = new byte[sid.BinaryLength]; sid.GetBinaryForm(bytes, 0);
        Assert.Equal(sid.Value, AdAttributeFormatter.Format("objectSid", bytes));
        Assert.Contains("400 bytes; first 256 shown", AdAttributeFormatter.Format("thumbnailPhoto", new byte[400]));
    }

    [Fact]
    public void OrdinaryNumbersAreNotConvertedIntoDates()
    {
        Assert.Equal("512", AdAttributeFormatter.Format("userAccountControl", 512));
        Assert.Equal("Alice", AdAttributeFormatter.Format("givenName", "Alice"));
    }
}
