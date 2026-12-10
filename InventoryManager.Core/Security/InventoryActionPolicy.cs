using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Security;

public enum RestrictedInventoryAction { DeleteItem, CheckAd, AdSyncExclusion, MarkServer, ClearAssignment, TicketEmailUpdates }

public static class InventoryActionPolicy
{
    public static bool CanUseHappyFoxTicketTools(string? actor, bool basicView = false) =>
        !basicView && string.Equals(actor?.Trim(), "suexampleowner", StringComparison.OrdinalIgnoreCase);

    public static bool CanAccessTicketUpdate(string? viewer, TicketUpdate update, bool basicView = false) =>
        (!update.CreateViaHappyFox && !update.HappyFoxStatusPending && !OnBehalfTicket.IsRequest(update)
            && update.Action != AssetTicketComment.Action) || CanUseHappyFoxTicketTools(viewer, basicView);

    public static bool CanViewTicketEmailUpdate(string? viewer,string? actor,bool basicView=false) =>
        !string.IsNullOrWhiteSpace(viewer)&&((!basicView&&viewer.Trim().Equals("suexampleowner",StringComparison.OrdinalIgnoreCase))
            ||viewer.Trim().Equals(actor?.Trim(),StringComparison.OrdinalIgnoreCase));
    public static bool CanExecute(string? actor, RestrictedInventoryAction action, bool basicView = false)
    {
        if (string.IsNullOrWhiteSpace(actor)) return false;
        var name = actor.Trim();
        if(basicView && name.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase))name="basic-su";
        var owner = name.Equals("suexampleowner", StringComparison.OrdinalIgnoreCase);
        return action switch
        {
            RestrictedInventoryAction.DeleteItem or RestrictedInventoryAction.CheckAd => owner
                || name.Equals("suexampletech3", StringComparison.OrdinalIgnoreCase)
                || name.Equals("suexampletech4", StringComparison.OrdinalIgnoreCase),
            RestrictedInventoryAction.AdSyncExclusion or RestrictedInventoryAction.MarkServer => owner,
            RestrictedInventoryAction.ClearAssignment => true,
            RestrictedInventoryAction.TicketEmailUpdates => owner||name.Equals("suexampletech3",StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }
}
