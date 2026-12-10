using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tickets;

public static partial class HappyFoxTicketApi
{
    public static bool IsRepairReply(TicketUpdate job) =>
        job.Id.StartsWith("repair-", StringComparison.Ordinal) && job.Action is "Repair order updated" or "Repair completed";

    public static Task<int> PostRepairRepliesAsync(HappyFoxApiCredentials credentials, string inventoryPath) =>
        PostRepairRepliesAsync(Client, credentials, inventoryPath);

    internal static async Task<int> PostRepairRepliesAsync(HttpClient client, HappyFoxApiCredentials credentials, string inventoryPath)
    {
        var queue = new TicketUpdateStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!, "ticket-updates.json"));
        var inventory = new InventoryStore(inventoryPath);
        inventory.Load();
        var repairItems = inventory.Items.Where(item => item["AssetDetails"].Contains("\"RepairOrders\"", StringComparison.Ordinal)).ToArray();
        queue.AddRange(repairItems.SelectMany(item => DeviceRepairs.TicketUpdates(item, newApiEntriesOnly: true)).ToArray());
        var pending = queue.Load().Where(job => job.State == "Pending" && IsRepairReply(job)).OrderBy(job => job.At).Take(10).ToArray();
        if (pending.Length == 0) return 0;

        var pendingIds = pending.Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        var savedNotes = repairItems
            .SelectMany(DeviceRepairs.TicketUpdates).Where(job => pendingIds.Contains(job.Id)).ToLookup(job => job.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var staff = await ReadOwnerAgentAsync(client, credentials, token).ConfigureAwait(false);
        int? closedStatus = null;
        var submitted = 0;
        foreach (var job in pending)
        {
            var claimed = false;
            var commentPosted = job.RepairCommentPosted;
            try
            {
                var matches = savedNotes[job.Id].ToArray();
                var reference = HappyFoxTicketImport.Normalize(job.Ticket);
                if (job.CreateNew || AssetTicketEditsStore.StaffTicketUrl(reference) is not { } url ||
                    matches is not [var note] || note.Action != job.Action || note.Actor != job.Actor ||
                    note.Machine != job.Machine || note.At != job.At ||
                    !HappyFoxTicketImport.Normalize(note.Ticket).Equals(reference, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The linked ticket could not be verified against the saved repair order. Review the repair order before retrying.");

                var number = new Uri(url).Segments[^1].TrimEnd('/');
                var route = $"ticket/{number}/";
                using var lookup = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, route));
                using var current = await ReadApiJsonAsync(client, lookup, token).ConfigureAwait(false);
                if (!IsExpectedTicket(current.RootElement, reference))
                    throw new InvalidDataException("HappyFox returned a different ticket number.");

                var close = HappyFoxTicketRouting.ShouldClose(note);
                var ticketStatus = current.RootElement.TryGetProperty("status", out var state) ? Id(state) : 0;
                queue.Begin(job, ReplyTransport);
                claimed = true;
                if (!commentPosted)
                {
                    var updatedStatus = await PostRepairUpdate(new()
                    {
                        ["staff"] = staff,
                        ["plaintext"] = TicketUpdateEvidence.Body(note with { Ticket = reference }),
                        ["update_customer"] = true
                    });
                    if (updatedStatus > 0) ticketStatus = updatedStatus;
                    if (close) queue.ConfirmRepairComment(job.Id);
                    commentPosted = true;
                }

                if (close)
                {
                    closedStatus ??= await ReadClosedStatusAsync(client, credentials, token).ConfigureAwait(false);
                    if (ticketStatus != closedStatus.Value)
                    {
                        var payload = new Dictionary<string, object?>
                        {
                            ["staff"] = staff, ["status"] = closedStatus.Value, ["update_customer"] = false
                        };
                        AddCustomFields(payload, job.HappyFoxClosureFieldsJson);
                        await PostRepairUpdate(payload, closedStatus);
                    }
                }
                queue.Submitted(job.Id, OwnerEmail, close ? true : null);

                async Task<int> PostRepairUpdate(Dictionary<string, object?> payload, int? expectedStatus = null)
                {
                    using var post = CreateRequest(credentials, HttpMethod.Post, new Uri(Endpoint, route + "staff_update/"));
                    post.Content = JsonContent.Create(payload);
                    using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests)
                    {
                        var detail = await ReadCreateValidationErrorsAsync(response, token).ConfigureAwait(false);
                        throw new RepairUpdateRejectedException($"HappyFox rejected the update (HTTP {(int)response.StatusCode}). " + detail);
                    }
                    response.EnsureSuccessStatusCode();
                    using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var result = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
                    if (result.RootElement.ValueKind == JsonValueKind.Object && result.RootElement.TryGetProperty("error", out _))
                        throw new RepairUpdateRejectedException("HappyFox rejected the update. Check ticket permissions and required fields.");
                    if (!IsExpectedTicket(result.RootElement, reference))
                        throw new InvalidDataException("HappyFox did not confirm the linked repair ticket.");
                    if (expectedStatus is int status && !HasStatus(result.RootElement, status))
                        throw new InvalidDataException("HappyFox did not confirm closure.");
                    return result.RootElement.TryGetProperty("status", out var returned) ? Id(returned) : 0;
                }
                submitted++;
            }
            catch (Exception ex)
            {
                var detail = commentPosted ? "Repair comment posted. Closure needs attention. " + ex.Message : ex.Message;
                queue.Attention(job.Id, detail, rejectedByHappyFox: commentPosted || ex is RepairUpdateRejectedException,
                    expectedPending: claimed ? null : job);
                if (token.IsCancellationRequested) break;
            }
        }
        return submitted;
    }
    private sealed class RepairUpdateRejectedException(string message) : Exception(message);
}
