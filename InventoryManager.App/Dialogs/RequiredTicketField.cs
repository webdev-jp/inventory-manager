using System.Runtime.CompilerServices;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

public static class RequiredTicketField
{
    internal static bool BasicSuView { get; set; }
    internal static bool CanOfferSkip => TicketRequirement.CanBypass && !BasicSuView;
    private sealed class Choice
    {
        public CheckBox Create=new(){Text="Create ticket",AutoSize=true};
        public CheckBox Skip=new(){Text="Skip ticket",AutoSize=true};
        public string Reference="",BypassReference="";
        public bool Updating,SupportsBypass;
    }
    private static readonly ConditionalWeakTable<TextBox,Choice> Choices=new();
    public static void Attach(TextBox field, bool allowCreate = true)
    {
        if(Choices.TryGetValue(field,out _))return;
        var parent=field.Parent??throw new InvalidOperationException("Attach the ticket box to its form first.");
        var choice=Choices.GetValue(field,_=>new Choice());
        choice.Create.Visible = allowCreate;
        choice.SupportsBypass = CanOfferSkip;
        field.PlaceholderText = choice.SupportsBypass ? "Existing ticket number" : "Optional — blank creates a ticket automatically";
        void UpdateField(){choice.Updating=true;try{field.Enabled=choice.Create.Enabled&&!choice.Create.Checked&&!choice.Skip.Checked;}finally{choice.Updating=false;}}
        choice.Create.Enabled=field.Enabled;
        choice.Skip.Enabled=field.Enabled;
        choice.Create.CheckedChanged+=(_,_)=>{if(choice.Create.Checked)choice.Skip.Checked=false;UpdateField();};
        choice.Skip.CheckedChanged+=(_,_)=>{if(choice.Skip.Checked)choice.Create.Checked=false;UpdateField();};
        field.EnabledChanged+=(_,_)=>{if(choice.Updating||field.Parent?.Enabled==false)return;choice.Create.Enabled=choice.Skip.Enabled=field.Enabled;UpdateField();};
        if(string.IsNullOrWhiteSpace(field.Text)&&TicketRequirement.Current.Length>0)field.Text=TicketRequirement.Current;
        if(TicketRequirement.IsCreate(field.Text)){choice.Reference=field.Text;field.Text="";choice.Create.Checked=true;}
        if(TicketRequirement.IsBypass(field.Text)&&choice.SupportsBypass){choice.BypassReference=field.Text;field.Text="";choice.Skip.Checked=true;}
        else if (choice.SupportsBypass && !choice.Create.Checked && string.IsNullOrWhiteSpace(field.Text)) choice.Skip.Checked = true;
        UpdateField();
        if(parent is FlowLayoutPanel flow)
        {
            var index=flow.Controls.GetChildIndex(field);if (allowCreate) { flow.Controls.Add(choice.Create);flow.Controls.SetChildIndex(choice.Create,index+1); }
            if(choice.SupportsBypass){flow.Controls.Add(choice.Skip);flow.Controls.SetChildIndex(choice.Skip,index+(allowCreate?2:1));}
        }
        else
        {
            var width=field.Width;field.Width=Math.Max(80,width-(choice.SupportsBypass?(allowCreate?225:105):125));
            choice.Create.Location=new Point(field.Right+8,field.Top+3);
            if (allowCreate) parent.Controls.Add(choice.Create);
            if(choice.SupportsBypass){choice.Skip.Location=new Point(allowCreate?choice.Create.Right+10:field.Right+8,field.Top+3);parent.Controls.Add(choice.Skip);}
        }
    }
    public static string Read(TextBox field)
    {
        return TicketRequirement.ConfirmChoice(ReadChoice(field));
    }
    private static string ReadChoice(TextBox field)
    {
        if(!Choices.TryGetValue(field,out var choice))return TicketRequirement.Validate(field.Text);
        if(choice.Skip.Checked)
        {
            if(!choice.SupportsBypass||!TicketRequirement.CanBypass)throw new TicketRequiredException("Only suexampleowner can skip a ticket.");
            if(choice.BypassReference.Length==0)choice.BypassReference=TicketRequirement.NewBypass();
            return TicketRequirement.Validate(choice.BypassReference);
        }
        if(!choice.Create.Checked&&!string.IsNullOrWhiteSpace(field.Text))return TicketRequirement.Validate(field.Text);
        if (choice.SupportsBypass && !choice.Create.Checked)
            throw new TicketRequiredException("Enter a ticket number, select Create ticket, or select Skip ticket.");
        if(choice.Reference.Length==0)choice.Reference=TicketRequirement.NewRequest();return choice.Reference;
    }
    public static bool HasChoice(TextBox field){try{ReadChoice(field);return true;}catch(TicketRequiredException){return false;}}
    internal static string? ChooseLinkedAction(IWin32Window owner, string reference, string action)
    {
        if (!CanOfferSkip || TicketRequirement.IsBypass(reference)) return reference;
        var choice = MessageBox.Show(owner,
            "Send an update to the linked ticket " + TicketRequirement.Display(reference) + "?\r\n\r\nYes updates the ticket. No skips the ticket for this action.",
            action, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        return choice switch
        {
            DialogResult.Yes => reference,
            DialogResult.No => TicketRequirement.NewBypass(),
            _ => null
        };
    }

    public static void Set(TextBox field,string value)
    {
        if(TicketRequirement.IsCreate(value)&&Choices.TryGetValue(field,out var choice)){choice.Reference=value;choice.Create.Checked=true;field.Text="";}
        else if(TicketRequirement.IsBypass(value)&&Choices.TryGetValue(field,out var bypass)&&bypass.SupportsBypass){bypass.BypassReference=value;bypass.Skip.Checked=true;field.Text="";}
        else{if(Choices.TryGetValue(field,out var selected)){selected.Create.Checked=false;selected.Skip.Checked=false;}field.Text=value;}
    }
}
