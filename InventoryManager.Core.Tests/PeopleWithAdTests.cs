using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Tests;

public class PeopleWithAdTests
{
    private static InventoryItem Row(int id, string device, string user = "", string first = "", string last = "", string status = "Current", string domain = "CONTOSO")
    {
        var item = new InventoryItem { Id = id, DeviceName = device, Username = user, FirstName = first, LastName = last, Status = status };
        item["Domain"] = domain;
        return item;
    }

    private static AdPersonInfo Ad(string sam, string first, string last, bool enabled = true, string title = "", string dept = "", string dn = "", string desc = "") =>
        new(sam, first, last, $"{last}, {first}", enabled, title, dept, "", desc,
            dn.Length > 0 ? dn : $"CN={last}\\, {first},OU=Staff,OU=Domain Users,DC=contoso,DC=local",
            $"{sam}@example.org", null, new DateTime(2026, 1, 5), new DateTime(2026, 10, 1));

    [Fact]
    public void AdUserWithNoInventoryRecord_IsListed_AsNoInventoryRecord()
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "jsmith", "John", "Smith")], [Ad("jsmith", "John", "Smith"), Ad("kintern", "Rae", "Intern")]);

        var rae = people.Single(p => p.Username == "kintern");
        Assert.Equal(PersonSource.AdOnly, rae.Source);
        Assert.Equal(PeopleView.CategoryNoRecord, rae.Category);
        Assert.False(rae.HasNoDevice);
        Assert.Contains("Not in the inventory at all", rae.Reason);
        var john = people.Single(p => p.Username == "jsmith");
        Assert.Equal(PersonSource.InventoryAndAd, john.Source);
        Assert.Equal(PeopleView.CategoryHasDevice, john.Category);
        Assert.Equal("", john.Reason);
    }

    [Fact]
    public void InternClues_InTitleDepartmentDescriptionOrOu_AreSurfacedInTheReason()
    {
        var byTitle = PeopleView.Build([], [Ad("a", "A", "One", title: "Summer Intern")]).Single();
        var byOu = PeopleView.Build([], [Ad("b", "B", "Two", dn: "CN=Two\\, B,OU=Interns,OU=Domain Users,DC=x,DC=local")]).Single();
        var plain = PeopleView.Build([], [Ad("c", "C", "Three", title: "Counselor")]).Single();

        Assert.Contains("intern", byTitle.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Intern", byOu.Reason);
        Assert.DoesNotContain("Looks like", plain.Reason);
    }

    [Fact]
    public void NonPersonClues_AreFlagged()
    {
        var svc = PeopleView.Build([], [Ad("svc-backup", "Backup", "Service", desc: "Service account for backups")]).Single();

        Assert.Contains("Might not be a person", svc.Reason);
    }

    [Fact]
    public void AdDisabled_UsesTheLiveAdValue_AndIsRed_EvenWithoutTheInventoryFlag()
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "jsmith", "John", "Smith")], [Ad("jsmith", "John", "Smith", enabled: false)]);

        Assert.True(Assert.Single(people).IsAdDisabled);
    }

    [Fact]
    public void AdEnabled_OverridesAStaleInventoryDisabledFlag_WhenAdIsLoaded()
    {
        var stale = Row(1, "DEV-1", "jsmith", "John", "Smith");
        stale.ADFlagReason = "AD account disabled";

        var people = PeopleView.Build([stale], [Ad("jsmith", "John", "Smith", enabled: true)]);

        Assert.False(Assert.Single(people).IsAdDisabled);
    }

    [Fact]
    public void InventoryPersonNotInAd_IsMarked_OnlyWhenAdWasLoaded()
    {
        var withAd = PeopleView.Build([Row(1, "DEV-1", "ghost", "Gil", "Host")], []);
        var withoutAd = PeopleView.Build([Row(1, "DEV-1", "ghost", "Gil", "Host")]);

        Assert.Equal(PersonSource.InventoryNotInAd, Assert.Single(withAd).Source);
        Assert.Equal(PersonSource.InventoryOnly, Assert.Single(withoutAd).Source);
    }

    [Fact]
    public void NameOnlyInventoryRow_IsMatchedToTheAdUserWithTheSaRequesterme()
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "", "John", "Smith")], [Ad("jsmith", "John", "Smith")]);

        var p = Assert.Single(people);
        Assert.Equal("jsmith", p.Username);
        Assert.Equal(PersonSource.InventoryAndAd, p.Source);
    }

    [Fact]
    public void Reasons_DistinguishNoDevice_DevicesNotActive_AndNoRecord()
    {
        var items = new[]
        {
            Row(1, "No PC", "nodev", "No", "Dev"),
            Row(2, "OLD-1", "oldie", "Old", "Timer", status: "DisabledDevices"),
        };

        var people = PeopleView.Build(items, [Ad("nodev", "No", "Dev"), Ad("oldie", "Old", "Timer"), Ad("newbie", "New", "Bie")]);

        Assert.Equal(PeopleView.CategoryNoDevice, people.Single(p => p.Username == "nodev").Category);
        var old = people.Single(p => p.Username == "oldie");
        Assert.Equal(PeopleView.CategoryDevicesNotActive, old.Category);
        Assert.Contains("Disabled Devices", old.Reason);
        Assert.Equal(PeopleView.CategoryNoRecord, people.Single(p => p.Username == "newbie").Category);
    }

    [Fact]
    public void OffDomainDevices_AreFlagged_OnThePersonAndTheirDevice()
    {
        var people = PeopleView.Build([Row(1, "HOME-PC", "jsmith", "John", "Smith", domain: "Off-Domain")]);

        var p = Assert.Single(people);
        Assert.True(p.IsOffDomain);
        Assert.True(p.Devices[0].IsOffDomain);
    }

    [Fact]
    public void OuPath_IsReadableTopDown_AndHandlesEscapedCommas()
    {
        var ad = Ad("jsmith", "John", "Smith", dn: "CN=Smith\\, John,OU=Interns,OU=Domain Users,DC=contoso,DC=local");

        Assert.Equal("Domain Users \\ Interns", ad.OuPath);
    }
}

