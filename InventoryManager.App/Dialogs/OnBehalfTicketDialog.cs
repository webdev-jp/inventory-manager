using InventoryManager.Core.Ad;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

public sealed class OnBehalfTicketDialog : Form
{
    public TicketUpdate? Request {get;private set;}
    public OnBehalfTicketDialog(IAdService ad, string actor, Func<HappyFoxApiCredentials?> loadHappyFoxCredentials)
    {
        if(!actor.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("This pilot is available only to suexampleowner.");
        Text="New Ticket";Icon=AppIcon.Shared;
        ClientSize=new Size(720,705);MinimumSize=new Size(610,630);StartPosition=FormStartPosition.CenterParent;MinimizeBox=false;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=13};
        foreach(var size in new[]{20,28,78,22,28,20,28,23,225,20})layout.RowStyles.Add(new RowStyle(SizeType.Absolute,size));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,38));
        var search=new TextBox{Dock=DockStyle.Fill,PlaceholderText="Type a name or username (at least 2 characters)"};
        var matches=new ListBox{Dock=DockStyle.Fill,DisplayMember="Display"};
        var status=new Label{Dock=DockStyle.Fill,Text="Select a person from the search results."};
        var email=new TextBox{Dock=DockStyle.Fill,ReadOnly=true};var subject=new TextBox{Dock=DockStyle.Fill,MaxLength=180};
        var description=new TicketMessageTextBox{Dock=DockStyle.Fill,Multiline=true,ScrollBars=ScrollBars.Vertical,MaxLength=12000};
        layout.Controls.Add(new Label{Text="Requested for",AutoSize=true},0,0);layout.Controls.Add(search,0,1);layout.Controls.Add(matches,0,2);layout.Controls.Add(status,0,3);
        layout.Controls.Add(email,0,4);layout.Controls.Add(new Label{Text="Subject",AutoSize=true},0,5);layout.Controls.Add(subject,0,6);layout.Controls.Add(new Label{Text="Description",AutoSize=true},0,9);layout.Controls.Add(description,0,10);
        var screenshots = new TicketScreenshots(description);
        layout.Controls.Add(screenshots, 0, 11);
        var categoryList = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(HappyFoxCategory.Name) };
        var assigneeList = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(AssigneeChoice.Name) };
        var statusList = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(HappyFoxStatus.Name) };
        var ticketFields = new HappyFoxTicketFieldsEditor();
        ticketFields.AddSelector("Category", categoryList);
        ticketFields.AddSelector("Assignee", assigneeList);
        ticketFields.AddSelector("Status", statusList);
        var lookupStatus = new Label { Dock = DockStyle.Fill, Text = "Loading HappyFox fields…" };
        layout.Controls.Add(lookupStatus, 0, 7);
        layout.Controls.Add(ticketFields, 0, 8);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,AutoSize=true};var create=new Button{Text="Create ticket",AutoSize=true,Enabled=false};buttons.Controls.AddRange([cancel,create]);layout.Controls.Add(buttons,0,12);Controls.Add(layout);CancelButton=cancel;
        AdUserInfo? selected=null;int generation=0;bool busy=false,again=false;
        HappyFoxCreationChoices? choices = null;
        var bindingChoices = false;
        var loadingCancellation = new CancellationTokenSource();
        var loadingToken = loadingCancellation.Token;

        void UpdateCreateButton() => create.Enabled = selected is not null && email.Text.Length > 0
            && categoryList.SelectedItem is HappyFoxCategory && assigneeList.SelectedItem is AssigneeChoice
            && statusList.SelectedItem is HappyFoxStatus;

        void RefreshAssignees()
        {
            var previous = assigneeList.SelectedItem as AssigneeChoice;
            if (bindingChoices || choices is null || categoryList.SelectedItem is not HappyFoxCategory category) return;
            var agents = choices.Assignees(category.Id);
            var items = new List<AssigneeChoice> { new(null, "Unassigned") };
            items.AddRange(agents.Select(agent => new AssigneeChoice(agent.Id, agent.Name)));
            assigneeList.DataSource = items;
            var preferred = previous is not null && items.Contains(previous) ? previous.Id
                : agents.FirstOrDefault(agent => agent.Email.Equals("exampleowner@contoso.example", StringComparison.OrdinalIgnoreCase))?.Id;
            assigneeList.SelectedIndex = items.FindIndex(item => item.Id == preferred);

            var fields = choices.Fields(category.Id);
            ticketFields.SetFields(fields);
            lookupStatus.Text = fields.Any(field => field.Required) ? "* Required HappyFox field" : "";
            UpdateCreateButton();
        }
        categoryList.SelectedIndexChanged += (_, _) => RefreshAssignees();
        assigneeList.SelectedIndexChanged += (_, _) => UpdateCreateButton();
        statusList.SelectedIndexChanged += (_, _) =>
        {
            ticketFields.RequireClosureFields(statusList.SelectedItem is HappyFoxStatus { IsCompleted: true });
            UpdateCreateButton();
        };
        Shown += async (_, _) =>
        {
            try
            {
                choices = await Task.Run(async () =>
                {
                    var credentials = loadHappyFoxCredentials()
                        ?? throw new InvalidOperationException("Connect HappyFox API from the Tickets tab.");
                    return await HappyFoxTicketApi.ReadCreationChoicesAsync(credentials, loadingToken);
                }, loadingToken);
                if (IsDisposed || loadingToken.IsCancellationRequested) return;
                var preferredCategory = choices.Categories.FirstOrDefault(item => item.Name.Equals("Information Technology", StringComparison.OrdinalIgnoreCase));
                bindingChoices = true;
                categoryList.DataSource = choices.Categories.ToArray();
                if (preferredCategory is not null) categoryList.SelectedItem = preferredCategory;
                bindingChoices = false;
                RefreshAssignees();
                statusList.DataSource = choices.Statuses.ToArray();
                if (choices.Statuses.FirstOrDefault(item => item.IsDefault) is { } defaultStatus)
                    statusList.SelectedItem = defaultStatus;
                if (choices.Categories.Count == 0 || choices.Statuses.Count == 0)
                    lookupStatus.Text = "HappyFox returned no public categories or statuses.";
                UpdateCreateButton();
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !loadingToken.IsCancellationRequested) lookupStatus.Text = ex.Message;
            }
        };

        var timer=new System.Windows.Forms.Timer{Interval=350};
        search.TextChanged+=(_,_)=>{generation++;selected=null;email.Clear();create.Enabled=false;matches.Items.Clear();timer.Stop();if(search.Text.Trim().Length>=2)timer.Start();else status.Text="Type at least 2 characters.";};
        timer.Tick+=async(_,_)=>{
            timer.Stop();if(busy){again=true;return;}busy=true;var version=generation;var term=search.Text.Trim();status.Text="Searching AD...";
            try{
                var users=await Task.Run(()=>ad.SearchUsersByName(term));
                if(IsDisposed||version!=generation)return;
                matches.Items.Clear();foreach(var u in users.OrderBy(u=>u.Surname).ThenBy(u=>u.GivenName).Take(50))matches.Items.Add(new Person(u));
                status.Text=matches.Items.Count==0?"No matches found.":$"{matches.Items.Count} matches — click a person to select.";
            }catch(Exception ex){if(!IsDisposed&&version==generation)status.Text="Search failed: "+ex.Message;}
            finally{busy=false;if(!IsDisposed&&(again||version!=generation)){again=false;if(search.Text.Trim().Length>=2)timer.Start();}}
        };
        matches.SelectedIndexChanged+=async(_,_)=>{
            if(matches.SelectedItem is not Person person)return;
            var version=++generation;selected=null;email.Clear();create.Enabled=false;status.Text="Loading selected person...";
            try{
                var user=await Task.Run(()=>ad.GetUser(person.User.SamAccountName));if(IsDisposed||version!=generation)return;
                if(user is null)throw new InvalidOperationException("The selected account was not found.");
                selected=user;email.Text=string.IsNullOrWhiteSpace(user.EmailAddress)?user.UserPrincipalName:user.EmailAddress;
                status.Text=$"Selected: {user.GivenName} {user.Surname} ({user.SamAccountName})";UpdateCreateButton();
            }catch(Exception ex){if(!IsDisposed&&version==generation)status.Text="Could not load person: "+ex.Message;}
        };
        search.KeyDown+=(_,e)=>{if(e.KeyCode==Keys.Down&&matches.Items.Count>0){matches.Focus();matches.SelectedIndex=0;e.SuppressKeyPress=true;}};
        create.Click+=(_,_)=>{
            try{
                if(selected is null)throw new InvalidOperationException("Select a requester from AD.");
                if (categoryList.SelectedItem is not HappyFoxCategory category || assigneeList.SelectedItem is not AssigneeChoice assignee
                    || statusList.SelectedItem is not HappyFoxStatus ticketStatus)
                    throw new InvalidOperationException("Select a category, assignee, and status.");
                if (!ticketFields.TryReadValues(out var fieldsJson, out var error))
                {
                    lookupStatus.Text = error;
                    return;
                }
                var job=OnBehalfTicket.Create(actor,$"{selected.GivenName} {selected.Surname}",email.Text,subject.Text,description.Text) with { CreateViaHappyFox = true, AllowMissingTicketCreation = false,
                    HappyFoxOptions = new(category.Id, assignee.Id, ticketStatus.Id, fieldsJson) };
                if(MessageBox.Show(this,$"Create a new ticket for {job.RequesterName} <{job.RequesterEmail}>?\r\n\r\nSubject: {job.RequestSubject}\r\nCategory: {category.Name}\r\nAssign to: {assignee.Name}\r\nStatus: {ticketStatus.Name}", "Review new ticket",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                Request = job with { ScreenshotIds = HappyFoxScreenshots.Stage(screenshots.Snapshot()) };
                DialogResult = DialogResult.OK;
                Close();
            }catch(Exception ex){MessageBox.Show(this,ex.Message,"Create ticket");}
        };
        FormClosed+=(_,_)=>{generation++;timer.Stop();timer.Dispose();loadingCancellation.Cancel();loadingCancellation.Dispose();};
    }
    private sealed record AssigneeChoice(int? Id, string Name);
    private sealed record Person(AdUserSummary User){public string Display=>$"{User.GivenName} {User.Surname} — {User.SamAccountName} — {User.Title}";}
}
