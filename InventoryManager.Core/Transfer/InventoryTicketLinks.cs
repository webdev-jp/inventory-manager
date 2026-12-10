using System.Text.Json;
using System.Text.Json.Nodes;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Transfer;

public sealed record InventoryTicketReference(string Ticket, string LinkedBy, DateTime LinkedAtUtc);

public static class InventoryTicketLinks
{
    public static IReadOnlyList<InventoryTicketReference> Get(InventoryItem item)
    {
        var metadata = string.IsNullOrWhiteSpace(item["AssetDetails"]) ? new JsonObject() : JsonNode.Parse(item["AssetDetails"])!.AsObject();
        return metadata["LinkedTickets"]?.Deserialize<List<InventoryTicketReference>>() ?? [];
    }
    public static string Display(InventoryItem item)
    {
        try
        {
            var tickets = Get(item).Select(t => InventoryManager.Core.Tickets.TicketRequirement.Display(t.Ticket)).ToList();
            if (LoanerAssignment.Get(item) is { } loan) tickets.Insert(0, InventoryManager.Core.Tickets.TicketRequirement.Display(loan.Ticket));
            return string.Join(", ", tickets.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        catch { return "Ticket details unreadable"; }
    }
    public static void Add(InventoryItem item, string ticket, string actor)
    {
        ticket = LoanerTicketMessage.Ticket(ticket);
        if (string.IsNullOrWhiteSpace(actor)) throw new InvalidOperationException("Sign in before linking tickets.");
        var metadata = string.IsNullOrWhiteSpace(item["AssetDetails"]) ? new JsonObject() : JsonNode.Parse(item["AssetDetails"])!.AsObject();
        var links = Get(item).ToList();
        if (!links.Any(t => LoanerTicketMessage.SameTicket(t.Ticket, ticket))) links.Add(new(ticket, actor, DateTime.UtcNow));
        metadata["LinkedTickets"] = JsonSerializer.SerializeToNode(links);
        item["AssetDetails"] = metadata.ToJsonString();
    }
    public static void AddExistingReference(InventoryItem item,string value,string actor)
    {
        string ticket;
        try{ticket=LoanerTicketMessage.Ticket(value);}catch(ArgumentException){return;}
        Add(item,ticket,actor);
    }
}
