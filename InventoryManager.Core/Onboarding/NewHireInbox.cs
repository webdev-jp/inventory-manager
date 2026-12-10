using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
using System.Text.Json.Serialization;

namespace InventoryManager.Core.Onboarding;

public sealed record NewHireRequestDraft(
    string Id,
    string MessageKey,
    string Subject,
    string Sender,
    DateTime ReceivedUtc,
    DateTime ImportedUtc,
    string Status,
    string EmployeeName,
    string Supervisor,
    string PositionType,
    string WorkLocation,
    string JobTitle,
    string ProgramCode,
    IReadOnlyDictionary<string, string> FormFields,
    DateTime? ProcessedUtc=null,string ProcessedBy="")
{
    [JsonIgnore] public string QueueLabel => string.IsNullOrWhiteSpace(EmployeeName) ? Subject : EmployeeName;
}

public sealed class NewHireRequestQueueStore(string filePath)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly InventoryLock _lock = new(filePath + ".lock");

    public DateTime LastWriteUtc => File.GetLastWriteTimeUtc(filePath);

    public IReadOnlyList<NewHireRequestDraft> GetAll()
    {
        if (!File.Exists(filePath)) return [];
        return JsonSerializer.Deserialize<List<NewHireRequestDraft>>(File.ReadAllText(filePath)) ?? [];
    }

    public IReadOnlyList<NewHireRequestDraft> AddNew(IEnumerable<NewHireRequestDraft> candidates)
    {
        var additions = new List<NewHireRequestDraft>();
        WithLock(items =>
        {
            var seen = items.Select(x => x.MessageKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tickets = items.Select(TicketKey).Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
            var forms = items.Select(FormKey).ToHashSet(StringComparer.Ordinal);
            var knownNames = items.Select(x => Normalize(x.EmployeeName))
                .Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
            foreach (var item in candidates)
            {
                var ticket = TicketKey(item);
                var form = FormKey(item);
                var name = Normalize(item.EmployeeName);
                if (seen.Contains(item.MessageKey) || (ticket.Length > 0 && tickets.Contains(ticket))
                    || forms.Contains(form) || (name.Length > 0 && knownNames.Contains(name))) continue;
                seen.Add(item.MessageKey);
                if (ticket.Length > 0) tickets.Add(ticket);
                forms.Add(form);
                if (name.Length > 0) knownNames.Add(name);
                items.Add(item);
                additions.Add(item);
            }
            return additions.Count > 0;
        });
        return additions;
    }

    public void SyncOpenHappyFoxPafs(IEnumerable<HappyFoxHrTicket> openPafs)
    {
        WithLock(items =>
        {
            var byTicket = items.Select((item, index) => (Number: TicketKey(item), Index: index))
                .Where(row => row.Number.Length > 0).GroupBy(row => row.Number, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Index, StringComparer.OrdinalIgnoreCase);
            var changed = false;
            foreach (var ticket in openPafs.Where(ticket => !ticket.IsTermination && !ticket.IsClosed).DistinctBy(ticket => ticket.Number))
            {
                var key = "happyfox-onboarding-" + ticket.Number;
                if (byTicket.TryGetValue(ticket.Number, out var index))
                {
                    var existing = items[index];
                    if (existing.Status != "Pending") continue;
                    if (ticket.Form is { } updated && string.IsNullOrWhiteSpace(existing.EmployeeName))
                    {
                        items[index] = updated with { Id = existing.Id, MessageKey = key, ImportedUtc = existing.ImportedUtc };
                        changed = true;
                    }
                    else if (existing.MessageKey != key)
                    {
                        items[index] = existing with { MessageKey = key };
                        changed = true;
                    }
                    continue;
                }

                var draft = ticket.Form ?? new NewHireRequestDraft(Guid.NewGuid().ToString("N"), key,
                    $"{ticket.Subject} #{ticket.Number}", "HappyFox API", ticket.Created.UtcDateTime, DateTime.UtcNow,
                    "Pending", "", "", "", "", "", "", new Dictionary<string, string>());
                items.Add(draft with { MessageKey = key });
                changed = true;
            }
            return changed;
        });
    }

    private static string Normalize(string value) => Regex.Replace(
        value.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant(), @"\s+", " ");

    // HappyFox sends different message IDs to different recipients for the same ticket.
    private static string TicketKey(NewHireRequestDraft item)
    {
        var reference = OnboardingTicketMatch.ReferenceFromSubject(item.Subject);
        if (reference.Length > 0) return reference;
        var match = Regex.Match(item.Subject, @"#IT0*(\d+)\b", RegexOptions.IgnoreCase);
        return match.Success ? Tickets.TicketReference.Normalize(match.Groups[1].Value) : "";
    }

    // Form content is independent of mailbox, message timestamps, and email wrappers.
    private static string FormKey(NewHireRequestDraft item)
    {
        var fields = item.FormFields.Select(x => new[] { Normalize(x.Key), Normalize(x.Value) })
            .OrderBy(x => x[0], StringComparer.Ordinal).ThenBy(x => x[1], StringComparer.Ordinal).ToArray();
        var content = JsonSerializer.Serialize(new { Name = Normalize(item.EmployeeName), Fields = fields });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    public void SetStatus(string id, string status,string actor="")
    {
        if (status is not ("Pending" or "Completed" or "Dismissed"))
            throw new ArgumentOutOfRangeException(nameof(status));
        WithLock(items =>
        {
            var index = items.FindIndex(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (index < 0) throw new InvalidOperationException("This new-hire request no longer exists. Refresh the queue.");
            var selected=items[index];var at=DateTime.UtcNow;
            items[index] = selected with { Status=status,ProcessedUtc=status=="Pending"?selected.ProcessedUtc:at,ProcessedBy=status=="Pending"?selected.ProcessedBy:actor };
            // Completing one employee also archives any duplicate pending copies
            // already present from older scans. The history itself is retained.
            if (status is "Completed" or "Dismissed")
            {
                var ticket = TicketKey(selected);
                var name = Normalize(selected.EmployeeName);
                var isHappyFox = selected.MessageKey.StartsWith("happyfox-onboarding-", StringComparison.OrdinalIgnoreCase);
                for (var i = 0; i < items.Count; i++)
                {
                    var other = items[i];
                    if (i == index || other.Status != "Pending") continue;
                    var sameTicket = ticket.Length > 0 && string.Equals(ticket, TicketKey(other), StringComparison.OrdinalIgnoreCase);
                    var sameLegacyName = !isHappyFox && !other.MessageKey.StartsWith("happyfox-onboarding-", StringComparison.OrdinalIgnoreCase)
                        && name.Length > 0 && name == Normalize(other.EmployeeName);
                    if (sameTicket || sameLegacyName)
                        items[i] = other with { Status = status, ProcessedUtc = at, ProcessedBy = actor };
                }
            }
            return true;
        });
    }

    private void WithLock(Func<List<NewHireRequestDraft>, bool> update)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? ".");
        var handle = _lock.Acquire() ?? throw new IOException("The new-hire queue is currently locked by another Inventory Manager session. Try again shortly.");
        try
        {
            var items = File.Exists(filePath)
                ? JsonSerializer.Deserialize<List<NewHireRequestDraft>>(File.ReadAllText(filePath)) ?? []
                : [];
            if (!update(items)) return;
            var temporaryPath = filePath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(items, JsonOptions));
            File.Move(temporaryPath, filePath, overwrite: true);
        }
        finally
        {
            _lock.Release(handle);
        }
    }
}

