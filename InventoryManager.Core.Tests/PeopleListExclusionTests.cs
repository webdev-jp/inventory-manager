using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Tests;

public class PeopleListExclusionTests
{
    [Theory]
    [InlineData("MSOL_123")]
    [InlineData("prefix_msol_suffix")]
    [InlineData("computer$")]
    [InlineData("SVC-backup")]
    [InlineData("prefix-test-user")]
    [InlineData("n/a")]
    [InlineData("AzureAdAssoc")]
    [InlineData("AZUREADSSOACC")]
    [InlineData("Conference Room")]
    [InlineData("prefix-dve-user")]
    [InlineData("Front Desk")]
    [InlineData("Shared Mailbox")]
    [InlineData("contoso-user")]
    [InlineData("Technology")]
    [InlineData("Help Desk")]
    [InlineData("ID MACHINE")]
    [InlineData("idmachine")]
    [InlineData("IT Admin")]
    [InlineData("krbtgt")]
    [InlineData("ShareGate")]
    [InlineData("PROS Office")]
    [InlineData("Remote Access")]
    [InlineData("Residential")]
    [InlineData("Room7")]
    [InlineData("File Server")]
    [InlineData("Example South")]
    [InlineData("Example South Annex")]
    [InlineData("Doors")]
    [InlineData("Youth")]
    [InlineData("Apartment Treatment")]
    [InlineData("APARTMENTTREATMENT")]
    [InlineData("LegacyOrg Scan")]
    [InlineData("examplescan")]
    [InlineData("Example_Scan")]
    [InlineData("example-scan")]
    [InlineData("Guest")]
    [InlineData("prefix-GUEST-account")]
    public void InventoryIdentityMarkersHideThePersonWithoutRemovingTheirRecords(string marker)
    {
        var ad = new AdPersonInfo(marker, "Jane", "Doe", "Doe, Jane", true, "", "", "", "", "", "", null, null, null);
        Assert.False(PeopleView.IncludeInAdPeoplePull(ad));
        foreach (var field in new[] { "Username", "FirstName", "LastName" })
        {
            var row = new InventoryItem { Id = 1, Status = "Current", DeviceName = "No PC", Username = "jdoe", FirstName = "Jane", LastName = "Doe" };
            row[field] = marker;
            var person = Assert.Single(PeopleView.Build([row]));
            Assert.False(PeopleView.IsVisiblePerson(person));
            Assert.Same(row, Assert.Single(person.Records));
        }
    }

    [Fact]
    public void AdOnlyAndMatchedAdDisplayNamesAreChecked()
    {
        var ad = new AdPersonInfo("jdoe", "Jane", "Doe", "Test Account", true, "", "", "", "", "", "", "", null, null);
        Assert.False(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([], [ad]))));
        Assert.False(PeopleView.IncludeInAdPeoplePull(ad));
        Assert.False(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([
            new InventoryItem { Id = 1, Username = "jdoe", FirstName = "Jane", LastName = "Doe", DeviceName = "TT-1" }
        ], [ad]))));
    }

    [Fact]
    public void MarkersInDeviceOrPhoneFieldsDoNotHideAnOrdinaryPerson()
    {
        var row = new InventoryItem { Id = 1, Username = "jdoe", FirstName = "Jane", LastName = "Doe", DeviceName = "TEST-PC" };
        row["CellPhone"] = "N/A";
        row.Description = "MSOL svc- test $";
        Assert.True(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([row]))));
    }

    [Theory]
    [InlineData("xcontoso-user")]
    [InlineData("legit-user")]
    public void ContosoAndItArePrefixRulesOnly(string username)
    {
        var ad = new AdPersonInfo(username, "Jane", "Doe", "Doe, Jane", true, "", "", "", "", "", "", null, null, null);
        Assert.True(PeopleView.IncludeInAdPeoplePull(ad));
        var row = new InventoryItem { Id = 1, Username = username, FirstName = "Jane", LastName = "Doe" };
        Assert.True(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([row]))));
    }

    [Fact]
    public void IdMachineMatchesASplitNameAndExtraWhitespace()
    {
        var row = new InventoryItem { Id = 1, Username = "machineuser", FirstName = " ID  ", LastName = " MACHINE " };
        Assert.False(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([row]))));
    }

    [Fact]
    public void ScreenshotApartmentTreatmentIsExcludedFromAdPullAndPeopleInEitherNameOrder()
    {
        foreach (var (first, last) in new[] { ("Treatment", "Apartment"), ("Apartment", "Treatment") })
        {
            var ad = new AdPersonInfo("treatmentapp", first, last, $"{last}, {first}", true, "", "", "", "", "", "", null, null, null);
            Assert.False(PeopleView.IncludeInAdPeoplePull(ad));
            Assert.False(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([], [ad]))));
            var row = new InventoryItem { Id = 1, Username = "treatmentapp", FirstName = first, LastName = last, DeviceName = "No PC" };
            Assert.False(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([row]))));
        }
    }

    [Fact]
    public void ScreenshotAzureSsoInventoryRowWithNoUsernameIsExcluded()
    {
        var row = new InventoryItem { Id = 552, FirstName = "AZUREADSSOACC", LastName = "AZUREADSSOACC", DeviceName = "AZUREADSSOACC", Status = "Current" };
        Assert.False(PeopleView.IsVisiblePerson(Assert.Single(PeopleView.Build([row]))));
    }
}
