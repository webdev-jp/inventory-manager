using System.Text.Json;
using InventoryManager.Core.Persistence;
namespace InventoryManager.Core.Accessories;

public sealed record AccessoryItem(string Id, int Revision, string Category, string AssetTag, string Model,
    string SerialNumber, string Username, string AssignedName, string UserSid, string Location, string Notes, bool Retired)
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? PreservedMetadata { get; init; }
}
public sealed record AccessoryChange(DateTime AtUtc, string Actor, AccessoryItem? Before, AccessoryItem After)
{
    public bool Deleted { get; init; }
}
public sealed class AccessoryData
{
    public int SchemaVersion { get; set; } = 1;
    public List<string> Categories { get; set; } = ["Tablets", "Personal Printers"];
    public List<AccessoryItem> Items { get; set; } = [];
    public List<AccessoryChange> History { get; set; } = [];
}

public sealed class AccessoryStore(string path)
{
    private readonly InventoryLock _lock = new(path + ".lock");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    public AccessoryData Load()
    {
        if (!File.Exists(path)) return new();
        var data = JsonSerializer.Deserialize<AccessoryData>(File.ReadAllText(path)) ?? throw new InvalidDataException("Accessories file is empty or invalid.");
        if (data.SchemaVersion != 1 || data.Categories is null || data.Items is null || data.History is null)
            throw new InvalidDataException("Unsupported accessories data. No changes were saved.");
        return data;
    }
    public void AddCategory(string name)
    {
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Enter a category name.");
        Mutate(data => { if (!data.Categories.Contains(name, StringComparer.OrdinalIgnoreCase)) data.Categories.Add(name); });
    }
    public void Save(AccessoryItem draft, string actor)
    {
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        draft = draft with { Category = draft.Category.Trim(), AssetTag = draft.AssetTag.Trim(), SerialNumber = draft.SerialNumber.Trim() };
        if (draft.AssetTag.Length == 0 || draft.Category.Length == 0) throw new ArgumentException("Category and asset tag are required. Give each item its own tag.");
        if (draft.Retired && draft.Username.Length > 0) throw new ArgumentException("Unassign the item before retiring it.");
        if (draft.Username.Length > 0 && string.IsNullOrWhiteSpace(draft.UserSid)) throw new ArgumentException("Select an assignee from Active Directory.");
        Mutate(data =>
        {
            var current = data.Items.FirstOrDefault(i => i.Id == draft.Id);
            if ((current?.Revision ?? 0) != draft.Revision) throw new InvalidOperationException("Another admin changed this item. Refresh and reopen it before saving.");
            if (data.Items.Any(i => i.Id != draft.Id && string.Equals(i.AssetTag, draft.AssetTag, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("This asset tag is already in use.");
            if (draft.SerialNumber.Length > 0 && data.Items.Any(i => i.Id != draft.Id && string.Equals(i.SerialNumber, draft.SerialNumber, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("This serial number is already recorded.");
            var saved = draft with { Revision = draft.Revision + 1, PreservedMetadata = current?.PreservedMetadata ?? draft.PreservedMetadata };
            if (!data.Categories.Contains(saved.Category, StringComparer.OrdinalIgnoreCase)) data.Categories.Add(saved.Category);
            if (current is not null) data.Items.Remove(current);
            data.Items.Add(saved);
            data.History.Add(new(DateTime.UtcNow, actor, current, saved));
        });
    }
    public void Delete(AccessoryItem item, string actor)
    {
        Mutate(data =>
        {
            var current = data.Items.FirstOrDefault(i => i.Id == item.Id);
            if (current is null || current.Revision != item.Revision)
                throw new InvalidOperationException("Another admin changed or deleted this item. Refresh before deleting.");
            data.Items.Remove(current);
            data.History.Add(new(DateTime.UtcNow, actor, current, current) { Deleted = true });
        });
    }
    private void Mutate(Action<AccessoryData> action)
    {
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var handle = _lock.Acquire() ?? throw new IOException("Accessories are being saved by another session. Try again shortly.");
        string? temporary = null;
        try
        {
            var data = Load(); action(data);
            temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, JsonSerializer.Serialize(data, Options));
            File.Move(temporary, path, true);
        }
        finally
        {
            if (temporary is not null && File.Exists(temporary)) File.Delete(temporary);
            _lock.Release(handle);
        }
    }
    public static string ExportCsv(IEnumerable<AccessoryItem> items)
    {
        static string Cell(string value)
        {
            if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+') || value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@') || value.StartsWith('\t') || value.StartsWith('\r')) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return "Category,Asset Tag,Model,Serial Number,Status,Assigned To,Username,Location,Notes\r\n" +
            string.Join("\r\n", items.Select(i => string.Join(",", new[] { i.Category, i.AssetTag, i.Model, i.SerialNumber,
                i.Retired ? "Retired" : i.Username.Length > 0 ? "Assigned" : "Available", i.AssignedName, i.Username, i.Location, i.Notes }.Select(Cell))));
    }
}