public sealed record OutlookFolderWatchSettings(string EntryId, string StoreId, string FolderPath, DateTime MonitoringSinceUtc, DateTime LastScannedUtc);

public sealed class OutlookFolderWatchSettingsStore(string filePath)
{
    public OutlookFolderWatchSettings? Load()
    {
        if (!File.Exists(filePath)) return null;
        return JsonSerializer.Deserialize<OutlookFolderWatchSettings>(File.ReadAllText(filePath));
    }

    public void Save(OutlookFolderWatchSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? ".");
        var temp = filePath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, filePath, overwrite: true);
    }
}

public static class NewHireFormParser
{
    public const string FormTitle = "Contoso New Hire Equipment/Facilities";
    public const string CurrentFormTitle = "Equipment or Facilities Form";
    public static bool IsFormCandidate(params string[] sources)=>sources.Any(source=>
        source.Contains(FormTitle,StringComparison.OrdinalIgnoreCase)||source.Contains(CurrentFormTitle,StringComparison.OrdinalIgnoreCase));

    public static bool TryParse(string subject, string htmlBody, string textBody, string sender,
        DateTime receivedLocal, string messageKey, out NewHireRequestDraft? request)
    {
        request = null;
        var source = string.IsNullOrWhiteSpace(htmlBody) ? textBody : htmlBody;
        if (!IsFormCandidate(subject,source,textBody))
            return false;

        var fields = ParseFields(source);
        if (fields.Count == 0) fields = ParseFields(textBody);
        var employeeName = Find(fields, "Name of employee", "Employee name", "Name");
        if (string.IsNullOrWhiteSpace(employeeName)) return false;

        var nameParts = employeeName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var receivedUtc = DateTime.SpecifyKind(receivedLocal, DateTimeKind.Local).ToUniversalTime();
        request = new NewHireRequestDraft(
            Id: Guid.NewGuid().ToString("N"), MessageKey: messageKey, Subject: subject, Sender: sender,
            ReceivedUtc: receivedUtc, ImportedUtc: DateTime.UtcNow, Status: "Pending",
            EmployeeName: employeeName,
            Supervisor: Find(fields, "Supervisor of employee", "Supervisor"),
            PositionType: Find(fields, "Position type"),
            WorkLocation: Find(fields, "Work location check all that apply", "Work location"),
            JobTitle: Find(fields, "1. Position Title", "Position Title", "Job Title"),
            ProgramCode: Find(fields, "1. Program Code", "Program Code"),
            FormFields: fields);
        return true;
    }

