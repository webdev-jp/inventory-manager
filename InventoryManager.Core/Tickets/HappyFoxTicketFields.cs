using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public sealed record HappyFoxFieldChoice(int Id, string Name);
public sealed record HappyFoxTicketField(int Id, string Name, string Type, bool Required, int? DependsOnChoice,
    IReadOnlyDictionary<int, int> CategoryOrders, IReadOnlyList<HappyFoxFieldChoice> Choices,
    bool RequiredOnClose = false, IReadOnlyList<int>? DependsOnChoices = null);

public sealed record HappyFoxClosureFields(IReadOnlyList<HappyFoxTicketField> Fields, string ValuesJson, bool HasMissingFields);

public static partial class HappyFoxTicketApi
{
    public static async Task<IReadOnlyList<HappyFoxTicketField>> ReadTicketFieldsAsync(
        HappyFoxApiCredentials credentials, int category, CancellationToken token = default)
    {
        using var json = await ReadChoicesAsync(Client, credentials, "ticket_custom_fields/", token);
        return ParseTicketFields(json.RootElement, category);
    }

    internal static IReadOnlyList<HappyFoxTicketField> ParseTicketFields(JsonElement json, int category) =>
        FieldsForCategory(ParseTicketFields(json), category);

    internal static IReadOnlyList<HappyFoxTicketField> FieldsForCategory(IEnumerable<HappyFoxTicketField> fields, int category) =>
        fields.Where(field => field.CategoryOrders.ContainsKey(category)).OrderBy(field => field.CategoryOrders[category]).ToArray();

    private static IReadOnlyList<HappyFoxTicketField> ParseTicketFields(JsonElement json) =>
        json.EnumerateArray().Where(field => Id(field) > 0 && Text(field, "name").Length > 0)
            .Select(ParseTicketField).ToArray();

    private static HappyFoxTicketField ParseTicketField(JsonElement field)
    {
        var orders = new Dictionary<int, int>();
        if (field.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
            foreach (var item in categories.EnumerateArray())
                if (item.TryGetProperty("category", out var category) && Number(category) > 0)
                    orders[Number(category)] = item.TryGetProperty("order", out var order) ? Number(order) : 0;

        var choices = field.TryGetProperty("choices", out var options) && options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray().Where(choice => !Flag(choice, "is_archived") && Id(choice) > 0 && Text(choice, "text").Length > 0)
                .Select(choice => new HappyFoxFieldChoice(Id(choice), Text(choice, "text"))).ToArray()
            : [];
        var dependency = field.TryGetProperty("depends_on_choice", out var parent) ? Number(parent) : 0;
        var type = Text(field, "type") switch
        {
            "dropdown" => "choice",
            "multiple_option" => "multiple_choice",
            var value => value
        };
        return new(Id(field), Text(field, "name"), type, Flag(field, "required"),
            dependency > 0 ? dependency : null, orders, choices, Flag(field, "compulsory_on_completed"),
            field.TryGetProperty("depends_on_choices", out var parents) && parents.ValueKind == JsonValueKind.Array
                ? parents.EnumerateArray().Select(Number).Where(id => id > 0).ToArray() : []);
    }
}

public static class HappyFoxFieldVisibility
{
    public static IReadOnlyList<HappyFoxTicketField> Active(IReadOnlyList<HappyFoxTicketField> fields,
        Func<int, IEnumerable<int>> chosenOptions)
    {
        var active = new HashSet<int>();
        var selected = new HashSet<int>();
        int count;
        do
        {
            count = active.Count;
            foreach (var field in fields)
                if ((field.DependsOnChoice is not int parent || selected.Contains(parent)) &&
                    (field.DependsOnChoices is not { Count: > 0 } parents || parents.Any(selected.Contains)) && active.Add(field.Id))
                    selected.UnionWith(chosenOptions(field.Id));
        } while (count != active.Count);
        return fields.Where(field => active.Contains(field.Id)).ToArray();
    }
}
