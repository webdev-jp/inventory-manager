using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public sealed record HappyFoxCreateOptions(int CategoryId, int? AssigneeId, int StatusId, string CustomFieldsJson = "");
public sealed record HappyFoxCategory(int Id, string Name);
public sealed record HappyFoxAgent(int Id, string Name, string Email, IReadOnlyList<int> CategoryIds);
public sealed record HappyFoxStatus(int Id, string Name, bool IsDefault, bool IsCompleted = false);
public sealed record HappyFoxCreationChoices(
    IReadOnlyList<HappyFoxCategory> Categories, IReadOnlyList<HappyFoxAgent> Agents, IReadOnlyList<HappyFoxStatus> Statuses,
    IReadOnlyList<HappyFoxTicketField> TicketFields)
{
    public IReadOnlyList<HappyFoxTicketField> Fields(int categoryId) => HappyFoxTicketApi.FieldsForCategory(TicketFields, categoryId);

    public IReadOnlyList<HappyFoxAgent> Assignees(int categoryId) =>
        Agents.Where(agent => agent.CategoryIds.Contains(categoryId)).ToArray();
}

public static partial class HappyFoxTicketApi
{
    public static Task<HappyFoxCreationChoices> ReadCreationChoicesAsync(HappyFoxApiCredentials credentials, CancellationToken token) =>
        ReadCreationChoicesAsync(Client, credentials, token);

    private static async Task<HappyFoxCreationChoices> ReadCreationChoicesAsync(HttpClient client, HappyFoxApiCredentials credentials, CancellationToken token)
    {
        using var categories = await ReadChoicesAsync(client, credentials, "categories/", token).ConfigureAwait(false);
        using var agents = await ReadChoicesAsync(client, credentials, "staff/", token).ConfigureAwait(false);
        using var statuses = await ReadChoicesAsync(client, credentials, "statuses/", token).ConfigureAwait(false);
        using var fields = await ReadChoicesAsync(client, credentials, "ticket_custom_fields/", token).ConfigureAwait(false);

        var publicCategories = categories.RootElement.EnumerateArray()
            .Where(row => Flag(row, "public") && Id(row) > 0 && Text(row, "name").Length > 0)
            .Select(row => new HappyFoxCategory(Id(row), Text(row, "name"))).OrderBy(row => row.Name).ToArray();
        return new(publicCategories, ParseActiveAgents(agents.RootElement), ParseStatuses(statuses.RootElement),
            ParseTicketFields(fields.RootElement));
    }

    private static IReadOnlyList<HappyFoxAgent> ParseActiveAgents(JsonElement agents) => agents.EnumerateArray()
        .Where(row => Flag(row, "active") && Id(row) > 0 && Text(row, "name").Length > 0)
        .Select(row => new HappyFoxAgent(Id(row), Text(row, "name"), Text(row, "email"), CategoryIds(row)))
        .OrderBy(row => row.Name).ToArray();

    private static IReadOnlyList<HappyFoxStatus> ParseStatuses(JsonElement statuses) => statuses.EnumerateArray()
        .Where(row => Id(row) > 0 && Text(row, "name").Length > 0)
        .Select(row => new HappyFoxStatus(Id(row), Text(row, "name"), Flag(row, "default"),
            Text(row, "behavior").Equals("completed", StringComparison.OrdinalIgnoreCase))).ToArray();

    private static async Task<JsonDocument> ReadChoicesAsync(HttpClient client, HappyFoxApiCredentials credentials, string route, CancellationToken token)
    {
        using var request = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, route));
        var result = await ReadApiJsonAsync(client, request, token).ConfigureAwait(false);
        if (result.RootElement.ValueKind == JsonValueKind.Array) return result;
        result.Dispose();
        throw new InvalidDataException($"HappyFox returned an unrecognized {route.TrimEnd('/')} list.");
    }

    private static int Id(JsonElement row) => row.ValueKind == JsonValueKind.Object && row.TryGetProperty("id", out var id) ? Number(id) : 0;
    private static int Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var id) ? id : 0;
    private static bool Flag(JsonElement row, string key) => row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    private static IReadOnlyList<int> CategoryIds(JsonElement row) =>
        row.TryGetProperty("categories", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Select(Number).Where(id => id > 0).ToArray() : [];
}
