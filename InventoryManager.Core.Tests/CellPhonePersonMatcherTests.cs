using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.CellPhones;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Tests;

public class CellPhonePersonMatcherTests
{
    private static InventoryItem Row(int id, string device, string user, string first, string last, string status = "Current", string cell = "", string model = "")
    {
        var item = new InventoryItem { Id = id, DeviceName = device, Username = user, FirstName = first, LastName = last, Status = status };
        item["CellPhone"] = cell;
        item["DeviceModel"] = model;
        return item;
    }

    private static AdPersonInfo Ad(string sam, string first, string last) =>
        new(sam, first, last, $"{last}, {first}", true, "", "", "", "", $"CN={sam},OU=Staff,DC=x,DC=local", "", null, null, null);

    private static CellPhoneCsvRow Csv(string name, string number = "202-555-0100", string model = "iPhone 15") => new(name, number, model);

    [Fact]
    public void MatchesAPersonByName_EvenWhenTheyHaveNoCurrentDevice()
    {
        var items = new List<InventoryItem> { Row(1, "No PC", "nora", "Nora", "Dev"), Row(2, "OLD-1", "oldie", "Old", "Timer", status: "DisabledDevices") };
        var people = PeopleView.Build(items, [Ad("nora", "Nora", "Dev"), Ad("oldie", "Old", "Timer"), Ad("rae", "Rae", "Intern")]);

        var result = CellPhonePersonMatcher.Match([Csv("NORA DEV"), Csv("OLD TIMER"), Csv("RAE INTERN")], people);

        Assert.Equal(3, result.Matched.Count);
        Assert.Equal(CellPhoneTargetKind.ExistingNoDeviceRecord, result.Matched.Single(m => m.Person.Username == "nora").TargetKind);
        Assert.Equal(CellPhoneTargetKind.NewNoDeviceRecord, result.Matched.Single(m => m.Person.Username == "oldie").TargetKind);   // only a disabled device
        Assert.Equal(CellPhoneTargetKind.NewNoDeviceRecord, result.Matched.Single(m => m.Person.Username == "rae").TargetKind);     // AD only
    }

    [Theory]
    [InlineData("JORDAN SANTOS")]
    [InlineData("jordan santos")]
    [InlineData("Santos, Jordan")]
    public void NameFormats_AreAllUnderstood(string csvName)
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "jr", "Jordan", "Santos")]);

        var match = Assert.Single(CellPhonePersonMatcher.Match([Csv(csvName)], people).Matched);

        Assert.Equal("jr", match.Person.Username);
    }

    [Fact]
    public void MultiWordNames_AreMatchedAtTheRightSplit()
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "mgd", "Elena De Luna", "Romero")]);

        Assert.Single(CellPhonePersonMatcher.Match([Csv("ELENA DE LUNA ROMERO")], people).Matched);
    }

    [Fact]
    public void TwoPeopleWithTheSaRequesterme_AreAmbiguous_AndNobodyIsInventedForAnUnknownName()
    {
        var people = PeopleView.Build([Row(1, "DEV-1", "jsmith", "John", "Smith"), Row(2, "DEV-2", "jsmith2", "John", "Smith")]);

        var result = CellPhonePersonMatcher.Match([Csv("JOHN SMITH"), Csv("FRONT DESK PHONE")], people);

        Assert.Single(result.Ambiguous);
        Assert.Equal(2, result.Ambiguous[0].Candidates.Count);
        Assert.Single(result.Unmatched);
        Assert.Empty(result.Matched);
    }

    [Fact]
    public void ThePhoneGoesOnTheDeviceThatAlreadyHasAnumber_ElseTheCurrentDevice_NeverADisabledOne()
    {
        var items = new List<InventoryItem>
        {
            Row(1, "LAPTOP-A", "jsmith", "John", "Smith"),
            Row(2, "LAPTOP-B", "jsmith", "John", "Smith", cell: "202-555-0001"),
            Row(3, "OLD-C", "jsmith", "John", "Smith", status: "DisabledDevices", cell: "202-555-9999"),
        };
        var people = PeopleView.Build(items);

        var match = Assert.Single(CellPhonePersonMatcher.Match([Csv("JOHN SMITH", "202-555-0100")], people).Matched);

        Assert.Equal(CellPhoneTargetKind.CurrentDevice, match.TargetKind);
        Assert.Equal("LAPTOP-B", match.TargetRow!.DeviceName);
        Assert.True(match.OverwritesDifferentNumber);
    }

    [Fact]
    public void SameNumberInADifferentFormat_IsNoChange()
    {
        var items = new List<InventoryItem> { Row(1, "DEV-1", "jsmith", "John", "Smith", cell: "(202) 555-0100", model: "iPhone 15") };
        var people = PeopleView.Build(items);

        var match = Assert.Single(CellPhonePersonMatcher.Match([Csv("JOHN SMITH", "+1 202-555-0100", "iPhone 15")], people).Matched);

        Assert.True(match.IsNoChange);
        Assert.False(match.OverwritesDifferentNumber);
    }

    [Fact]
    public void Apply_WritesTheNumber_KeepsTheModelWhenTheCsvHasNone_AndCreatesANoDeviceRecordWhenNeeded()
    {
        var items = new List<InventoryItem> { Row(1, "DEV-1", "jsmith", "John", "Smith", cell: "202-555-0001", model: "Old Model") };
        var people = PeopleView.Build(items, [Ad("jsmith", "John", "Smith"), Ad("rae", "Rae", "Intern")]);
        var result = CellPhonePersonMatcher.Match([Csv("JOHN SMITH", "202-555-0100", ""), Csv("RAE INTERN", "202-555-0200", "Galaxy S24")], people);

        foreach (var m in result.Matched) { CellPhonePersonMatcher.Apply(m, items); }

        Assert.Equal("202-555-0100", items[0]["CellPhone"]);
        Assert.Equal("Old Model", items[0]["DeviceModel"]);            // CSV had no model - not blanked
        var created = items.Single(i => i.Username == "rae");
        Assert.Equal("No PC", created.DeviceName);
        Assert.Equal("Current", created.Status);
        Assert.Equal(("Rae", "Intern", "202-555-0200", "Galaxy S24"), (created.FirstName, created.LastName, created["CellPhone"], created["DeviceModel"]));
        Assert.Equal(2, items.Count(i => true) - 0);                   // only the one new record
    }

    [Fact]
    public void Apply_TwoCsvLinesForOnePersonWithNoRecord_MakeOnlyOneNoDeviceRecord()
    {
        var items = new List<InventoryItem>();
        var people = PeopleView.Build(items, [Ad("rae", "Rae", "Intern")]);
        var result = CellPhonePersonMatcher.Match([Csv("RAE INTERN", "202-555-0200"), Csv("RAE INTERN", "202-555-0300")], people);

        foreach (var m in result.Matched) { CellPhonePersonMatcher.Apply(m, items); }

        var only = Assert.Single(items);
        Assert.Equal("202-555-0300", only["CellPhone"]);
    }
}
