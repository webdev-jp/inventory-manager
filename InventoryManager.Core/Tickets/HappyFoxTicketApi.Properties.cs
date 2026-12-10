using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public sealed class HappyFoxTicketProperties
{
    internal HappyFoxTicketProperties(ImportedHappyFoxTicket ticket, int categoryId, int? assigneeId, int statusId, int actor,
        IReadOnlyList<HappyFoxAgent> assignees, IReadOnlyList<HappyFoxStatus> statuses)
    {
        Ticket = ticket;
        CategoryId = categoryId;
        AssigneeId = assigneeId;
        StatusId = statusId;
        Actor = actor;
        Assignees = assignees;
        Statuses = statuses;
    }

    public ImportedHappyFoxTicket Ticket { get; }
    public int? AssigneeId { get; }
    public int StatusId { get; }
    public IReadOnlyList<HappyFoxAgent> Assignees { get; }
    public IReadOnlyList<HappyFoxStatus> Statuses { get; }
    internal int CategoryId { get; }
    internal int Actor { get; }
}

public static partial class HappyFoxTicketApi
{
    public static Task<HappyFoxTicketProperties> ReadTicketPropertiesAsync(HappyFoxApiCredentials credentials, string reference) =>
        ReadTicketPropertiesAsync(Client, credentials, reference);

    internal static async Task<HappyFoxTicketProperties> ReadTicketPropertiesAsync(HttpClient client, HappyFoxApiCredentials credentials, string reference)
    {
        var number = HappyFoxTicketImport.Normalize(reference);
        var route = TicketPropertiesRoute(number);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ticket = await ReadPropertiesTicketAsync(client, credentials, route, number, token).ConfigureAwait(false);
        var (category, assignee, status) = TicketPropertyIds(ticket.RootElement);

        var agentTask = ReadAgentsAsync();
        var statusTask = ReadStatusesAsync();
        await Task.WhenAll(agentTask, statusTask).ConfigureAwait(false);
        var agents = await agentTask.ConfigureAwait(false);
        var owners = agents.Where(agent => agent.Email.Equals(OwnerEmail, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (owners.Length != 1) throw new InvalidOperationException($"HappyFox did not return one active staff account for {OwnerEmail}.");
        return new(ParseTicket(ticket.RootElement), category, assignee, status, owners[0].Id,
            agents.Where(agent => agent.CategoryIds.Contains(category)).ToArray(), await statusTask.ConfigureAwait(false));

        async Task<IReadOnlyList<HappyFoxAgent>> ReadAgentsAsync()
        {
            using var json = await ReadChoicesAsync(client, credentials, "staff/", token).ConfigureAwait(false);
            return ParseActiveAgents(json.RootElement);
        }

        async Task<IReadOnlyList<HappyFoxStatus>> ReadStatusesAsync()
        {
            using var json = await ReadChoicesAsync(client, credentials, "statuses/", token).ConfigureAwait(false);
            return ParseStatuses(json.RootElement);
        }
    }

    public static Task<ImportedHappyFoxTicket> UpdateTicketPropertiesAsync(HappyFoxApiCredentials credentials,
        HappyFoxTicketProperties original, int? assigneeId, int statusId, string closureFieldsJson = "") =>
        UpdateTicketPropertiesAsync(Client, credentials, original, assigneeId, statusId, closureFieldsJson);

    internal static async Task<ImportedHappyFoxTicket> UpdateTicketPropertiesAsync(HttpClient client, HappyFoxApiCredentials credentials,
        HappyFoxTicketProperties original, int? assigneeId, int statusId, string closureFieldsJson = "")
    {
        var changeAssignee = assigneeId != original.AssigneeId;
        var changeStatus = statusId != original.StatusId;
        if (!changeAssignee && !changeStatus) return original.Ticket;
        if (changeAssignee && assigneeId is int agent && !original.Assignees.Any(item => item.Id == agent))
            throw new InvalidOperationException("Choose an assignee who can access this ticket category.");
        if (changeStatus && !original.Statuses.Any(item => item.Id == statusId))
            throw new InvalidOperationException("Choose a status from HappyFox.");

        var number = original.Ticket.Number;
        var route = TicketPropertiesRoute(number);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var current = await ReadPropertiesTicketAsync(client, credentials, route, number, token).ConfigureAwait(false);
        var (category, assignee, status) = TicketPropertyIds(current.RootElement);
        if (category != original.CategoryId
            || changeAssignee && assignee != original.AssigneeId && assignee != assigneeId
            || changeStatus && status != original.StatusId && status != statusId)
            throw new InvalidOperationException("This ticket changed in HappyFox. Reopen the editor to review its current values.");

        var payload = new Dictionary<string, object?> { ["staff"] = original.Actor, ["update_customer"] = false };
        if (changeAssignee && assignee != assigneeId) payload["assignee"] = assigneeId;
        if (changeStatus && status != statusId)
        {
            payload["status"] = statusId;
            if (original.Statuses.Any(item => item.Id == statusId && item.IsCompleted)) AddCustomFields(payload, closureFieldsJson);
        }
        if (payload.Count == 2) return ParseTicket(current.RootElement);

        using var post = CreateRequest(credentials, HttpMethod.Post, new Uri(Endpoint, route + "staff_update/"));
        post.Content = JsonContent.Create(payload);
        using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            var validation = await ReadCreateValidationErrorsAsync(response, token).ConfigureAwait(false);
            throw new InvalidOperationException(validation.Length > 0 ? validation : "HappyFox rejected the change. Check the ticket's required fields and category permissions.");
        }
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var update = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (update.RootElement.ValueKind == JsonValueKind.Object && update.RootElement.TryGetProperty("error", out _))
            throw new InvalidOperationException("HappyFox rejected the change. Check the ticket's required fields and category permissions.");

        using var verified = await ReadPropertiesTicketAsync(client, credentials, route, number, token).ConfigureAwait(false);
        var (_, savedAssignee, savedStatus) = TicketPropertyIds(verified.RootElement);
        if (changeAssignee && savedAssignee != assigneeId || changeStatus && savedStatus != statusId)
            throw new InvalidOperationException("HappyFox did not confirm the selected values. Reopen the editor to check the ticket before retrying.");
        return ParseTicket(verified.RootElement);
    }

    private static string TicketPropertiesRoute(string number)
    {
        var link = AssetTicketEditsStore.StaffTicketUrl(number) ?? throw new ArgumentException("Link a HappyFox ticket first.");
        return $"ticket/{new Uri(link).Segments[^1].TrimEnd('/')}/";
    }

    private static async Task<JsonDocument> ReadPropertiesTicketAsync(HttpClient client, HappyFoxApiCredentials credentials,
        string route, string number, CancellationToken token)
    {
        using var request = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, route));
        var result = await ReadApiJsonAsync(client, request, token).ConfigureAwait(false);
        if (IsExpectedTicket(result.RootElement, number)) return result;
        result.Dispose();
        throw new InvalidDataException("HappyFox returned a different ticket number.");
    }

    private static (int Category, int? Assignee, int Status) TicketPropertyIds(JsonElement ticket)
    {
        if (!ticket.TryGetProperty("category", out var category) || Id(category) <= 0
            || !ticket.TryGetProperty("status", out var status) || Id(status) <= 0
            || !ticket.TryGetProperty("assigned_to", out var assignee)
            || (assignee.ValueKind != JsonValueKind.Null && Id(assignee) <= 0))
            throw new InvalidDataException("HappyFox did not return the ticket's category, assignee, and status.");
        return (Id(category), assignee.ValueKind == JsonValueKind.Null ? null : Id(assignee), Id(status));
    }
}
