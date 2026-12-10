using System.Text.Json;
namespace InventoryManager.Core.Tickets;

public static class TicketEmailPause
{
    public static void ThrowIfPaused(string queuePath,string target="")
    {
        var root=Path.GetDirectoryName(Path.GetFullPath(queuePath))!;
        try { using var pause=File.OpenRead(Path.Combine(root,"ticket-emails.paused")); }
        catch(FileNotFoundException) { CheckTarget(root,target);return; }
        throw new InvalidOperationException("Ticket emails are paused. Review the message before the administrator resumes sending. No email was submitted.");
    }
    private static void CheckTarget(string root,string target)
    {
        string json;
        try {json=File.ReadAllText(Path.Combine(root,"ticket-email-suppressed-users.json"));}
        catch(FileNotFoundException){return;}
        var targets=JsonSerializer.Deserialize<string[]>(json)??throw new InvalidDataException("Email suppression list is unreadable; sending was stopped.");
        if(targets.Contains(target,StringComparer.OrdinalIgnoreCase))throw new InvalidOperationException("Ticket emails for this user are cancelled by the administrator. No email was submitted.");
    }
}