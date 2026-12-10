namespace InventoryManager.App;

internal static class MenuLayout
{
    internal static void CleanSeparators(ToolStripItemCollection items)
    {
        var hasPreviousItem=false;
        ToolStripSeparator? pending=null;
        foreach(ToolStripItem item in items)
        {
            if(item is ToolStripSeparator separator)
            {
                separator.Available=false;
                if(hasPreviousItem)pending??=separator;
            }
            else if(item.Available)
            {
                if(pending is not null){pending.Available=true;pending=null;}
                hasPreviousItem=true;
            }
        }
    }
}