    private static Dictionary<string, string> ParseFields(string source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(source)) return result;
        foreach (Match row in Regex.Matches(source, @"<tr\b[^>]*>(.*?)</tr\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var cells = Regex.Matches(row.Groups[1].Value, @"<(?:td|th)\b[^>]*>(.*?)</(?:td|th)\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
                .Select(m => Clean(m.Groups[1].Value)).Where(x => x.Length > 0).ToList();
            if (cells.Count >= 2) Put(result, cells[0], string.Join("; ", cells.Skip(1)));
        }
        if (result.Count > 0) return result;

        var plain = Regex.Replace(source, @"<(?:br\b[^>]*|/(?:p|div|li)\s*)>", "\n", RegexOptions.IgnoreCase);
        foreach (var raw in plain.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = Clean(raw);
            var separator = line.IndexOf(':');
            if (separator > 0 && separator < 100) Put(result, line[..separator], line[(separator + 1)..]);
        }
        return result;
    }

    private static string Clean(string html)
    {
        var text = Regex.Replace(html, @"<(br|/p|/div|/li)\b[^>]*>", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ').Replace("•", " ");
        return Regex.Replace(text, @"\s+", " ").Trim().Trim('*', ' ', ':');
    }

    private static void Put(Dictionary<string, string> fields, string label, string value)
    {
        var key = Regex.Replace(Clean(label), @"\s+", " ").Trim();
        if (key.Length > 0 && value.Length > 0) fields[key] = Clean(value);
    }

    private static string Find(IReadOnlyDictionary<string, string> fields, params string[] labels)
    {
        static string Normalize(string value) => Regex.Replace(value.ToLowerInvariant(), @"[^a-z0-9]", "");
        var aliases = labels.Select(Normalize).ToHashSet(StringComparer.Ordinal);
        return fields.FirstOrDefault(pair => aliases.Contains(Normalize(pair.Key))).Value ?? "";
    }
}

/// <summary>Reads only a configured Classic Outlook folder. The caller controls cadence; all AD changes remain behind the existing onboarding wizard.</summary>
public static class ClassicOutlookNewHireReader
{
    private const string InternetMessageIdProperty = "http://schemas.microsoft.com/mapi/proptag/0x1035001F";

    public static (string EntryId, string StoreId, string FolderPath)? PickFolder()
    {
        dynamic? outlook = null, session = null, folder = null;
        try
        {
            outlook = CreateOutlook();
            session = outlook.GetNamespace("MAPI");
            folder = session.PickFolder();
            if (folder is null) return null;
            return ((string)folder.EntryID, (string)folder.StoreID, (string)folder.FolderPath);
        }
        finally { Release(folder); Release(session); Release(outlook); }
    }

