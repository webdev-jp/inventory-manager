using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InventoryManager.Core.Onboarding;

namespace InventoryManager.Core.Tickets;

public static class HappyFoxOnboardingReplies
{
    public static TicketUpdateStore Queue(string inventoryPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!, "onboarding-happyfox-updates.json"));

    internal static string Body(OnboardingJob job) =>
        $"The user account for {job.Plan.FirstName} {job.Plan.LastName} ({job.Plan.SamAccountName}) has been created. Onboarding is complete.";

    public static Task<int> ProcessAsync(HappyFoxApiCredentials credentials, string inventoryPath, HappyFoxHrIndex index) =>
        HappyFoxTicketApi.PostOnboardingRepliesAsync(credentials, inventoryPath, index);
}

public static partial class HappyFoxTicketApi
{
    internal static Task<int> PostOnboardingRepliesAsync(HappyFoxApiCredentials credentials, string inventoryPath, HappyFoxHrIndex index) =>
        PostOnboardingRepliesAsync(Client, credentials, inventoryPath, index);

    internal static async Task<int> PostOnboardingRepliesAsync(HttpClient client, HappyFoxApiCredentials credentials,
        string inventoryPath, HappyFoxHrIndex index)
    {
        var queue = HappyFoxOnboardingReplies.Queue(inventoryPath);
        var pending = queue.Load().Where(entry => entry.State == "Pending").Take(10).ToArray();
        if (pending.Length == 0) return 0;
        var jobs = new OnboardingJobStore(inventoryPath);
        var submitted = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var staff = await ReadOwnerAgentAsync(client, credentials, token).ConfigureAwait(false);
        foreach (var entry in pending)
        {
            try
            {
                const string prefix = "onboarding-completed-";
                var reference = HappyFoxTicketImport.Normalize(entry.Ticket);
                if (!entry.Id.StartsWith(prefix, StringComparison.Ordinal) || entry.CreateNew || entry.AllowMissingTicketCreation ||
                    !index.IsPaf(reference) || AssetTicketEditsStore.StaffTicketUrl(reference) is not { } url)
                    throw new InvalidDataException("The queued update is not linked to a verified HappyFox PAF.");
                var id = entry.Id[prefix.Length..];
                IDisposable lease;
                try { lease = jobs.Acquire(id); }
                catch (IOException) { continue; }
                using var held = lease;
                var job = jobs.Get(id);
                // A finalizer can enqueue while it is still saving the completion flag.
                if (!job.CompletionRecorded) continue;
                if (!job.Complete || job.Status != "Completed" ||
                    !job.Steps.TryGetValue("AD account", out var account) || account.State != "Verified" ||
                    string.IsNullOrWhiteSpace(job.AccountSid) || entry.EpisodeKey != "onboarding:" + job.Id ||
                    !reference.Equals(HappyFoxTicketImport.Normalize(job.Plan.TicketNumber), StringComparison.OrdinalIgnoreCase) ||
                    !entry.Target.Equals(job.Plan.SamAccountName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The onboarding record does not confirm this account and PAF.");

                var number = new Uri(url).Segments[^1].TrimEnd('/');
                var route = $"ticket/{number}/";
                using var lookup = CreateRequest(credentials, HttpMethod.Get, new Uri(Endpoint, route));
                using var ticket = await ReadApiJsonAsync(client, lookup, token).ConfigureAwait(false);
                if (!IsExpectedTicket(ticket.RootElement, reference))
                    throw new InvalidDataException("HappyFox returned a different PAF number.");

                using var post = CreateRequest(credentials, HttpMethod.Post, new Uri(Endpoint, route + "staff_update/"));
                post.Content = JsonContent.Create(new { staff, plaintext = HappyFoxOnboardingReplies.Body(job), update_customer = true });
                token.ThrowIfCancellationRequested();
                queue.Begin(entry, ReplyTransport);
                using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests)
                {
                    queue.Attention(entry.Id, $"HappyFox rejected the PAF reply (HTTP {(int)response.StatusCode}).", rejectedByHappyFox: true);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var result = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
                if (!IsExpectedTicket(result.RootElement, reference) || result.RootElement.TryGetProperty("error", out _))
                    throw new InvalidDataException("HappyFox did not confirm the PAF reply.");
                queue.Submitted(entry.Id, OwnerEmail);
                submitted++;
            }
            catch (Exception ex)
            {
                queue.Attention(entry.Id, ex.Message);
                if (token.IsCancellationRequested) break;
            }
        }
        return submitted;
    }
}
