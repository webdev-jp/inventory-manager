using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Persistence;

namespace InventoryManager.Core.Tickets;

public sealed record HappyFoxHrTicket(string Number, string Subject, string Status, DateTimeOffset Created,
    bool IsTermination, bool IsClosed, NewHireRequestDraft? Form = null);

public sealed record HappyFoxHrIndex(DateTimeOffset CheckedAt, IReadOnlyList<HappyFoxHrTicket> Tickets)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<HappyFoxHrTicket> OpenPafs => Tickets.Where(ticket => !ticket.IsTermination && !ticket.IsClosed);

    public bool IsPaf(string reference) => Tickets.Any(ticket => !ticket.IsTermination &&
        ticket.Number.Equals(reference, StringComparison.OrdinalIgnoreCase));
}

public sealed class HappyFoxHrTicketStore(string inventoryPath)
{
    private readonly string _root = Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!;
    private string IndexPath => Path.Combine(_root, "happyfox-hr-tickets.json");

    public DateTime LastWriteUtc => File.GetLastWriteTimeUtc(IndexPath);

    public HappyFoxHrIndex? Load() => File.Exists(IndexPath)
        ? JsonSerializer.Deserialize<HappyFoxHrIndex>(File.ReadAllText(IndexPath)) : null;

    public async Task<HappyFoxHrIndex> SyncAsync(HappyFoxApiCredentials credentials)
    {
        Directory.CreateDirectory(_root);
        var gate = new InventoryLock(IndexPath + ".lock", TimeSpan.FromMilliseconds(500), TimeSpan.FromMinutes(12));
        var lease = gate.Acquire() ?? throw new IOException("A HappyFox HR ticket sync is already in progress.");
        try
        {
            var previous = Load();
            var now = DateTimeOffset.UtcNow;
            var tickets = previous?.Tickets.ToDictionary(ticket => ticket.Number, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, HappyFoxHrTicket>(StringComparer.OrdinalIgnoreCase);

            var changed = await HappyFoxTicketApi.ReadHrTicketsAsync(credentials, previous?.CheckedAt).ConfigureAwait(false);
            foreach (var ticket in changed) tickets[ticket.Number] = ticket;
            var index = new HappyFoxHrIndex(now, tickets.Values.OrderByDescending(ticket => ticket.Created).ToArray());

            var queue = new NewHireRequestQueueStore(Path.Combine(_root, "new-hire-requests.json"));
            queue.SyncOpenHappyFoxPafs(index.OpenPafs);

            var temp = IndexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(index));
                File.Move(temp, IndexPath, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return index;
        }
        finally { gate.Release(lease); }
    }
}

public static partial class HappyFoxTicketApi
{
    private static readonly string[] HrSearches = ["PAF", "TERM", "\"Equipment or Facilities Form\"", "\"New Hire Equipment\""];
    private static readonly Regex TermSubject = new(@"^(?:(?:RE|FW|FWD|New ticket|Ticket created)\s*:\s*)*(?:TERM|TERMINATION)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PafSubject = new(@"\b(?:PAF|Personnel Action Form)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static async Task<IReadOnlyList<HappyFoxHrTicket>> ReadHrTicketsAsync(HappyFoxApiCredentials credentials, DateTimeOffset? since)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ticketByNumber = new Dictionary<string, HappyFoxHrTicket>(StringComparer.OrdinalIgnoreCase);
        foreach (var search in HrSearches)
        {
            var term = since is { } last
                ? FormattableString.Invariant($@"{search} last-modified-on-or-after:""{last.UtcDateTime.AddDays(-1):yyyy/MM/dd}""")
                : search;
            var query = Uri.EscapeDataString(term);
            for (var page = 1; ; page++)
            {
                var uri = new Uri(Endpoint, $"tickets/?status=_all&size=50&page={page}&q={query}");
                using var request = CreateRequest(credentials, HttpMethod.Get, uri);
                using var json = await ReadApiJsonAsync(Client, request, timeout.Token).ConfigureAwait(false);
                var root = json.RootElement;
                if (!root.TryGetProperty("page_info", out var info) || !info.TryGetProperty("page_count", out var count)
                    || !count.TryGetInt32(out var pages) || pages < 0 || pages > 1000
                    || !root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("HappyFox returned an invalid HR ticket search page.");

                foreach (var row in rows.EnumerateArray())
                    if (ParseHrTicket(row) is { } ticket)
                        ticketByNumber[ticket.Number] = ticket;

                if (page >= pages) break;
            }
        }
        return ticketByNumber.Values.ToArray();
    }

    internal static HappyFoxHrTicket? ParseHrTicket(JsonElement row)
    {
        var number = HappyFoxTicketImport.Normalize(Text(row, "display_id"));
        var subject = HappyFoxTicketImport.Title(Text(row, "subject"));
        if (AssetTicketEditsStore.StaffTicketUrl(number) is null || Time(row, "created_at") is not { } created) return null;
        if (row.TryGetProperty("merged_to", out var merged) && merged.ValueKind != JsonValueKind.Null) return null;
        var termination = TermSubject.IsMatch(subject);
        var status = NestedName(row, "status");
        var closed = row.TryGetProperty("status", out var state) && Text(state, "behavior").Equals("completed", StringComparison.OrdinalIgnoreCase);
        if (termination) return new(number, subject, status, created, true, closed);

        var text = Text(row, "first_message");
        if (!PafSubject.IsMatch(subject) && !NewHireFormParser.IsFormCandidate(subject, text)) return null;
        var html = "";
        if (row.TryGetProperty("updates", out var updates) && updates.ValueKind == JsonValueKind.Array)
        {
            foreach (var update in updates.EnumerateArray())
                if (Time(update, "timestamp") is { } at && at <= created
                    && update.TryGetProperty("message", out var body) && Text(body, "html") is { Length: > 0 } opening)
                { html = opening; break; }
        }
        var ticketSubject = $"{subject} #{number}";
        var draft = OnboardingTicketMatch.ParseForm(number, ticketSubject, html, text, created.LocalDateTime);
        if (draft is not null)
        {
            // Share the structured fields used to review and populate onboarding, not the original ticket body.
            var fields = new Dictionary<string, string>
            {
                ["Employee name"] = draft.EmployeeName, ["Supervisor"] = draft.Supervisor, ["Position type"] = draft.PositionType,
                ["Work location"] = draft.WorkLocation, ["Job title"] = draft.JobTitle, ["Program code"] = draft.ProgramCode
            };
            draft = draft with { FormFields = fields };
        }
        return new(number, subject, status, created, false, closed, draft);
    }
}