    public static Task<IReadOnlyList<NewHireRequestDraft>> ScanAsync(OutlookFolderWatchSettings settings, bool scanEntireFolder = false)
    {
        var completion = new TaskCompletionSource<IReadOnlyList<NewHireRequestDraft>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(Scan(settings, scanEntireFolder)); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Inventory Manager Outlook form scan" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static IReadOnlyList<NewHireRequestDraft> Scan(OutlookFolderWatchSettings settings, bool scanEntireFolder)
    {
        dynamic? outlook = null, session = null, folder = null, items = null;
        var found = new List<NewHireRequestDraft>();
        try
        {
            outlook = CreateOutlook();
            session = outlook.GetNamespace("MAPI");
            folder = session.GetFolderFromID(settings.EntryId, settings.StoreId);
            items = folder.Items;
            items.Sort("[ReceivedTime]", true);
            var cutoff = scanEntireFolder
                ? DateTime.MinValue
                : settings.LastScannedUtc > settings.MonitoringSinceUtc ? settings.LastScannedUtc.AddMinutes(-5) : settings.MonitoringSinceUtc;
            var count = (int)items.Count;
            var scanLimit = scanEntireFolder ? count : Math.Min(count, 1000);
            for (var index = 1; index <= scanLimit; index++)
            {
                dynamic? mail = null;
                try
                {
                    mail = items.Item(index);
                    if ((int)mail.Class != 43) continue;
                    var received = (DateTime)mail.ReceivedTime;
                    var receivedUtc = DateTime.SpecifyKind(received, DateTimeKind.Local).ToUniversalTime();
                    if (receivedUtc < cutoff) break;
                    var subject = (string)(mail.Subject ?? "");
                    var html = (string)(mail.HTMLBody ?? "");
                    var body = (string)(mail.Body ?? "");
                    var sender = (string)(mail.SenderEmailAddress ?? "");
                    if (!NewHireFormParser.IsFormCandidate(subject,html,body)) continue;
                    var key = TryGetMessageId(mail) ?? HashMessage(sender, subject, receivedUtc, html.Length > 0 ? html : body);
                    NewHireRequestDraft? draft;
                    if (NewHireFormParser.TryParse(subject, html, body, sender, received, key, out draft) && draft is not null)
                        found.Add(draft!);
                }
                finally { Release(mail); }
            }
            return found;
        }
        finally { Release(items); Release(folder); Release(session); Release(outlook); }
    }

    internal static dynamic CreateOutlook()
    {
        OperatorProcessIdentity.AssertCurrent();
        // COM can reconnect to a running Outlook instance. Refuse another account's instance
        // instead of silently reading the desktop user's mailbox from a different Windows session.
        try
        {
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("OUTLOOK"))
                using (process)
                    OperatorProcessIdentity.RequireMatch(OperatorProcessIdentity.ExpectedSid, OperatorProcessIdentity.GetProcessSid(process.Id));
        }
        catch { throw new InvalidOperationException("Outlook is running under another Windows account, or its identity could not be verified. Open Classic Outlook under the same Windows account that started Inventory Manager."); }
        var type = Type.GetTypeFromProgID("Outlook.Application")
            ?? throw new InvalidOperationException("Classic Outlook is not installed or registered on this computer.");
        dynamic outlook = Activator.CreateInstance(type) ?? throw new InvalidOperationException("Could not connect to Classic Outlook.");
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName("OUTLOOK");
            if (processes.Length == 0) throw new InvalidOperationException("Could not verify Outlook's Windows identity. Configure Classic Outlook in the Windows profile.");
            foreach (var process in processes)
                using (process) OperatorProcessIdentity.RequireMatch(OperatorProcessIdentity.ExpectedSid, OperatorProcessIdentity.GetProcessSid(process.Id));
            return outlook;
        }
        catch { Release(outlook); throw new InvalidOperationException("Outlook must run under the same Windows account. Configure the mailbox in that Windows profile."); }
    }

    private static string? TryGetMessageId(dynamic mail)
    {
        dynamic? accessor = null;
        try
        {
            accessor = mail.PropertyAccessor;
            return (string?)accessor.GetProperty(InternetMessageIdProperty);
        }
        catch { return null; }
        finally { Release(accessor); }
    }

    private static string HashMessage(string sender, string subject, DateTime receivedUtc, string body)
    {
        var input = $"{sender}\n{subject}\n{receivedUtc:O}\n{body}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    internal static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            try { Marshal.FinalReleaseComObject(value); } catch { }
        }
    }
}