public class PeopleServiceAccountTests
{
    private static AdPersonInfo Ad(string sam, string ou) =>
        new(sam, sam, "", sam, true, "", "", "", "", $"CN={sam},{ou},OU=Domain Users,DC=x,DC=local", "", null, null, null);

    [Fact]
    public void SystemAppsAccounts_WithNoInventoryRecord_AreLeftOffThePeopleList()
    {
        var people = PeopleView.Build([], [Ad("ipad1", "OU=System Apps"), Ad("adsync", "OU=IT,OU=System Apps"), Ad("realperson", "OU=Example North")]);

        Assert.Equal(["realperson"], people.Select(p => p.Username));
    }

    [Fact]
    public void ASystemAppsAccount_ThatHasAnInventoryRecord_IsStillListed()
    {
        var item = new InventoryManager.Core.Models.InventoryItem { Id = 1, DeviceName = "LOBBY-IPAD", Username = "ipad1", Status = "Current" };

        var people = PeopleView.Build([item], [Ad("ipad1", "OU=System Apps")]);

        Assert.Equal("ipad1", Assert.Single(people).Username);
    }
}

public class PeopleCurrentOrOffDomainTests
{
    private static InventoryManager.Core.Models.InventoryItem Row(int id, string device, string user, string status, string domain = "CONTOSO")
    {
        var item = new InventoryManager.Core.Models.InventoryItem { Id = id, DeviceName = device, Username = user, FirstName = user, LastName = "X", Status = status };
        item["Domain"] = domain;
        return item;
    }

    [Fact]
    public void OnlyPeopleWithACurrentOrOffDomainRecord_AreIncluded()
    {
        var items = new[]
        {
            Row(1, "DEV-1", "current", "Current"),
            Row(2, "No PC", "nodevice", "Current"),
            Row(3, "HOME-1", "offdomain", "Current", "Off-Domain"),
            Row(4, "OLD-1", "disabledonly", "DisabledDevices"),
            Row(5, "SRV-1", "servercontact", "Servers"),
            Row(6, "SRV-2", "offdomainserver", "Servers", "Off-Domain"),
        };

        var included = PeopleView.Build(items).Where(PeopleView.IsInCurrentOrOffDomain).Select(p => p.Username).OrderBy(x => x).ToList();

        Assert.Equal(["current", "nodevice", "offdomain"], included);
    }

    [Fact]
    public void AdOnlyPeople_AreNotIncluded()
    {
        var ad = new AdPersonInfo("rae", "Rae", "Intern", "Intern, Rae", true, "", "", "", "", "CN=Rae,OU=Staff,DC=x,DC=local", "", null, null, null);

        Assert.DoesNotContain(PeopleView.Build([], [ad]), PeopleView.IsInCurrentOrOffDomain);
    }
}
