using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManager.Core.Persistence;

namespace InventoryManager.Core.Offboarding;

public static class OffboardingQueueStates
{
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string NeedsReview = "Needs review";
    public const string AccountsVerified = "Accounts verified";
    public const string Cancelled = "Cancelled";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    { Queued, Running, NeedsReview, AccountsVerified, Cancelled };
}

public sealed class OffboardingQueueEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Username { get; set; } = "";
    public string UserSid { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Ticket { get; set; } = "";
    public string State { get; set; } = OffboardingQueueStates.Queued;
    /// <summary>Who queued the person. Set once when the entry is added and never changed afterwards.</summary>
    public string AddedBy { get; set; } = "";
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
    public string ClaimToken { get; set; } = "";
    public string ClaimedBy { get; set; } = "";
    public string ResultPath { get; set; } = "";
    public string Detail { get; set; } = "";
}

/// <summary>Shared person queue, independent of devices and scheduled offboarding.
/// Running entries never expire or replay automatically; interrupted work requires review
/// (<see cref="MarkInterrupted"/>), and only a person's reviewed entry can be requeued.</summary>
public sealed partial class OffboardingQueueStore(string path)
{
    private readonly InventoryLock _lock = new(path + ".lock");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>A domain user SID: S-1-5-21-a-b-c-RID (all numeric).</summary>
    [GeneratedRegex(@"^S-1-5-21-\d{1,10}-\d{1,10}-\d{1,10}-\d{1,10}$")]
    private static partial Regex DomainSidPattern();

    public static bool IsValidDomainSid(string? sid) => sid is not null && DomainSidPattern().IsMatch(sid);

    public IReadOnlyList<OffboardingQueueEntry> Load()
    {
        if (!File.Exists(path)) return [];
        var json = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("Offboarding queue is empty or damaged; preserve the file for review.");
        var entries = JsonSerializer.Deserialize<List<OffboardingQueueEntry>>(json.TrimStart('﻿'), Options)
            ?? throw new InvalidDataException("Offboarding queue is unreadable; preserve it for review.");
        Validate(entries);
        return entries;
    }

