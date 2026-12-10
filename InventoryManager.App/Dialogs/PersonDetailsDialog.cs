using System.Text;
using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Models;

namespace InventoryManager.App.Dialogs;

/// <summary>
/// One person window for details/devices, inline inventory editing, direct AD memberships,
/// the hosted access viewer and read-only attributes. Mutations use the caller's locked save
/// path or the audited AD group-membership service.
/// </summary>
public sealed class PersonDetailsDialog : Form
{
    private readonly ListView _records = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        HideSelection = false,
        MultiSelect = false,
    };
    private readonly Action<InventoryItem> _goToRecord;

    public PersonDetailsDialog(PersonSummary person, Func<string, string> managerNameFromDn, Action<InventoryItem> goToRecord,
        Func<IReadOnlyList<AdAttributeInfo>>? loadAttributes = null,
        Func<PersonRecordEditorPanel>? createEditor = null, PersonGroupsPanel? groups = null,
        AccessViewerHostPanel? access = null, string initialTab = "Details & inventory", Func<PersonSummary>? refreshPerson = null, Action? changeName = null)
    {
        _goToRecord = goToRecord;
        Icon = AppIcon.Shared;
        var displayName = person.LastName.Length > 0 && person.FirstName.Length > 0 ? $"{person.LastName}, {person.FirstName}" : $"{person.LastName}{person.FirstName}".Trim();
        Text = $"Person: {(displayName.Length > 0 ? displayName : person.Username)}";
        Size = new Size(1080, 830);
        MinimumSize = new Size(880, 680);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;

        var headline = new Label
        {
            Dock = DockStyle.Top,
            Height = 44,
            Padding = new Padding(12, 10, 12, 0),
            Font = new Font(Font.FontFamily, 13f, FontStyle.Bold),
            Text = $"{(displayName.Length > 0 ? displayName : person.Username)}   —   {person.Category}",
        };

        // Red banner for a disabled account, otherwise a calm one for the "why" answer.
        var whyText = BuildWhyText(person);
        var why = new Label
        {
            Dock = DockStyle.Top,
            Padding = new Padding(12, 6, 12, 6),
            AutoSize = false,
            Height = 66,
            Text = whyText,
            BackColor = person.IsAdDisabled ? Color.FromArgb(255, 205, 205)
                : person.Category == PeopleView.CategoryHasDevice ? Color.FromArgb(226, 240, 226)
                : Color.FromArgb(255, 240, 204),
        };

        var who = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            Height = 230,
            ScrollBars = ScrollBars.Vertical,
            BackColor = SystemColors.Window,
            Font = new Font("Consolas", 9.5f),
            Text = BuildWhoText(person, managerNameFromDn),
        };

        var recordsLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 26,
            Padding = new Padding(12, 6, 12, 0),
            Font = new Font(Font.FontFamily, 9f, FontStyle.Bold),
            Text = person.Records.Count == 0
                ? "Inventory records: none"
                : $"Inventory records ({person.Records.Count}) — double-click one to edit it here",
        };

        _records.Columns.Add("Device", 130);
        _records.Columns.Add("Where", 130);
        _records.Columns.Add("Domain", 80);
        _records.Columns.Add("Serial #", 110);
        _records.Columns.Add("Cellphone #", 100);
        _records.Columns.Add("Description", 260);
        _records.Columns.Add("Tickets", 180);
        void RefreshRecords()
        {
            _records.Items.Clear();
            foreach (var record in person.Records.OrderBy(r => r.DeviceName, StringComparer.OrdinalIgnoreCase))
            {
                var personOnly = record.Status == InventorySchema.PeopleOnlyStatus || (record.Status == "Current" && InventorySchema.IsNoDevice(record.DeviceName));
                var where = personOnly ? "People (no PC)" : InventorySchema.Statuses.FirstOrDefault(s => s.Key == record.Status)?.Label ?? record.Status;
                if (record["Domain"].Trim() == "Off-Domain") { where += " (Off Domain Laptops)"; }
                _records.Items.Add(new ListViewItem(new[]
                {
                    record.DeviceName, where, record["Domain"], record["SerialNumber"], record["CellPhone"], record.Description,
                    InventoryManager.Core.Transfer.InventoryTicketLinks.Display(record),
                }) { Tag = record });
            }
        }
        RefreshRecords();
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var btnClose = new Button { Text = "Close", Size = new Size(90, 28), DialogResult = DialogResult.Cancel };
        var btnCopy = new Button { Text = "Copy details", Size = new Size(110, 28) };
        btnCopy.Click += (_, _) =>
        {
            try { Clipboard.SetText($"{headline.Text}\r\n\r\n{whyText}\r\n\r\n{who.Text}"); } catch { /* clipboard busy - ignore */ }
        };
        buttons.Controls.Add(btnClose);
        buttons.Controls.Add(btnCopy);
        if(changeName is not null){var nameButton=new Button{Text="Change name…",Size=new Size(120,28)};nameButton.Click+=(_,_)=>changeName();buttons.Controls.Add(nameButton);}
        CancelButton = btnClose;

        // Docking order: the Fill control first, then the top/bottom ones (WinForms docks last-added first).
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var overview = new TabPage("Details & inventory");
        overview.Controls.Add(_records);
        overview.Controls.Add(recordsLabel);
        overview.Controls.Add(who);
        tabs.TabPages.Add(overview);
        var editPage = new TabPage("Edit record");
        PersonRecordEditorPanel? editor = null;
        void EnsureEditor()
        {
            if (editor is null && createEditor is not null)
            {
                editor = createEditor(); editPage.Controls.Add(editor);
                editor.RecordSaved += _ =>
                {
                    if (refreshPerson is not null) person = refreshPerson();
                    who.Text = BuildWhoText(person, managerNameFromDn);
                    whyText = BuildWhyText(person); why.Text = whyText;
                    RefreshRecords();
                    recordsLabel.Text = $"Inventory records ({person.Records.Count}) — double-click one to edit it here";
                };
            }
        }
        if (createEditor is not null) tabs.TabPages.Add(editPage);
        if (groups is not null)
        {
            var page = new TabPage("AD Groups"); page.Controls.Add(groups); tabs.TabPages.Add(page);
        }
        if (access is not null)
        {
            var page = new TabPage("Mailbox & access"); page.Controls.Add(access); tabs.TabPages.Add(page);
        }
        var attributes = new TabPage("AD Attributes");
        var attributePanel = new AdAttributesPanel(loadAttributes ?? (() => throw new InvalidOperationException("This person has no linked AD account.")));
        attributes.Controls.Add(attributePanel); tabs.TabPages.Add(attributes);
        tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (tabs.SelectedTab == attributes) await attributePanel.EnsureLoadedAsync();
            if (tabs.SelectedTab == editPage) EnsureEditor();
            if (tabs.SelectedTab?.Text == "AD Groups" && groups is not null) await groups.EnsureLoadedAsync();
            if (tabs.SelectedTab?.Text == "Mailbox & access") access?.EnsureStarted();
        };
        _records.DoubleClick += (_, _) =>
        {
            if (_records.SelectedItems.Count != 1 || _records.SelectedItems[0].Tag is not InventoryItem record) return;
            if (createEditor is null) { _goToRecord(record); Close(); return; }
            tabs.SelectedTab = editPage; EnsureEditor(); editor?.SelectRecord(record.Id);
        };
        FormClosing += (_, e) =>
        {
            if (groups?.IsChangingMemberships == true || access?.IsChangingMemberships == true)
            {
                e.Cancel = true;
                MessageBox.Show(this, "A membership change is still running. Wait for its result before closing this record.", "Membership update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (editor?.HasUnsavedChanges == true && MessageBox.Show(this, "Close without saving your record changes?", "Unsaved changes", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                e.Cancel = true;
        };
        Shown += async (_, _) =>
        {
            var page = tabs.TabPages.Cast<TabPage>().FirstOrDefault(p => p.Text == (initialTab == "Access" ? "Mailbox & access" : initialTab));
            if (page is not null) tabs.SelectedTab = page;
            if (tabs.SelectedTab?.Text == "AD Groups" && groups is not null) await groups.EnsureLoadedAsync();
        };
        Controls.Add(tabs);
        Controls.Add(why);
        Controls.Add(headline);
        Controls.Add(buttons);
    }

    private static string BuildWhyText(PersonSummary p)
    {
        var sb = new StringBuilder();
        if (p.Category == PeopleView.CategoryHasDevice)
        {
            var active = p.Devices.Where(d => d.StatusKey == "Current").Select(d => d.DeviceName);
            sb.Append("Has a device in Device Inventory: ").Append(string.Join(", ", active)).Append('.');
        }
        else
        {
            sb.Append(p.Reason);
        }
        if (p.Source == PersonSource.InventoryNotInAd)
        {
            sb.Append(" No matching AD account was found for this inventory person.");
        }
        if (p.IsOffDomain)
        {
            sb.Append(" Some of their devices are Off Domain Laptops.");
        }
        return sb.ToString().Trim();
    }

    private static string BuildWhoText(PersonSummary p, Func<string, string> managerNameFromDn)
    {
        var lines = new List<(string Label, string Value)>
        {
            ("Name", $"{p.FirstName} {p.LastName}".Trim()),
            ("Username", p.Username),
        };
        if (p.Ad is { } ad)
        {
            lines.Add(("AD account", ad.Enabled ? "Enabled" : "DISABLED"));
            lines.Add(("Email", ad.Email));
            lines.Add(("Job title", ad.Title));
            lines.Add(("Department", ad.Department));
            lines.Add(("Office", ad.Office));
            lines.Add(("Description", ad.Description));
            lines.Add(("Lives in OU", ad.OuPath));
            lines.Add(("Manager", ad.ManagerDistinguishedName is { Length: > 0 } dn ? managerNameFromDn(dn) : ""));
            lines.Add(("Account created", ad.WhenCreated?.ToString("yyyy-MM-dd") ?? ""));
            lines.Add(("Last sign-in (about)", ad.LastLogon?.ToString("yyyy-MM-dd") ?? "never / not recorded"));
        }
        else
        {
            lines.Add(("AD account", p.Source == PersonSource.InventoryNotInAd ? "Not found in AD" : "AD not loaded yet — press 'Refresh from AD'"));
        }
        lines.Add(("Cellphone #", p.CellPhone));
        lines.Add(("Cellphone model", p.CellPhoneModel));
        lines.Add(("In the inventory?", p.Records.Count == 0 ? "No" : $"Yes — {p.Records.Count} record(s), {p.Devices.Count} real device(s)"));

        var width = lines.Max(l => l.Label.Length) + 2;
        return string.Join("\r\n", lines.Select(l => $"{(l.Label + ":").PadRight(width)} {l.Value}"));
    }
}
