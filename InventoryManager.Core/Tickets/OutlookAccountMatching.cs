namespace InventoryManager.Core.Tickets;

public static class OutlookAccountMatching
{
    public static bool SameStore(string? first,string? second,Func<string,string,bool> compareEntryIds)
    {
        if(string.IsNullOrWhiteSpace(first)||string.IsNullOrWhiteSpace(second))return false;
        return string.Equals(first,second,StringComparison.OrdinalIgnoreCase)||compareEntryIds(first,second);
    }
}