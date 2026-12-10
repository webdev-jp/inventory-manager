using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public static partial class HappyFoxTicketApi
{
    internal const string CreateTransport = "HappyFox API creation";

    public static Task<string> SubmitCreateAsync(HappyFoxApiCredentials credentials, TicketUpdate job, TicketUpdateStore queue) =>
        SubmitCreateAsync(Client, credentials, job, queue);

    internal static async Task<string> SubmitCreateAsync(HttpClient client, HappyFoxApiCredentials credentials, TicketUpdate job, TicketUpdateStore queue)
    {
        OnBehalfTicket.Validate(job);
        if (!job.CreateViaHappyFox) throw new InvalidOperationException("This request was not queued for direct HappyFox creation.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var actor = await ReadOwnerAgentAsync(client, credentials, token);
        var options = job.HappyFoxOptions;
        int? assignee = options is null ? actor : options.AssigneeId;
        var category = options?.CategoryId ?? await ReadInformationTechnologyCategoryAsync(client, credentials, token);
        if (category <= 0 || assignee is <= 0 || options?.StatusId is <= 0)
            throw new InvalidOperationException("Choose a valid HappyFox category, assignee, and status.");
        using var request = CreateRequest(credentials, HttpMethod.Post, new Uri(Endpoint, "tickets/"));
        var payload = new Dictionary<string, object?>
        {
            ["name"] = job.RequesterName,
            ["email"] = job.RequesterEmail,
            ["subject"] = $"Asset Management: {job.RequestSubject}",
            ["text"] = job.Summary,
            ["category"] = category,
            ["assignee"] = assignee
        };
        if (options is not null) AddCustomFields(payload, options.CustomFieldsJson);
        request.Content = HappyFoxScreenshots.Content(payload, job.ScreenshotIds);
        token.ThrowIfCancellationRequested();
        queue.Begin(job, CreateTransport);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests)
            {
                var message = $"HappyFox rejected ticket creation (HTTP {(int)response.StatusCode}).";
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    var validation = await ReadCreateValidationErrorsAsync(response, token);
                    if (validation.Length > 0) message += " " + validation;
                }
                queue.Attention(job.Id, message, rejectedByHappyFox: true);
                throw new InvalidOperationException(message);
            }
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync(token);
            using var result = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var ticket = result.RootElement;
            var number = HappyFoxTicketImport.Normalize(Text(ticket, "display_id"));
            if (AssetTicketEditsStore.StaffTicketUrl(number) is null)
                throw new InvalidDataException("HappyFox did not return a ticket number.");

            var requesterConfirmed = ticket.TryGetProperty("user", out var user) &&
                Text(user, "email").Equals(job.RequesterEmail, StringComparison.OrdinalIgnoreCase);
            var assigneeConfirmed = ticket.TryGetProperty("assigned_to", out var assigned)
                && (assignee is int agent ? HasId(assigned, agent) : assigned.ValueKind == JsonValueKind.Null);
            var selectionConfirmed = requesterConfirmed && assigneeConfirmed
                && (options is null || ticket.TryGetProperty("category", out var returnedCategory) && HasId(returnedCategory, category));
            var detail = selectionConfirmed
                ? $"HappyFox created {number} and confirmed the requester and assignment."
                : $"HappyFox created {number}. Review the selected requester, category, and assignee in HappyFox.";
            var statusPending = options is not null && !HasStatus(ticket, options.StatusId);
            // Persist the confirmed number before the separate status write, so retry can never create another ticket.
            queue.SubmittedHappyFoxCreation(job.Id, number, OwnerEmail, detail +
                (statusPending ? " Applying the selected status." : options is null ? "" : " Selected status confirmed."), statusPending);
            request.Content.Dispose();
            HappyFoxScreenshots.Delete(job.ScreenshotIds);
            if (statusPending)
                await ApplyCreatedTicketStatusAsync(client, credentials, job.Id, number, options!.StatusId, actor, queue, detail, token, options.CustomFieldsJson);
            return number;
        }
        catch (Exception ex)
        {
            // A lost response may follow a successful POST. The queue holds uncertain requests for review.
            queue.Attention(job.Id, ex.Message);
            throw;
        }
    }

    public static async Task RetryCreatedTicketStatusAsync(HappyFoxApiCredentials credentials, TicketUpdate job, TicketUpdateStore queue)
    {
        if (!job.CreateViaHappyFox || !job.HappyFoxStatusPending || job.State != "Submitted"
            || job.HappyFoxOptions is not { } options || !job.Actor.Equals("suexampleowner", StringComparison.OrdinalIgnoreCase)
            || AssetTicketEditsStore.StaffTicketUrl(job.Ticket) is null)
            throw new InvalidOperationException("This entry has no pending HappyFox status change.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var actor = await ReadOwnerAgentAsync(Client, credentials, token);
        await ApplyCreatedTicketStatusAsync(Client, credentials, job.Id, job.Ticket, options.StatusId, actor, queue,
            $"HappyFox created {job.Ticket}.", token, options.CustomFieldsJson);
    }

    private static bool HasStatus(JsonElement ticket, int statusId) =>
        ticket.TryGetProperty("status", out var status) && HasId(status, statusId);

    private static async Task ApplyCreatedTicketStatusAsync(HttpClient client, HappyFoxApiCredentials credentials, string id,
        string ticket, int statusId, int actor, TicketUpdateStore queue, string detail, CancellationToken token, string fieldsJson)
    {
        try
        {
            var link = AssetTicketEditsStore.StaffTicketUrl(ticket)!;
            var number = new Uri(link).Segments[^1].TrimEnd('/');
            var route = $"ticket/{number}/";
            using var lookup = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, route));
            using var current = await ReadApiJsonAsync(client, lookup, token);
            if (!IsExpectedTicket(current.RootElement, ticket))
                throw new InvalidDataException("HappyFox returned a different ticket number.");

            if (!HasStatus(current.RootElement, statusId))
            {
                using var post = CreateRequest(credentials, HttpMethod.Post, new Uri(Endpoint, route + "staff_update/"));
                var payload = new Dictionary<string, object?> { ["staff"] = actor, ["status"] = statusId, ["update_customer"] = false };
                AddCustomFields(payload, fieldsJson);
                post.Content = JsonContent.Create(payload);
                using var updated = await ReadApiJsonAsync(client, post, token);
                if (!IsExpectedTicket(updated.RootElement, ticket) || !HasStatus(updated.RootElement, statusId))
                    throw new InvalidDataException("HappyFox did not confirm the selected status.");
            }
            queue.RecordHappyFoxCreateStatus(id, pending: false, detail + " Selected status confirmed.");
        }
        catch (Exception ex)
        {
            queue.RecordHappyFoxCreateStatus(id, pending: true, detail +
                " The selected status could not be confirmed. Use Retry HappyFox status to check it and apply it if needed. " + ex.Message);
        }
    }

    private static async Task<string> ReadCreateValidationErrorsAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(token);
            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty("error", out var errors) || errors.ValueKind != JsonValueKind.Array) return "";
            return string.Join(" ", errors.EnumerateArray().Take(12).Select(error =>
            {
                var field = Text(error, "field");
                if (field.Length is 0 or > 80 || !field.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return "";
                if (!error.TryGetProperty("errors", out var reasons) || reasons.ValueKind != JsonValueKind.Array) return field + " was rejected.";
                // Report known validation reasons without copying values that the server might echo.
                var types = reasons.EnumerateArray().Where(reason => reason.ValueKind == JsonValueKind.String)
                    .Select(reason => reason.GetString() ?? "").ToArray();
                if (types.Any(reason => reason.Contains("required", StringComparison.OrdinalIgnoreCase))) return field + " is required.";
                if (types.Any(reason => reason.Contains("choice", StringComparison.OrdinalIgnoreCase))) return field + " has an invalid choice.";
                return field + " was rejected.";
            }).Where(error => error.Length > 0));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or HttpRequestException or OperationCanceledException)
        {
            return "";
        }
    }

    private static async Task<int> ReadInformationTechnologyCategoryAsync(HttpClient client, HappyFoxApiCredentials credentials, CancellationToken token)
    {
        using var request = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, "categories/"));
        using var json = await ReadApiJsonAsync(client, request, token);
        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("HappyFox returned an unrecognized category list.");

        var categories = json.RootElement.EnumerateArray().Where(category =>
            Text(category, "name").Equals("Information Technology", StringComparison.OrdinalIgnoreCase)
            && category.TryGetProperty("public", out var visible) && visible.ValueKind == JsonValueKind.True).ToArray();
        if (categories.Length != 1 || !categories[0].TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var value) || value <= 0)
            throw new InvalidOperationException("HappyFox did not return one public Information Technology category.");
        return value;
    }
}
