using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Ad;

public sealed record SuccessfulProfileRepair(ProfileRepairPlan Plan, DateTimeOffset CompletedAt, string Summary)
{
    public string TicketUpdateId => "profile-repair-" + Plan.RunId;
    public bool SkippedTicket => TicketRequirement.IsBypass(Plan.Ticket);

    public TicketUpdate CreateTicket(string actor, string machine)
    {
        ProfileRepairPolicy.CheckOwner(actor);
        if (!SkippedTicket || !actor.Equals(Plan.Actor, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This repair already specified a ticket. See Ticket email updates for its status.");
        return new(TicketUpdateId, actor, Plan.Username, "Microsoft 365 profile repair completed",
            Summary, "", CompletedAt, "Pending", CreateNew: true, Machine: machine);
    }
}

public static class ProfileRepairHistory
{
    public static SuccessfulProfileRepair? ReadRun(string folder, string actor)
    {
        ProfileRepairPolicy.CheckOwner(actor);
        if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out _)) return null;
        var resultPath = Path.Combine(folder, "result.json");
        if (!File.Exists(resultPath)) return null;
        var plan = JsonSerializer.Deserialize<ProfileRepairPlan>(File.ReadAllText(Path.Combine(folder, "plan.json")));
        if (plan is null || plan.RunId != Path.GetFileName(folder) ||
            !actor.Equals(plan.Actor, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(plan.Username) || string.IsNullOrWhiteSpace(plan.UserPrincipalName) ||
            string.IsNullOrWhiteSpace(plan.ExpectedSid) || plan.RequestedUtc == default)
            throw new InvalidDataException("Repair plan does not identify the selected run and operator.");
        var result = ProfileRepairPolicy.ReadResult(File.ReadAllText(resultPath), plan, DateTimeOffset.UtcNow);
        if (result.Status != "Verified") return null;

        // Legacy results include checked settings that were already correct. Use both
        // Exchange snapshots to distinguish actual changes from verified settings.
        JsonElement before = default, after = default;
        var journal = Path.Combine(folder, "actions.jsonl");
        if (File.Exists(journal))
        {
            foreach (var line in File.ReadLines(journal))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var entry = doc.RootElement;
                if (entry.GetProperty("RunId").GetString() != plan.RunId ||
                    entry.GetProperty("ExpectedSid").GetString() != plan.ExpectedSid)
                    throw new InvalidDataException("The repair journal identifies a different run or account.");
                if (entry.GetProperty("State").GetString() != "Read") continue;
                switch (entry.GetProperty("Action").GetString())
                {
                    case "Scan": before = entry.GetProperty("Detail").Clone(); break;
                    case "After": after = entry.GetProperty("Detail").Clone(); break;
                }
            }
        }

        var changed = new List<string>();
        var verified = new List<string>();
        foreach (var step in result.Steps)
        {
            var wasCorrect = InDesiredState(step.Action, before);
            var isCorrect = InDesiredState(step.Action, after);
            if (isCorrect == false) throw new InvalidDataException("The final mailbox settings disagree with the verified repair result.");
            (wasCorrect == false && isCorrect == true ? changed : verified).Add(Outcome(step.Action));
        }
        var lines = new List<string> { $"Microsoft 365 profile repair completed for {plan.UserPrincipalName}." };
        void Section(string label, List<string> items)
        {
            if (items.Count == 0) return;
            lines.Add("");
            lines.Add(label);
            lines.AddRange(items.Select(item => "• " + item));
        }
        Section("Changes verified in Exchange", changed);
        Section("Additional settings verified in Exchange", verified);
        return new(plan, result.VerifiedAtUtc, string.Join("\r\n", lines));
    }

    private static bool? InDesiredState(string action, JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object) return null;
        bool? Flag(string name) => snapshot.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.False or JsonValueKind.True ? v.GetBoolean() : null;
        string? Value(string name) => snapshot.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return action switch
        {
            "ShowInAddressLists" => !Flag("Hidden"),
            "EnableOWA" => Flag("OWA"),
            "EnableActiveSync" => Flag("ActiveSync"),
            "EnableMAPI" => Flag("MAPI"),
            "ClearForwarding" when Value("ForwardingAddress") is {} a && Value("ForwardingSmtpAddress") is {} s
                && Flag("DeliverAndForward") is {} deliver => a.Length == 0 && s.Length == 0 && !deliver,
            "DisableAutoReply" when Value("AutoReply") is {} reply => reply == "Disabled",
            "ConvertRegular" when Value("MailboxType") is {} type => type == "UserMailbox",
            _ => null
        };
    }

    private static string Outcome(string action) => action switch
    {
        "ShowInAddressLists" => "Mailbox visible in address lists",
        "EnableOWA" => "Outlook on the web enabled",
        "EnableActiveSync" => "Mobile ActiveSync enabled",
        "EnableMAPI" => "Outlook desktop access enabled",
        "ClearForwarding" => "Mailbox forwarding off",
        "DisableAutoReply" => "Automatic replies off",
        "ConvertRegular" => "Regular user mailbox",
        _ => throw new InvalidDataException("Unrecognized mailbox repair setting.")
    };
}
