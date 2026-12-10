using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public static partial class HappyFoxTicketApi
{
    public static async Task<HappyFoxClosureFields> ReadClosureFieldsAsync(HappyFoxApiCredentials credentials, string reference)
    {
        var number = HappyFoxTicketImport.Normalize(reference);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ticket = await ReadPropertiesTicketAsync(Client, credentials, TicketPropertiesRoute(number), number, timeout.Token);
        if (ticket.RootElement.TryGetProperty("status", out var status) &&
            Text(status, "name").Equals("Closed", StringComparison.OrdinalIgnoreCase)) return new([], "", false);
        if (!ticket.RootElement.TryGetProperty("category", out var category) || Id(category) <= 0)
            throw new InvalidDataException("HappyFox did not return a ticket category.");
        var fields = await ReadTicketFieldsAsync(credentials, Id(category), timeout.Token);
        return ClosureFields(ticket.RootElement, fields);
    }

    internal static HappyFoxClosureFields ClosureFields(JsonElement ticket, IReadOnlyList<HappyFoxTicketField> fields)
    {
        if (!ticket.TryGetProperty("custom_fields", out var current) || current.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("HappyFox did not return the ticket's custom fields.");

        var values = new Dictionary<int, JsonElement>();
        foreach (var row in current.EnumerateArray())
        {
            var field = fields.FirstOrDefault(field => field.Id == Id(row));
            if (field is null) continue;
            var key = field.Type is "choice" or "multiple_choice" ? "value_id" : "value";
            if (row.TryGetProperty(key, out var value) && HasFieldValue(value))
                values[field.Id] = value;
        }
        var closureFields = fields.Select(field => field with { Required = field.RequiredOnClose }).ToArray();
        var visible = HappyFoxFieldVisibility.Active(closureFields, id => FieldChoices(values.GetValueOrDefault(id)));
        return new(closureFields, JsonSerializer.Serialize(values),
            visible.Any(field => field.Required && !values.ContainsKey(field.Id)));
    }

    private static bool HasFieldValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Number => true,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        _ => false
    };

    private static IEnumerable<int> FieldChoices(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => [Number(value)],
        JsonValueKind.Array => value.EnumerateArray().Select(Number),
        _ => []
    };

    private static void AddCustomFields(Dictionary<string, object?> payload, string fieldsJson)
    {
        if (string.IsNullOrEmpty(fieldsJson)) return;
        var fields = JsonSerializer.Deserialize<Dictionary<int, JsonElement>>(fieldsJson)
            ?? throw new InvalidDataException("HappyFox custom fields are unreadable.");
        foreach (var (id, value) in fields)
        {
            if (id <= 0 || value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Array))
                throw new InvalidDataException("A HappyFox custom field has an invalid value.");
            payload[$"t-cf-{id}"] = value;
        }
    }
}
