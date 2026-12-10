using InventoryManager.Core.Eset;

namespace InventoryManager.App.Dialogs;

/// <summary>
/// File → ESET Connection...: this admin's ESET Connect login. The API user's password is stored
/// encrypted for THIS Windows account on THIS PC only (never on the share, never in the app).
/// "Test connection" signs in and looks for the Retired group without changing anything - it's how to
/// confirm the setup against the real console. Fixed-size dialog.
/// </summary>
public sealed class EsetConnectionDialog : Form
{
    private readonly EsetSettingsStore _store;
    private readonly HttpClient _http;
    private readonly ComboBox _region = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    private readonly TextBox _username = new() { Width = 310 };
    private readonly TextBox _password = new() { Width = 310, UseSystemPasswordChar = true };
    private readonly TextBox _group = new() { Width = 310 };
    private readonly Label _status = new() { AutoSize = false, Size = new Size(470, 62) };
    private readonly Label _passwordHint = new() { AutoSize = false, Size = new Size(310, 18), ForeColor = SystemColors.GrayText };

    private static readonly (string Code, string Label)[] Regions =
    [
        ("us", "United States"), ("eu", "Europe"), ("de", "Germany"), ("ca", "Canada"), ("jpn", "Japan"),
    ];

    public EsetConnectionDialog(EsetSettingsStore store, HttpClient http)
    {
        _store = store;
        _http = http;

        Icon = AppIcon.Shared;
        Text = "ESET Connection";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(500, 420);

        Controls.Add(new Label
        {
            Text = "When a computer is retired (Finish offboarding, or Disable Device with the user left with No Device), Inventory Manager moves it into a group in ESET PROTECT Cloud / Hub so you can delete it and free its license there. Use an ESET API user. The password is saved encrypted for your Windows account on this PC only.",
            Location = new Point(16, 12),
            Size = new Size(468, 78),
        });

        AddRow("Region:", _region, 100);
        AddRow("API user name:", _username, 134);
        AddRow("API password:", _password, 168);
        _passwordHint.Location = new Point(170, 192);
        Controls.Add(_passwordHint);
        AddRow("Retired group name:", _group, 220);
        Controls.Add(new Label
        {
            Text = "Create this group in the ESET console first; the name must match exactly.",
            Location = new Point(170, 244),
            Size = new Size(320, 34),
            ForeColor = SystemColors.GrayText,
        });

        foreach (var (code, label) in Regions)
        {
            _region.Items.Add($"{label} ({code})");
        }

        _status.Location = new Point(16, 290);
        Controls.Add(_status);

        var btnTest = new Button { Text = "Test connection", Location = new Point(16, 372), Size = new Size(120, 32) };
        var btnClear = new Button { Text = "Clear saved login", Location = new Point(146, 372), Size = new Size(120, 32) };
        var btnSave = new Button { Text = "Save", Location = new Point(300, 372), Size = new Size(90, 32) };
        var btnClose = new Button { Text = "Close", Location = new Point(400, 372), Size = new Size(84, 32), DialogResult = DialogResult.Cancel };
        btnTest.Click += (_, _) => TestConnection();
        btnClear.Click += (_, _) => ClearSaved();
        btnSave.Click += (_, _) => Save();
        Controls.AddRange([btnTest, btnClear, btnSave, btnClose]);
        CancelButton = btnClose;

        var saved = store.Load();
        var index = Array.FindIndex(Regions, r => r.Code == saved.Region);
        _region.SelectedIndex = index < 0 ? 0 : index;
        _username.Text = saved.Username;
        _group.Text = saved.RetiredGroupName;
        RefreshPasswordHint();
    }

    private void AddRow(string label, Control control, int y)
    {
        Controls.Add(new Label { Text = label, Location = new Point(16, y + 3), Size = new Size(150, 20) });
        control.Location = new Point(170, y);
        Controls.Add(control);
    }

    private string SelectedRegion => Regions[Math.Max(0, _region.SelectedIndex)].Code;

    private void RefreshPasswordHint() =>
        _passwordHint.Text = _store.LoadPassword() is null ? "No password saved yet." : "A password is saved - leave blank to keep it.";

    private void SetStatus(string text, bool good)
    {
        _status.Text = text;
        _status.ForeColor = good ? Color.FromArgb(27, 94, 32) : Color.FromArgb(160, 40, 0);
    }

    private string? PasswordToUse()
    {
        var typed = _password.Text;
        return typed.Length > 0 ? typed : _store.LoadPassword();
    }

    private void TestConnection()
    {
        var password = PasswordToUse();
        if (string.IsNullOrWhiteSpace(_username.Text) || string.IsNullOrEmpty(password))
        {
            SetStatus("Enter the API user name and password first.", good: false);
            return;
        }
        if (string.IsNullOrWhiteSpace(_group.Text))
        {
            SetStatus("Enter the Retired group name first.", good: false);
            return;
        }
        Cursor = Cursors.WaitCursor;
        SetStatus("Connecting to ESET...", good: true);
        Application.DoEvents();
        try
        {
            var client = new EsetConnectClient(_http, SelectedRegion, _username.Text.Trim(), password, _group.Text);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var result = Task.Run(() => client.TestConnectionAsync(cts.Token)).GetAwaiter().GetResult();
            SetStatus(result.Message, result.Outcome == EsetMoveOutcome.Moved);
        }
        catch (Exception ex)
        {
            SetStatus($"Test failed: {ex.Message}", good: false);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private void Save()
    {
        if (string.IsNullOrWhiteSpace(_username.Text) || string.IsNullOrWhiteSpace(_group.Text))
        {
            SetStatus("The API user name and the Retired group name are both required.", good: false);
            return;
        }
        if (_password.Text.Length == 0 && _store.LoadPassword() is null)
        {
            SetStatus("Enter the API password - none is saved yet.", good: false);
            return;
        }
        try
        {
            _store.Save(new EsetSettings { Region = SelectedRegion, Username = _username.Text, RetiredGroupName = _group.Text },
                _password.Text.Length > 0 ? _password.Text : null);
            _password.Clear();
            RefreshPasswordHint();
            SetStatus("Saved. Use Test connection to check it against ESET.", good: true);
        }
        catch (Exception ex)
        {
            SetStatus($"Could not save: {ex.Message}", good: false);
        }
    }

    private void ClearSaved()
    {
        if (MessageBox.Show(this, "Remove the saved ESET login from this PC? Retired computers will no longer be moved in ESET until you set it up again.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }
        try
        {
            _store.Clear();
            _username.Clear();
            _password.Clear();
            _group.Text = new EsetSettings().RetiredGroupName;
            RefreshPasswordHint();
            SetStatus("Saved login removed.", good: true);
        }
        catch (Exception ex)
        {
            SetStatus($"Could not remove it: {ex.Message}", good: false);
        }
    }
}
