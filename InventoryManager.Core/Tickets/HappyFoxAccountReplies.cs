using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tickets;

public static class HappyFoxAccountReplies
{
    public static TicketUpdateStore Queue(string inventoryPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!, "happyfox-account-updates.json"));

    public static bool Handles(TicketUpdate job) => job.Action is
        "Password Reset Completed" or "Password Reset Failed" or "Account Unlock Completed" or "Account Unlock Failed" or
        "Return To Work Completed" or "Return To Work Failed" or "User Reactivation Completed" or "User Reactivation Failed" or
        "User name changed";

    public static TicketUpdate Prepare(TicketUpdate job)
    {
        if (!Handles(job)) throw new InvalidOperationException("This activity does not use the account-update API queue.");
        if (job.State is "Submitted" or "Unknown" or "Sending" or "Cancelled") return job;
        var reference = HappyFoxTicketImport.Normalize(job.Ticket);
        var linked = AssetTicketEditsStore.StaffTicketUrl(reference) is not null;
        return job with
        {
            CreateNew = false,
            Ticket = linked ? reference : "",
            AllowMissingTicketCreation = false,
            State = !linked && job.State == "Pending" ? "WaitingForTicket" : job.State,
            Detail = !linked && job.State == "Pending" ? "Enter the existing ticket number in File > HappyFox action updates." : job.Detail
        };
    }

    public static Task<int> ProcessAsync(HappyFoxApiCredentials credentials, string inventoryPath) =>
        HappyFoxTicketApi.PostAccountRepliesAsync(credentials, inventoryPath);
}

public static partial class HappyFoxTicketApi
{
    internal static Task<int> PostAccountRepliesAsync(HappyFoxApiCredentials credentials, string inventoryPath) =>
        PostAccountRepliesAsync(Client, credentials, inventoryPath, null);

    internal static async Task<int> PostAccountRepliesAsync(HttpClient client, HappyFoxApiCredentials credentials, string inventoryPath,
        IReadOnlyList<SecurityEvent>? evidence)
    {
        var queue = HappyFoxAccountReplies.Queue(inventoryPath);
        var pending = queue.Load().Where(job => job.State == "Pending").Take(10).ToArray();
        if (pending.Length == 0) return 0;
        var events = evidence ?? new SecurityEventLog(Path.Combine(Path.GetDirectoryName(inventoryPath)!, "security-events.jsonl"))
            .ReadAll().Where(row => SecurityEventChain.ComputeHash(row.PrevHash, row.Event) == row.Hash).Select(row => row.Event).ToArray();
        var ids = pending.Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        var proofs = events.Select(row => (Row: row, Id: TicketUpdateEvidence.Id(row)))
            .Where(item => ids.Contains(item.Id)).GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.First().Row);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var staff = await ReadOwnerAgentAsync(client, credentials, token).ConfigureAwait(false);
        int? closedStatus = null;
        JsonDocument? agents = null;
        var submitted = 0;
        try
        {
            foreach (var job in pending)
            {
                try
                {
                    var reference = HappyFoxTicketImport.Normalize(job.Ticket);
                    if (!HappyFoxAccountReplies.Handles(job) || job.CreateNew || job.AllowMissingTicketCreation ||
                        AssetTicketEditsStore.StaffTicketUrl(reference) is not { } url ||
                        !proofs.TryGetValue(job.Id, out var audit) || TicketUpdateEvidence.From(audit, events) is not { } verified ||
                        verified.Action != job.Action || verified.Target != job.Target ||
                        !verified.Actor.Equals(job.Actor, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The queued HappyFox update could not be verified against the account action.");
                    if (job.Action == "User name changed" &&
                        (!job.OperatorApproved || !events.Any(row => row.Type == SecurityEventType.TicketUpdateRequested &&
                            row.Actor.Equals(job.Actor, StringComparison.OrdinalIgnoreCase) && row.Target == job.Target &&
                            row.Detail.Contains("approved name-change ticket update " + job.Id + " ", StringComparison.Ordinal))))
                        throw new InvalidDataException("The name-change reply has no matching operator approval.");

                    if (!reference.Equals(HappyFoxTicketImport.Normalize(verified.Ticket), StringComparison.OrdinalIgnoreCase)
                        && !events.Any(row => row.Type == SecurityEventType.TicketUpdateRequested &&
                            row.Actor.Equals(job.Actor, StringComparison.OrdinalIgnoreCase) && row.Target == job.Target &&
                            row.Detail == $"Operator linked HappyFox account update {job.Id} to {reference}."))
                        throw new InvalidDataException("The selected HappyFox ticket was not confirmed for this account update.");

                    var number = new Uri(url).Segments[^1].TrimEnd('/');
                    var route = $"ticket/{number}/";
                    using var lookup = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, route));
                    using var ticket = await ReadApiJsonAsync(client, lookup, token).ConfigureAwait(false);
                    if (!IsExpectedTicket(ticket.RootElement, reference))
                        throw new InvalidDataException("HappyFox returned a different ticket number.");

                    var payload = new Dictionary<string, object>
                    {
                        ["staff"] = staff, ["plaintext"] = TicketUpdateEvidence.Body(verified with { Ticket = reference }), ["update_customer"] = true
                    };
                    // Preserve the default closure for verified resets and unlocks. The owner still
                    // chooses whether to close existing tickets through the Tickets tab.
                    var close = !HappyFoxTicketRouting.IsClosePromptPilot(job.Actor) && HappyFoxTicketRouting.ShouldClose(verified);
                    if (close)
                    {
                        payload["status"] = closedStatus ??= await ReadClosedStatusAsync(client, credentials, token).ConfigureAwait(false);
                        agents ??= await ReadChoicesAsync(client, credentials, "staff/", token).ConfigureAwait(false);
                        var email = HappyFoxTicketRouting.Assignee(job.Actor) + "@contoso.example";
                        var assignee = agents.RootElement.EnumerateArray().Where(agent => Flag(agent, "active") &&
                            Text(agent, "email").Equals(email, StringComparison.OrdinalIgnoreCase)).Select(Id).Distinct().ToArray();
                        if (assignee is [> 0]) payload["assignee"] = assignee[0];
                    }
                    using var post = CreateRequest(credentials, HttpMethod.Post, new Uri(Endpoint, route + "staff_update/"));
                    post.Content = JsonContent.Create(payload);
                    token.ThrowIfCancellationRequested();
                    queue.Begin(job, ReplyTransport);
                    using var result = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (result.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests)
                    {
                        queue.Attention(job.Id, $"HappyFox rejected the account update (HTTP {(int)result.StatusCode}).", rejectedByHappyFox: true);
                        continue;
                    }
                    result.EnsureSuccessStatusCode();
                    using var body = await result.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var reply = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
                    if (!IsExpectedTicket(reply.RootElement, reference) || reply.RootElement.TryGetProperty("error", out _))
                        throw new InvalidDataException("HappyFox did not confirm the account update.");
                    bool? closureConfirmed = close ? closedStatus is int id && HasStatus(reply.RootElement, id) : null;
                    queue.Submitted(job.Id, OwnerEmail, closureConfirmed);
                    submitted++;
                }
                catch (Exception ex)
                {
                    queue.Attention(job.Id, ex.Message);
                    if (token.IsCancellationRequested) break;
                }
            }
        }
        finally { agents?.Dispose(); }
        return submitted;
    }
}