    /// <summary>Rejects a queue whose shape can't be trusted (duplicate or missing ids, unknown states, a
    /// Running entry with no claim, a bad SID) - the file is left exactly as it is for review.</summary>
    private static void Validate(List<OffboardingQueueEntry> entries)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e is null) throw new InvalidDataException("Offboarding queue contains an empty entry; preserve the file for review.");
            if (string.IsNullOrWhiteSpace(e.Id) || !ids.Add(e.Id))
                throw new InvalidDataException("Offboarding queue has a missing or duplicate entry id; preserve the file for review.");
            if (!OffboardingQueueStates.All.Contains(e.State ?? ""))
                throw new InvalidDataException($"Offboarding queue entry '{e.Id}' has an unknown state; preserve the file for review.");
            if (string.IsNullOrWhiteSpace(e.Username) || !IsValidDomainSid(e.UserSid))
                throw new InvalidDataException($"Offboarding queue entry '{e.Id}' has no valid AD identity; preserve the file for review.");
            if (e.State == OffboardingQueueStates.Running && string.IsNullOrWhiteSpace(e.ClaimToken))
                throw new InvalidDataException($"Offboarding queue entry '{e.Id}' is Running without a claim; preserve the file for review.");
        }
    }

    private T Update<T>(Func<List<OffboardingQueueEntry>, T> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var handle = _lock.Acquire() ?? throw new IOException("Offboarding queue is busy. Try again.");
        try
        {
            var entries = Load().ToList();
            var result = change(entries);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(entries, Options));
            File.Move(temporary, path, overwrite: true);
            return result;
        }
        finally { _lock.Release(handle); }
    }

    private static bool IsActive(OffboardingQueueEntry e) =>
        e.State != OffboardingQueueStates.Cancelled && e.State != OffboardingQueueStates.AccountsVerified;

    public int Add(IEnumerable<OffboardingQueueEntry> entries) => Update(all =>
    {
        var incoming = entries.ToList();
        foreach (var e in incoming)
            if (string.IsNullOrWhiteSpace(e.Username) || !IsValidDomainSid(e.UserSid)
                || string.IsNullOrWhiteSpace(e.Ticket) || string.IsNullOrWhiteSpace(e.AddedBy))
                throw new InvalidOperationException("Each queued person requires a valid AD identity (domain SID), ticket and operator.");
        var added = 0;
        foreach (var e in incoming)
        {
            e.Ticket = Tickets.TicketReference.Normalize(e.Ticket);
            if (all.Any(x => IsActive(x)
                && (string.Equals(x.UserSid, e.UserSid, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Username, e.Username, StringComparison.OrdinalIgnoreCase)))) continue;
            e.Id = Guid.NewGuid().ToString("N"); e.State = OffboardingQueueStates.Queued;
            e.ClaimToken = ""; e.ClaimedBy = ""; e.ResultPath = ""; e.Detail = "";
            e.AddedAtUtc = DateTime.UtcNow;
            all.Add(e); added++;
        }
        return added;
    });

    public OffboardingQueueEntry? Claim(string id, string actor) => Update(all =>
    {
        var e = all.FirstOrDefault(x => x.Id == id && x.State == OffboardingQueueStates.Queued);
        if (e is null) return null;
        if (string.IsNullOrWhiteSpace(actor)) throw new InvalidOperationException("Sign in before processing the queue.");
        e.State = OffboardingQueueStates.Running; e.ClaimedBy = actor; e.ClaimToken = Guid.NewGuid().ToString("N");
        return e;
    });

    public bool Complete(string id, string token, bool verified, string resultPath, string detail) => Update(all =>
    {
        if (string.IsNullOrEmpty(token)) return false;
        var e = all.FirstOrDefault(x => x.Id == id && x.State == OffboardingQueueStates.Running && x.ClaimToken == token);
        if (e is null) return false;
        e.State = verified ? OffboardingQueueStates.AccountsVerified : OffboardingQueueStates.NeedsReview;
        e.ResultPath = resultPath; e.Detail = detail;
        return true;
    });

    /// <summary>
    /// Manual recovery for a run that was interrupted (the app closed or crashed while the offboarding
    /// window was open, so the entry is stuck at Running). Moves it to Needs review and CLEARS the claim,
    /// so a late completion from the original window can never overwrite the reviewed state. It never
    /// replays anything - the admin reviews the saved run first, then explicitly requeues.
    /// </summary>
    public bool MarkInterrupted(string id, string reviewer, string detail) => Update(all =>
    {
        if (string.IsNullOrWhiteSpace(reviewer)) throw new InvalidOperationException("Sign in before reviewing an interrupted run.");
        var e = all.FirstOrDefault(x => x.Id == id && x.State == OffboardingQueueStates.Running);
        if (e is null) return false;
        e.State = OffboardingQueueStates.NeedsReview; e.ClaimToken = "";
        e.Detail = $"Interrupted run (claimed by {e.ClaimedBy}) marked for review by {reviewer}. {detail}".Trim();
        return true;
    });

    public bool Retry(string id) => Update(all =>
    {
        var e = all.FirstOrDefault(x => x.Id == id && x.State == OffboardingQueueStates.NeedsReview);
        if (e is null) return false;
        e.State = OffboardingQueueStates.Queued; e.ClaimToken = ""; e.ClaimedBy = ""; return true;
    });

    /// <summary>
    /// Removes finished entries from the shared queue file for good: "Accounts verified" and the ones already removed
    /// ("Cancelled"). Queued, Running and Needs review entries are never touched. Returns the entries that were removed
    /// (so the caller can audit them). What was done to each person stays in the Security Log and the run logs.
    /// </summary>
    public IReadOnlyList<OffboardingQueueEntry> ClearFinished() => Update(all =>
    {
        var removed = all.Where(e => e.State == OffboardingQueueStates.AccountsVerified || e.State == OffboardingQueueStates.Cancelled).ToList();
        all.RemoveAll(e => removed.Contains(e));
        return (IReadOnlyList<OffboardingQueueEntry>)removed;
    });

    /// <summary>
    /// Empties the queue except entries that are Running right now (someone's window is open for them - hand those to
    /// review first if the window is gone). Includes people still Queued or Needs review, so callers must confirm.
    /// </summary>
    public IReadOnlyList<OffboardingQueueEntry> ClearAllExceptRunning() => Update(all =>
    {
        var removed = all.Where(e => e.State != OffboardingQueueStates.Running).ToList();
        all.RemoveAll(e => removed.Contains(e));
        return (IReadOnlyList<OffboardingQueueEntry>)removed;
    });

    public bool Cancel(string id) => Update(all =>
    {
        var e = all.FirstOrDefault(x => x.Id == id && (x.State == OffboardingQueueStates.Queued || x.State == OffboardingQueueStates.NeedsReview));
        if (e is null) return false;
        e.State = OffboardingQueueStates.Cancelled; return true;
    });
}
