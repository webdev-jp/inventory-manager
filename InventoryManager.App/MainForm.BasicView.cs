using InventoryManager.Core.Security;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private bool _basicSuView;
    private string? _fullViewTitle;
    private readonly List<ToolStripItem> _ownerViewItems=[];
    private readonly List<Control> _ownerViewControls=[];
    private readonly List<(ToolStripItem Item,RestrictedInventoryAction Action)> _restrictedViewItems=[];
    private readonly List<(Control Control,RestrictedInventoryAction Action)> _restrictedViewControls=[];
    private readonly List<(ComboBox Combo,IReadOnlyList<MoveTarget> Targets)> _viewMoveLists=[];

    private bool CanShowAction(RestrictedInventoryAction action)=>InventoryActionPolicy.CanExecute(_suUsername,action,_basicSuView);
    private ToolStripMenuItem OwnerMenu(string text)
    {
        var item=new ToolStripMenuItem(text){Visible=OwnerToolsVisible};
        _ownerViewItems.Add(item);
        return item;
    }
    private ToolStripMenuItem RestrictedMenu(string text,RestrictedInventoryAction action)
    {
        var item=new ToolStripMenuItem(text){Visible=CanShowAction(action)};
        _restrictedViewItems.Add((item,action));
        return item;
    }
    private void AddBasicViewOption(MenuStrip menu)
    {
        if(!_suUsername.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase))return;
        var view=new ToolStripMenuItem("View");
        var basic=new ToolStripMenuItem("Basic SU view"){CheckOnClick=true,
            ToolTipText="Preview standard technician options. Actions still run and are logged under your signed-in account."};
        basic.CheckedChanged+=(_,_)=>{
            _basicSuView=basic.Checked;
            UpdateTicketsTabVisibility();
            UpdateHappyFoxImportPolling();
            UpdateTicketUpdatePolling();
            Dialogs.RequiredTicketField.BasicSuView=_basicSuView;
            _fullViewTitle??=Text;
            Text=_basicSuView?_fullViewTitle+" — Basic SU view":_fullViewTitle;
            foreach(var item in _ownerViewItems)item.Visible=OwnerToolsVisible;
            foreach(var control in _ownerViewControls)control.Visible=OwnerToolsVisible;
            foreach(var entry in _restrictedViewItems)entry.Item.Visible=CanShowAction(entry.Action);
            foreach(var entry in _restrictedViewControls)entry.Control.Visible=CanShowAction(entry.Action);
            foreach(var entry in _viewMoveLists)
            {
                var selected=entry.Combo.SelectedItem?.ToString();
                entry.Combo.Items.Clear();
                foreach(var target in entry.Targets.Where(t=>t.StatusKey!="Servers"||CanShowAction(RestrictedInventoryAction.MarkServer)))
                    entry.Combo.Items.Add(target.Label);
                if(selected is not null&&entry.Combo.Items.Contains(selected))entry.Combo.SelectedItem=selected;
                else if(entry.Combo.Items.Count>0)entry.Combo.SelectedIndex=0;
            }
            Log(_basicSuView?"Basic SU view enabled. Actions use "+_suUsername+".":"Full account view restored.");
        };
        view.DropDownItems.Add(basic);
        menu.Items.Add(view);
        FormClosed+=(_,_)=>Dialogs.RequiredTicketField.BasicSuView=false;
    }
}
