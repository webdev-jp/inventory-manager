using InventoryManager.Core.Offboarding;

namespace InventoryManager.App.Dialogs;

public sealed class ScheduleTerminationDialog : Form
{
    private readonly DateTimePicker _date = new() { Format = DateTimePickerFormat.Short, Width = 130 };
    private readonly DateTimePicker _time = new() { Format = DateTimePickerFormat.Time, ShowUpDown = true, Width = 130 };
    private readonly TextBox _ticket = new() { Width = 300 };
    private readonly TextBox _notes = new() { Width = 590 };
    private readonly CheckBox _automatic = new() { Text = "Run selected actions automatically while Inventory Manager is open", AutoSize = true };
    private readonly CheckedListBox _steps = new() { Width = 620, Height = 250, CheckOnClick = true };
    private readonly TextBox _manager = new() { Width = 590 };
    private readonly TextBox _ou = new() { Width = 590 };
    public DateTime DueLocal => DateTime.SpecifyKind(_date.Value.Date + _time.Value.TimeOfDay, DateTimeKind.Unspecified);
    public string Ticket => InventoryManager.App.Dialogs.RequiredTicketField.Read(_ticket);
    public string Notes => _notes.Text.Trim();
    public bool RemoveRequested { get; private set; }
    public AutomaticOffboardingPlan? AutomaticPlan => !_automatic.Checked ? null : new()
    {
        Steps = _steps.CheckedItems.Cast<OffboardingAction>().Select(a => a.Id).ToList(),
        Manager = _manager.Text.Trim(), DisabledUsersOu = _ou.Text.Trim()
    };

