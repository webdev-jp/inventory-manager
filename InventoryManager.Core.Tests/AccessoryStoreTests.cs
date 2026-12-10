using InventoryManager.Core.Accessories;
namespace InventoryManager.Core.Tests;
public sealed class AccessoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "accessory-tests-" + Guid.NewGuid().ToString("N"));
    private readonly AccessoryStore _store;
    public AccessoryStoreTests() { Directory.CreateDirectory(_dir); _store = new(Path.Combine(_dir, "accessories.json")); }
    public void Dispose() => Directory.Delete(_dir, true);
    private static AccessoryItem Item(string tag) => new(Guid.NewGuid().ToString("N"), 0, "Tablets", tag, "Model", "", "", "", "", "Office", "", false);
    [Fact] public void AssignmentAndUnassignmentPreserveHistoryAndOtherItems()
    {
        var a = Item("TABLET-01"); var b = Item("TABLET-02");
        _store.Save(a, "admin"); _store.Save(b, "admin");
        var loaded = _store.Load().Items.Single(i => i.Id == a.Id);
        _store.Save(loaded with { Username = "user", AssignedName = "Last, First", UserSid = "S-1-5-21-1" }, "admin");
        loaded = _store.Load().Items.Single(i => i.Id == a.Id);
        _store.Save(loaded with { Username = "", AssignedName = "", UserSid = "" }, "admin");
        var data = _store.Load();
        Assert.Equal(2, data.Items.Count); Assert.Equal(4, data.History.Count);
        Assert.Equal("user", data.History.Last().Before!.Username);
        Assert.All(data.Items, i => Assert.Empty(i.Username));
    }
    [Fact] public void StaleEditCannotOverwriteAnotherAdminsAssignment()
    {
        var a = Item("T1"); _store.Save(a, "one"); var stale = _store.Load().Items.Single();
        new AccessoryStore(Path.Combine(_dir, "accessories.json")).Save(stale with { Username = "user", UserSid = "SID", AssignedName = "User" }, "two");
        Assert.Throws<InvalidOperationException>(() => _store.Save(stale with { Notes = "Stale edit" }, "one"));
        Assert.Equal("user", _store.Load().Items.Single().Username);
    }
    [Fact] public void DuplicateTagsAndSerialNumbersAreRejectedAcrossCategories()
    {
        _store.Save(Item("T1") with { SerialNumber = "SERIAL" }, "admin");
        Assert.Throws<InvalidOperationException>(() => _store.Save(Item("t1") with { Category = "Printers" }, "admin"));
        Assert.Throws<InvalidOperationException>(() => _store.Save(Item("P1") with { SerialNumber = "serial", Category = "Printers" }, "admin"));
    }
    [Fact] public void InvalidAssignmentsAndRetirementAreRejected()
    {
        Assert.Throws<ArgumentException>(() => _store.Save(Item("T1") with { Username = "user" }, "admin"));
        Assert.Throws<ArgumentException>(() => _store.Save(Item("T1") with { Username = "user", UserSid = "SID", Retired = true }, "admin"));
    }
    [Fact] public void EmptyCategoriesPersistAndCorruptFilesAreNotOverwritten()
    {
        _store.AddCategory("Monitors"); Assert.Contains("Monitors", _store.Load().Categories);
        File.WriteAllText(Path.Combine(_dir, "accessories.json"), "bad json");
        Assert.ThrowsAny<Exception>(() => _store.Save(Item("T1"), "admin"));
        Assert.Equal("bad json", File.ReadAllText(Path.Combine(_dir, "accessories.json")));
    }
    [Fact] public void ExportQuotesAndNeutralizesSpreadsheetFormulas()
    {
        var csv = AccessoryStore.ExportCsv([Item("T1") with { Notes = "=HYPERLINK(\"example\")", AssignedName = "Last, First" }]);
        Assert.Contains("\"Last, First\"", csv); Assert.Contains("\"'=HYPERLINK(\"\"example\"\")\"", csv);
    }
}
