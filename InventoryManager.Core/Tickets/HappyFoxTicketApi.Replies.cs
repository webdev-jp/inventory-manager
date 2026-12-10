using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public static partial class HappyFoxTicketApi
{
    internal const string ReplyTransport = "HappyFox API";
    private const string OwnerEmail = "exampleowner@contoso.example";

    public static Task SubmitReplyAsync(HappyFoxApiCredentials credentials, TicketUpdate job, TicketUpdateStore queue) =>
        SubmitReplyAsync(Client, credentials, job, queue);

    internal static async Task SubmitReplyAsync(HttpClient client, HappyFoxApiCredentials credentials, TicketUpdate job, TicketUpdateStore queue)
    {
        var link = AssetTicketEditsStore.StaffTicketUrl(job.Ticket);
        if (!job.Actor.Equals("suexampleowner", StringComparison.OrdinalIgnoreCase)
            || job.Action != AssetTicketComment.Action || job.CreateNew || link is null)
            throw new InvalidOperationException("Direct replies require the owner account and a linked HappyFox ticket.");

        var close = HappyFoxTicketRouting.RequestsCommentClosure(job);
        var privateNote = job.HappyFoxPrivateNote;
        if (privateNote && close) throw new InvalidOperationException("A private note cannot close a ticket.");
        var body = TicketUpdateEvidence.Body(job);
        var expected = HappyFoxTicketImport.Normalize(job.Ticket);
        var number = new Uri(link).Segments[^1].TrimEnd('/');
        var route = $"ticket/{number}/";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var agent = await ReadOwnerAgentAsync(client, credentials, token);
        using var lookup = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, route));
        using var ticket = await ReadApiJsonAsync(client, lookup, token);
        if (!IsExpectedTicket(ticket.RootElement, expected))
            throw new InvalidOperationException("The linked ticket number does not match the ticket returned by HappyFox.");

        using var post = CreateRequest(credentials, HttpMethod.Post, new Uri(Endpoint, route + (privateNote ? "staff_pvtnote/" : "staff_update/")));
        var payload = new Dictionary<string, object?> { ["staff"] = agent };
        if (body.Length > 0)
        {
            payload["plaintext"] = body;
            if (!privateNote) payload["update_customer"] = true;
        }
        int? closedStatus = close ? await ReadClosedStatusAsync(client, credentials, token) : null;
        if (closedStatus is int statusId)
        {
            var alreadyClosed = ticket.RootElement.TryGetProperty("status", out var currentStatus) && HasId(currentStatus, statusId);
            if (alreadyClosed && body.Length == 0)
            {
                queue.Begin(job, ReplyTransport);
                queue.Submitted(job.Id, OwnerEmail, closureConfirmed: true);
                return;
            }
            if (!alreadyClosed)
            {
                payload["status"] = statusId;
                AddCustomFields(payload, job.HappyFoxClosureFieldsJson);
            }
        }
        post.Content = HappyFoxScreenshots.Content(payload, job.ScreenshotIds);
        token.ThrowIfCancellationRequested();
        queue.Begin(job, ReplyTransport);
        using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests)
        {
            var message = $"HappyFox rejected the reply (HTTP {(int)response.StatusCode}). Check ticket access and category requirements before retrying.";
            var validation = await ReadCreateValidationErrorsAsync(response, token);
            if (validation.Length > 0) message += " " + validation;
            queue.Attention(job.Id, message, rejectedByHappyFox: true);
            throw new InvalidOperationException(message);
        }
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var result = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (result.RootElement.ValueKind == JsonValueKind.Object && result.RootElement.TryGetProperty("error", out _))
        {
            const string message = "HappyFox rejected the reply. Check ticket access and category requirements before retrying.";
            queue.Attention(job.Id, message, rejectedByHappyFox: true);
            throw new InvalidOperationException(message);
        }
        if (!IsExpectedTicket(result.RootElement, expected))
            throw new InvalidDataException("HappyFox did not confirm the linked ticket in its reply response.");
        bool? closureConfirmed = closedStatus is int expectedStatus
            ? result.RootElement.TryGetProperty("status", out var status) && HasId(status, expectedStatus)
            : null;
        queue.Submitted(job.Id, OwnerEmail, closureConfirmed);
        post.Content.Dispose();
        HappyFoxScreenshots.Delete(job.ScreenshotIds);
    }

    public static async Task<IReadOnlyList<HappyFoxReply>> ReadRequesterRepliesAsync(HappyFoxApiCredentials credentials, string reference)
    {
        var expected = HappyFoxTicketImport.Normalize(reference);
        var link = AssetTicketEditsStore.StaffTicketUrl(expected) ?? throw new ArgumentException("Link a HappyFox ticket first.");
        var number = new Uri(link).Segments[^1].TrimEnd('/');
        using var request = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, $"ticket/{number}/"));
        using var result = await ReadApiJsonAsync(Client, request, CancellationToken.None);
        return ParseRequesterReplies(result.RootElement, expected, number);
    }

    internal static IReadOnlyList<HappyFoxReply> ParseRequesterReplies(JsonElement ticket, string expected, string numericId)
    {
        if (!IsExpectedTicket(ticket, expected))
            throw new InvalidDataException("The linked ticket number does not match the ticket returned by HappyFox.");
        if (!ticket.TryGetProperty("updates", out var updates) || updates.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("HappyFox did not return the ticket conversation.");

        var created = Time(ticket, "created_at");
        var replies = new List<HappyFoxReply>();
        foreach (var update in updates.EnumerateArray())
        {
            if (update.ValueKind != JsonValueKind.Object || !update.TryGetProperty("by", out var by)
                || !Text(by, "type").Equals("user", StringComparison.OrdinalIgnoreCase)
                || !update.TryGetProperty("message", out var message) || !update.TryGetProperty("update_id", out var id)
                || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var updateId) || updateId <= 0
                || Time(update, "timestamp") is not { } received || (created is { } opened && received <= opened)) continue;
            var text = Text(message, "text").Trim();
            if (text.Length == 0) continue;
            replies.Add(new HappyFoxReply($"happyfox-{numericId}-{updateId}", expected, received,
                HappyFoxTicketImport.Limit(text, 12000), "HappyFox API"));
        }
        return replies;
    }

    private static async Task<int> ReadClosedStatusAsync(HttpClient client, HappyFoxApiCredentials credentials, CancellationToken token)
    {
        using var request = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, "statuses/"));
        using var json = await ReadApiJsonAsync(client, request, token);
        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("HappyFox returned an unrecognized status list.");

        var results = json.RootElement.EnumerateArray().Where(status => Text(status, "name").Equals("Closed", StringComparison.OrdinalIgnoreCase)
            && Text(status, "behavior").Equals("completed", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (results.Length != 1 || !results[0].TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
            || !id.TryGetInt32(out var value) || value <= 0)
            throw new InvalidOperationException("HappyFox did not return one completed status named Closed.");
        return value;
    }

    private static bool HasId(JsonElement entry, int expected) => entry.ValueKind == JsonValueKind.Object
        && entry.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
        && id.TryGetInt32(out var value) && value == expected;

    private static bool IsExpectedTicket(JsonElement ticket, string expected) =>
        expected.Length > 0 && HappyFoxTicketImport.Normalize(Text(ticket, "display_id"))
            .Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static async Task<int> ReadOwnerAgentAsync(HttpClient client, HappyFoxApiCredentials credentials, CancellationToken token)
    {
        using var request = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, "staff/"));
        using var json = await ReadApiJsonAsync(client, request, token);
        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("HappyFox returned an unrecognized staff list.");

        var ids = new List<int>();
        foreach (var staff in json.RootElement.EnumerateArray())
            if (Text(staff, "email").Equals(OwnerEmail, StringComparison.OrdinalIgnoreCase)
                && staff.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True
                && staff.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                && id.TryGetInt32(out var agent) && agent > 0)
                ids.Add(agent);
        return ids.Count == 1 ? ids[0] : throw new InvalidOperationException($"HappyFox did not return one active staff account for {OwnerEmail}.");
    }

    private static async Task<JsonDocument> ReadApiJsonAsync(HttpClient client, HttpRequestMessage request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
    }
}