    public ScheduleTerminationDialog(string displayName, string username, string deviceName, ScheduledTermination? existing, InventoryManager.Core.Ad.IAdService adService)
    {
        Icon = AppIcon.Shared;
        Text = existing is null ? "Schedule Offboarding" : "Edit Scheduled Offboarding";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(680, 790);
        MinimumSize = new Size(680, 600);
        ShowInTaskbar = false;
        var body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(15) };
        void Label(string text) => body.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(620, 0), Margin = new Padding(3, 8, 3, 3) });
        Label($"{displayName} ({username}) — Device: {deviceName}");
        Label("Scheduled date and time (this PC's local time):");
        var dates = new FlowLayoutPanel { Width = 620, Height = 33 };
        dates.Controls.AddRange([_date, _time]); body.Controls.Add(dates);
        Label("Existing ticket # (optional):"); body.Controls.Add(_ticket); RequiredTicketField.Attach(_ticket);
        body.Controls.Add(_automatic);
        Label("Actions to run for the user account:"); body.Controls.Add(_steps);
        Label("Manager UPN/email (for forwarding or access grants):"); body.Controls.Add(_manager);
        Label("Disabled Users OU:"); body.Controls.Add(_ou);
        Label("Notes:"); body.Controls.Add(_notes);
        Label("Automatic runs require this PC to be awake, with Inventory Manager open under this Windows user and the scheduling admin signed in. Times missed by more than 5 minutes require review. Cloud actions require certificate authentication configured in File > Offboarding Cloud Authentication. Device retirement remains a separate action.");
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var save = new Button { Text = "Schedule", AutoSize = true };
        buttons.Controls.AddRange([cancel, save]);
        Controls.Add(body); Controls.Add(buttons); CancelButton = cancel;
        var due = existing?.DueAtUtc.ToLocalTime() ?? DateTime.Today.AddDays(1).AddHours(17);
        _date.Value = due; _time.Value = due;
        if(existing is not null)RequiredTicketField.Set(_ticket, existing.Ticket); _notes.Text = existing?.Notes ?? "";
        _manager.Text = existing?.AutomaticPlan?.Manager ?? "";
        if (string.IsNullOrWhiteSpace(_manager.Text))
        {
            var managerStatus = "No manager is set in AD. Enter a recipient if needed.";
            try
            {
                var user = adService.GetUser(username);
                if (!string.IsNullOrWhiteSpace(user?.ManagerDistinguishedName))
                {
                    var manager = adService.GetUserByDistinguishedName(user.ManagerDistinguishedName);
                    _manager.Text = !string.IsNullOrWhiteSpace(manager?.UserPrincipalName)
                        ? manager.UserPrincipalName : manager?.EmailAddress ?? "";
                    managerStatus = string.IsNullOrWhiteSpace(_manager.Text)
                        ? "AD manager has no available UPN/email. Enter a recipient if needed."
                        : "Manager loaded from AD. You can change the recipient before scheduling.";
                }
                else if (user is null) managerStatus = "Could not find the user in AD. Enter the manager manually.";
            }
            catch { managerStatus = "Could not read the manager from AD. Enter the recipient manually."; }
            var hint = new Label { Text = managerStatus, AutoSize = true, MaximumSize = new Size(620, 0) };
            body.Controls.Add(hint);
            body.Controls.SetChildIndex(hint, body.Controls.GetChildIndex(_manager) + 1);
        }
        _ou.Text = existing?.AutomaticPlan?.DisabledUsersOu ?? new AutomaticOffboardingPlan().DisabledUsersOu;
        _automatic.Checked = existing is null || existing.AutomaticPlan is not null;
        foreach (var action in AutomaticOffboardingActions.All.Where(a => a.Id is not "ArchiveOneDrive" and not "OneDriveAccess"))
            _steps.Items.Add(action, existing?.AutomaticPlan?.Steps.Contains(action.Id) ?? (!action.Cloud && action.Id != "DeltaSync"));
        void Toggle() { _steps.Enabled = _manager.Enabled = _ou.Enabled = _automatic.Checked; }
        _automatic.CheckedChanged += (_, _) => Toggle(); Toggle();
        save.Click += (_, _) =>
        {
            try
            {
                if (Ticket.Length == 0) throw new InvalidOperationException("Enter the ticket number.");
                if (DueLocal <= DateTime.Now.AddMinutes(1)) throw new InvalidOperationException("Choose a time at least one minute in the future.");
                if (TimeZoneInfo.Local.IsInvalidTime(DueLocal) || TimeZoneInfo.Local.IsAmbiguousTime(DueLocal))
                    throw new InvalidOperationException("This time falls in a daylight-saving clock change. Choose an unambiguous local time.");
                if (AutomaticPlan is { } plan)
                {
                    AutomaticOffboardingActions.Validate(plan);
                    if (AutomaticOffboardingActions.All.Any(a => a.Cloud && plan.Steps.Contains(a.Id))) CloudOffboardingSettings.Load().Validate();
                    var summary = $"Automatically offboard {username} on {DueLocal:dddd, M/d/yyyy h:mm tt} ({TimeZoneInfo.Local.DisplayName}) on {Environment.MachineName}?\r\n\r\nTicket: {Ticket}\r\n" + string.Join("\r\n", _steps.CheckedItems.Cast<OffboardingAction>().Select(a => "• " + a.Label)) + "\r\n\r\nClick Schedule to authorize these actions at that time. No account changes are made now.";
                    using var review = new Form { Text = "Review Scheduled Offboarding", StartPosition = FormStartPosition.CenterParent, Size = new Size(650, 580), ShowInTaskbar = false };
                    var text = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, Text = summary };
                    var confirm = new Button { Text = "Schedule", Dock = DockStyle.Bottom, Height = 36, DialogResult = DialogResult.OK };
                    review.Controls.Add(text); review.Controls.Add(confirm);
                    if (review.ShowDialog(this) != DialogResult.OK) return;
                }
                DialogResult = DialogResult.OK; Close();
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        if (existing is not null)
        {
            var remove = new Button { Text = "Remove schedule", AutoSize = true };
            remove.Click += (_, _) => { RemoveRequested = true; DialogResult = DialogResult.OK; Close(); };
            buttons.Controls.Add(remove);
        }
    }
}
