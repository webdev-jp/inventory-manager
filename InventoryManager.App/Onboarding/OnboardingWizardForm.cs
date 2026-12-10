using InventoryManager.Core;
using InventoryManager.Core.Security;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Models;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Persistence;
using InventoryManager.App.Transfer;
using InventoryManager.App.Dialogs;

namespace InventoryManager.App.Onboarding;

/// <summary>
/// Port of the PowerShell build's Show-OnboardingWizard: a true 7-step Next/Back wizard (this
/// app's only multi-step wizard, everywhere else is a single dialog - kept that way here too).
/// Unlike the PowerShell version, plain C# closures over this form's fields work correctly with
/// no special handling - the PowerShell build needed $script: scoping or GetNewClosure() to work
/// around a real closure-scoping bug in bare scriptblock event handlers; that bug doesn't exist
/// here, so every step's state is just a private field read/written directly from event handlers.
/// </summary>
public sealed class OnboardingWizardForm : Form
{
    private static readonly string[] StepTitles =
    [
        "Basic Info", "Account Details", "Organizational Unit", "Security Groups",
        "Computer Assignment", "Inventory Details", "Review & Create",
    ];

    private static readonly string[] ExcludedFromInventoryStep =
        ["DeviceName", "LastName", "FirstName", "Description", "Username", "StaffType"];

    /// <summary>The Onboarding wizard's Computer Assignment step should only ever offer devices
    /// that aren't already in active service - the same source tabs
    /// MainForm.DeviceReturnToServiceSources treats as "returning to service", just from the
    /// opposite direction (a device becoming newly assigned rather than one being re-enabled) -
    /// Maintainer, 2026-09-16. "Current" is deliberately excluded: a device already assigned to
    /// someone shouldn't be handed to a new hire from this picker. (Unknown/Terminated removed
    /// 2026-09-23 along with their tabs.)</summary>
    private static readonly string[] OnboardingComputerSourceStatuses =
        ["ITStock", "DisabledDevices"];

    private const string DefaultCompany = "Example Organization";

    private readonly IAdService _adService;
    private readonly InventoryStore _store;
    private readonly string _upnSuffix;
    private readonly string _suUsername;
    private readonly ISecurityAudit _audit;
    private readonly Action<string, AppLogLevel> _log;

    private readonly Panel[] _steps;
    private readonly Label _lblStepTitle;
    private readonly Button _btnBack;
    private readonly Button _btnNext;
    private int _currentStep;

    // ---- Step 1: Basic Info ----
    private readonly TextBox _txtTicket = new();
    private readonly string? _linkedTicket;
    private readonly TextBox _txtFirstName = new();
    private readonly TextBox _txtLastName = new();
    private readonly TextBox _txtDescription = new();
    private readonly TextBox _txtOffice = new();
    private readonly TextBox _txtJobTitle = new();
    private bool _syncingProfileText, _descriptionAutofilled, _jobTitleAutofilled;
    private readonly TextBox _txtCompany = new() { Text = DefaultCompany, ReadOnly = true };
    private readonly ComboBox _staffType = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _noLaptop = new() { Text = "No laptop required", AutoSize = true };

    // ---- Step 2: Account Details ----
    private readonly TextBox _txtSam = new();
    private readonly ComboBox _licenseProduct = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _lblUpnValue = new();
    private readonly TextBox _txtPassword = new() { UseSystemPasswordChar = true };
    private AdPasswordPolicy? _passwordPolicy;
    private bool _busy;
    private bool _allowClose;
    private readonly string _emailRequestId;
    public string? QueuedJobId { get; private set; }
    private string? _queuedPassword;
    private readonly Label _passwordRequirements = new() { Location = new Point(30, 210), Size = new Size(610, 110), Text = "Reading AD requirements when you enter this step. Additional server-side password filters are checked by AD during creation." };
    private readonly TextBox _txtConfirmPassword = new() { UseSystemPasswordChar = true };
    private readonly CheckBox _chkMustChange = new() { Text = "User must change password at next logon (required)", Checked = true, Enabled = false, AutoCheck = false };
    private const string UsageCountryDisplay = "United States (" + OnboardingPlan.DefaultUsageLocation + ")";
    private readonly CheckBox _noCloudLicense=new(){Text="No Microsoft 365 license required",AutoSize=true};

    // ---- Step 3: OU + Manager ----
    private readonly TextBox _txtOuDisplay = new() { ReadOnly = true, Text = "(not selected)" };
    private readonly TextBox _txtManagerDisplay = new() { ReadOnly = true, Text = "(not selected)" };
    private string? _ouDn;
    private string? _managerDn;
    private string? _managerDisplay;
    private readonly string? _importedSupervisor;

    // ---- Step 4: Security Groups ----
    private readonly ListBox _lstGroups = new();
    private readonly Label _automaticGroups = new() { Location = new Point(30, 15), Size = new Size(580, 66) };

    // ---- Step 5: Computer Assignment ----
    private readonly TextBox _txtComputer = new();
    private readonly Label _lblComputerStatus = new() { ForeColor = Color.DarkRed, AutoSize = false };
    /// <summary>Set by CheckComputer when the typed/picked device already has a non-blank
    /// Description (this app's existing "someone's currently assigned to it" signal, same one
    /// TransferTargetDialog's Browse list filters on) - null means the device is free to assign.
    /// Gates a hard confirm in ValidateStep before Next is allowed to proceed, since
    /// UpsertInventoryRow would otherwise silently overwrite whoever currently has it.</summary>
    private InventoryItem? _existingAssignedComputer;
    private bool _computerFound;

    // ---- Step 6: Inventory Details ----
    private readonly Dictionary<string, Control> _inventoryControls = new();

    // ---- Step 7: Review ----
    private readonly TextBox _txtReview = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };

    public OnboardingWizardForm(IAdService adService, InventoryStore store, string upnSuffix, string suUsername, Action<string, AppLogLevel> log, ISecurityAudit? audit = null, NewHireRequestDraft? importedRequest = null, string? linkedTicket = null)
    {
        _linkedTicket = linkedTicket;
        _emailRequestId = importedRequest?.Id ?? "";
        _importedSupervisor = importedRequest?.Supervisor?.Trim();
        _adService = adService;
        _store = store;
        _upnSuffix = upnSuffix;
        _suUsername = suUsername;
        _audit = audit ?? NullSecurityAudit.Instance;
        _log = log;

        Icon = AppIcon.Shared;
        Text = "Onboard New User";
        Size = new Size(700, 560);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        _lblStepTitle = new Label { Dock = DockStyle.Top, Height = 30, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(15, 8, 0, 0) };

        var contentPanel = new Panel { Dock = DockStyle.Fill };
        _steps =
        [
            BuildBasicInfoStep(), BuildAccountDetailsStep(), BuildOuManagerStep(), BuildGroupsStep(),
            BuildComputerStep(), BuildInventoryStep(), BuildReviewStep(),
        ];
        foreach (var panel in _steps)
        {
            panel.Dock = DockStyle.Fill;
            panel.Visible = false;
            contentPanel.Controls.Add(panel);
        }

        var navPanel = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50,
            FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Padding = new Padding(10, 7, 10, 0) };
        var btnCancel = new Button { Text = "Cancel", Size = new Size(90, 30), Location = new Point(600, 10) };
        _btnNext = new Button { Text = "Next >", Size = new Size(120, 30), Location = new Point(470, 10) };
        _btnBack = new Button { Text = "< Back", Size = new Size(90, 30), Location = new Point(360, 10) };
        btnCancel.Click += (_, _) => Close();
        _btnBack.Click += (_, _) => GoBack();
        _btnNext.Click += async (_, _) => await GoNext();
        FormClosing += (_, e) => { if (_busy && !_allowClose) e.Cancel = true; };
        navPanel.Controls.Add(btnCancel);
        navPanel.Controls.Add(_btnNext);
        navPanel.Controls.Add(_btnBack);

        Controls.Add(contentPanel);
        Controls.Add(navPanel);
        Controls.Add(_lblStepTitle);
        AcceptButton = _btnNext;

        if (importedRequest is not null)
        {
            var (importedFirst, importedLast) = AdUserNaming.SplitFullName(importedRequest.EmployeeName);
            _txtFirstName.Text = importedFirst;
            _txtLastName.Text = importedLast;
            _txtOffice.Text = importedRequest.WorkLocation;
            _txtJobTitle.Text = importedRequest.JobTitle;
            if (!string.IsNullOrWhiteSpace(_importedSupervisor))
                _txtManagerDisplay.Text = _importedSupervisor;
        }

        ShowStep();
    }

    private void ShowStep()
    {
        foreach (var panel in _steps)
        {
            panel.Visible = false;
        }
        _steps[_currentStep].Visible = true;
        var activeSteps = _noLaptop.Checked ? new[] { 0, 1, 2, 3, 6 } : Enumerable.Range(0, _steps.Length).ToArray();
        _lblStepTitle.Text = $"Step {Array.IndexOf(activeSteps, _currentStep) + 1} of {activeSteps.Length}: {StepTitles[_currentStep]}";
        _btnBack.Enabled = !_busy && _currentStep > 0;
        _btnNext.Text = _currentStep == _steps.Length - 1 ? "Start onboarding" : "Next >";
    }

    private void GoBack()
    {
        if (_currentStep > 0)
        {
            _currentStep = _noLaptop.Checked && _currentStep == 6 ? 3 : _currentStep - 1;
            ShowStep();
        }
    }

    private async Task GoNext()
    {
        if (_busy) return;
        _busy = true;
        _btnNext.Enabled = false;
        _btnBack.Enabled = false;
        foreach (var panel in _steps) panel.Enabled = false;
        try
        {
            if ((_currentStep == 1 || _currentStep == _steps.Length - 1) && !await RefreshPasswordPolicyAsync()) return;
            if (_currentStep == _steps.Length - 1)
            {
                var passwordErrors = _passwordPolicy!.Validate(_txtPassword.Text, _txtSam.Text.Trim(), AdUserNaming.FormatName(_txtLastName.Text.Trim(), _txtFirstName.Text.Trim()));
                if (passwordErrors.Count > 0) { Warn("Temporary password does not meet AD requirements:\r\n" + string.Join("\r\n", passwordErrors)); _currentStep = 1; ShowStep(); return; }
                await Finish();
                return;
            }
            if (!ValidateCurrentStep())
            {
                return;
            }
            if (_currentStep == 5 || (_noLaptop.Checked && _currentStep == 3))
            {
                BuildReviewText();
            }
            _currentStep = _noLaptop.Checked && _currentStep == 3 ? 6 : _currentStep + 1;
            ShowStep();
            if (_currentStep == 1) await RefreshPasswordPolicyAsync();
            if (_currentStep == 2 && _managerDn is null && !string.IsNullOrWhiteSpace(_importedSupervisor))
                await ResolveImportedManagerAsync(_importedSupervisor);
        }
        finally
        {
            _busy = false;
            if (!IsDisposed) { foreach (var panel in _steps) panel.Enabled = true; _btnNext.Enabled = true; ShowStep(); }
        }
    }

    private async Task<bool> RefreshPasswordPolicyAsync()
    {
        _passwordRequirements.Text = "Reading password requirements from AD...";
        try
        {
            _passwordPolicy = await Task.Run(() => _adService.GetNewUserPasswordPolicy());
            _passwordRequirements.Text = _passwordPolicy.Description;
            return true;
        }
        catch
        {
            _passwordPolicy = null;
            _passwordRequirements.Text = "Cannot read AD password requirements. Next/Finish will not proceed until AD can be reached. Click Next to retry.";
            Warn(_passwordRequirements.Text);
            return false;
        }
    }

    private bool ValidateCurrentStep()
    {
        switch (_currentStep)
        {
            case 0:
                if(new[]{_txtJobTitle,_txtDescription,_txtOffice}.Any(t=>string.IsNullOrWhiteSpace(t.Text)))
                {
                    Warn("Enter job title, description and office / department.");
                    return false;
                }
                if (!InventoryManager.App.Dialogs.RequiredTicketField.HasChoice(_txtTicket))
                {
                    Warn("Enter a ticket number.");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(_txtFirstName.Text) || string.IsNullOrWhiteSpace(_txtLastName.Text))
                {
                    Warn("Enter both a First Name and Last Name.");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(_txtSam.Text))
                {
                    // Only auto-generate once - if the admin already edited it (including via
                    // Back/Next), don't clobber their edit.
                    Cursor = Cursors.WaitCursor;
                    try
                    {
                        var baseName = AccountNaming.SanitizeBase(_txtLastName.Text.Trim(), _txtFirstName.Text.Trim());
                        _txtSam.Text = AccountNaming.GenerateUnique(baseName, _adService.SamAccountNameExists);
                    }
                    catch (Exception ex)
                    {
                        Warn($"Could not check Active Directory for account name availability: {ex.Message}");
                        return false;
                    }
                    finally
                    {
                        Cursor = Cursors.Default;
                    }
                }
                return true;

            case 1:
                if (string.IsNullOrWhiteSpace(_txtSam.Text))
                {
                    Warn("Enter an account name.");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(_txtPassword.Text))
                {
                    Warn("Enter a temporary password.");
                    return false;
                }
                if (_txtPassword.Text != _txtConfirmPassword.Text)
                {
                    Warn("Passwords do not match.");
                    return false;
                }
                if (_passwordPolicy is null) { Warn("AD password requirements have not been loaded. Retry when AD is reachable."); return false; }
                var errors = _passwordPolicy.Validate(_txtPassword.Text, _txtSam.Text.Trim(), AdUserNaming.FormatName(_txtLastName.Text.Trim(), _txtFirstName.Text.Trim()));
                if (errors.Count > 0) { Warn("Temporary password does not meet AD requirements:\r\n" + string.Join("\r\n", errors)); return false; }
                return true;

            case 2:
                if(!string.IsNullOrWhiteSpace(_ouDn) && OnboardingAutomation.IsExcluded(_ouDn,OnboardingAutomation.ExcludedOus(_store.DataFilePath)))
                {
                    Warn("This OU is excluded from Microsoft 365 synchronization. Choose a cloud-synced OU.");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(_ouDn))
                {
                    Warn("Choose an Organizational Unit.");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(_managerDn))
                {
                    Warn("Choose a Manager.");
                    return false;
                }
                return true;

            case 4:
                if (string.IsNullOrWhiteSpace(_txtComputer.Text))
                {
                    Warn("Enter a computer name.");
                    return false;
                }
                CheckComputer();
                if (_existingAssignedComputer is { } conflict)
                {
                    var assignedTo = !string.IsNullOrWhiteSpace(conflict.FullName) ? conflict.FullName : conflict.Username;
                    var confirm = MessageBox.Show(this,
                        $"'{_txtComputer.Text.Trim()}' is currently assigned to {(string.IsNullOrWhiteSpace(assignedTo) ? "someone" : assignedTo)}.\r\n\r\n" +
                        "Continuing will reassign this device to the new hire and overwrite its current record.\r\n\r\n" +
                        "Only continue if this is an intentional reassignment - otherwise go back and pick a different, available device.",
                        "Device Already Assigned", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (confirm != DialogResult.Yes)
                    {
                        return false;
                    }
                }
                return true;

            default:
                return true;
        }
    }

    private void Warn(string message) => MessageBox.Show(this, message, "Onboard New User", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private void UpdateProfileDefault(TextBox source, TextBox target, ref bool sourceDefaulted, ref bool targetDefaulted)
    {
        if (_syncingProfileText) return;
        sourceDefaulted = false;
        if (!string.IsNullOrWhiteSpace(target.Text) && !targetDefaulted) return;
        _syncingProfileText = true;
        try { target.Text = source.Text; targetDefaulted = true; }
        finally { _syncingProfileText = false; }
    }

    // ---- Step builders ----

    private Panel BuildBasicInfoStep()
    {
        var panel = new Panel();
        _txtJobTitle.TextChanged+=(_,_)=>UpdateProfileDefault(_txtJobTitle,_txtDescription,ref _jobTitleAutofilled,ref _descriptionAutofilled);
        _txtDescription.TextChanged+=(_,_)=>UpdateProfileDefault(_txtDescription,_txtJobTitle,ref _descriptionAutofilled,ref _jobTitleAutofilled);
        AddLabeledControl(panel, "Ticket #:", _txtTicket, 30);
        if (_linkedTicket is not null)
        {
            _txtTicket.Text = _linkedTicket;
            _txtTicket.ReadOnly = true;
        }
        if (_linkedTicket is null || RequiredTicketField.CanOfferSkip)
            RequiredTicketField.Attach(_txtTicket, allowCreate: _linkedTicket is null);
        AddLabeledControl(panel, "First Name:", _txtFirstName, 70);
        AddLabeledControl(panel, "Last Name:", _txtLastName, 110);
        AddLabeledControl(panel, "Description:", _txtDescription, 150, width: 350);
        AddLabeledControl(panel, "Office / Department:", _txtOffice, 190, width: 350);

        // Job Title/Department/Company map to AD's "Organization" tab, same as Office above -
        // Maintainer, 2026-09-16.
        AddLabeledControl(panel, "Job Title:", _txtJobTitle, 230, width: 350);
        AddLabeledControl(panel, "Company:", _txtCompany, 270, width: 350);
        _staffType.Items.AddRange(OnboardingRequest.StaffTypes.Cast<object>().ToArray());
        _staffType.SelectedItem = "Regular Staff";
        AddLabeledControl(panel, "Staff Type:", _staffType, 310);
        _noLaptop.Location = new Point(160, 347);
        panel.Controls.Add(_noLaptop);
        return panel;
    }

    private Panel BuildAccountDetailsStep()
    {
        var panel = new Panel {AutoScroll=true};
        AddLabeledControl(panel, "Account Name:", _txtSam, 30, width: 220);
        _txtSam.TextChanged += (_, _) => _lblUpnValue.Text = $"{_txtSam.Text}@{_upnSuffix}";
        var lblUpnLabel = new Label { Text = "Login (UPN):", Location = new Point(30, 65), Size = new Size(140, 20) };
        _lblUpnValue.Location = new Point(180, 65);
        _lblUpnValue.Size = new Size(350, 20);
        _lblUpnValue.ForeColor = Color.DimGray;
        panel.Controls.Add(lblUpnLabel);
        panel.Controls.Add(_lblUpnValue);
        AddLabeledControl(panel, "Temporary Password:", _txtPassword, 105, width: 220);
        AddLabeledControl(panel, "Confirm Password:", _txtConfirmPassword, 140, width: 220);
        _chkMustChange.Location = new Point(30, 175);
        _chkMustChange.Size = new Size(400, 20);
        panel.Controls.Add(_chkMustChange);
        panel.Controls.Add(_passwordRequirements);
        AddLabeledControl(panel, "Usage country:", new TextBox { Text = UsageCountryDisplay, ReadOnly = true, TabStop = false }, 330, 350);
        _licenseProduct.Items.Add("STANDARDPACK");
        var servicePath = Path.Combine(Path.GetDirectoryName(_store.DataFilePath)!, "onboarding-service.json");
        if(File.Exists(servicePath))
        {
            using var service = System.Text.Json.JsonDocument.Parse(File.ReadAllText(servicePath));
            if(service.RootElement.TryGetProperty("Products",out var products))
                foreach(var product in products.EnumerateArray())
                    if(product.GetString() is {} name && !_licenseProduct.Items.Contains(name))_licenseProduct.Items.Add(name);
        }
        _licenseProduct.SelectedItem="STANDARDPACK";
        _licenseProduct.Format += (_,e) => {if(e.ListItem?.ToString()=="STANDARDPACK")e.Value="Office 365 E1";};
        _licenseProduct.FormattingEnabled=true;
        AddLabeledControl(panel, "M365 license:", _licenseProduct, 365, 350);
        _noCloudLicense.CheckedChanged += (_,_) => _licenseProduct.Enabled=!_noCloudLicense.Checked;
        _noCloudLicense.Location=new(160,405);panel.Controls.Add(_noCloudLicense);
        return panel;
    }

    private async Task ResolveImportedManagerAsync(string supervisor)
    {
        _txtManagerDisplay.Text = "Checking AD for " + supervisor + "…";
        try
        {
            var manager = await Task.Run(() => ImportedManagerResolver.Resolve(_adService, supervisor));
            if (manager is null) { _txtManagerDisplay.Text = supervisor + " — choose a match with Browse"; return; }
            SelectManager(manager.DistinguishedName, manager.Surname, manager.GivenName, manager.SamAccountName);
        }
        catch (Exception ex)
        {
            _txtManagerDisplay.Text = supervisor + " — AD lookup failed; use Browse";
            _log("Could not verify the imported manager: " + OnboardingRunLog.SafeError(ex), AppLogLevel.Warning);
        }
    }

    private void SelectManager(string dn, string surname, string givenName, string username)
    {
        _managerDn = dn;
        _managerDisplay = $"{AdUserNaming.FormatName(surname, givenName)} ({username})";
        _txtManagerDisplay.Text = _managerDisplay;
    }

    private Panel BuildOuManagerStep()
    {
        var panel = new Panel();
        AddLabeledControl(panel, "Organizational Unit:", _txtOuDisplay, 30, width: 340);
        var btnBrowseOu = new Button { Text = "Browse...", Location = new Point(500, 27), Size = new Size(100, 26) };
        btnBrowseOu.Click += (_, _) =>
        {
            var excluded=OnboardingAutomation.ExcludedOus(_store.DataFilePath);
            using var dialog = new OuPickerDialog(_adService,ou=>!OnboardingAutomation.IsExcluded(ou,excluded));
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.SelectedDistinguishedName is { } dn)
            {
                _ouDn = dn;
                _txtOuDisplay.Text = dn;
                var printers = OnboardingGroupDefaults.Printers(dn);
                _automaticGroups.Text = "Automatic groups: " + string.Join(", ", OnboardingGroupDefaults.IncludeDefaults(dn, []))
                    + (printers.Count == 0 ? "\r\nNo printer group is mapped to this OU. Use Add Groups to select one if needed." : "");
            }
        };
        panel.Controls.Add(btnBrowseOu);

        AddLabeledControl(panel, "Manager:", _txtManagerDisplay, 95, width: 340);
        var btnBrowseManager = new Button { Text = "Browse...", Location = new Point(500, 92), Size = new Size(100, 26) };
        btnBrowseManager.Click += (_, _) =>
        {
            using var dialog = new ManagerPickerDialog(_adService);
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Selected is { } picked)
            {
                SelectManager(picked.DistinguishedName, picked.Surname, picked.GivenName, picked.SamAccountName);
            }
        };
        panel.Controls.Add(btnBrowseManager);
        return panel;
    }

    private Panel BuildGroupsStep()
    {
        var panel = new Panel();
        panel.Controls.Add(_automaticGroups);
        var lbl = new Label { Text = "Additional groups", Location = new Point(30, 85), Size = new Size(240, 20) };
        _lstGroups.Location = new Point(30, 110);
        _lstGroups.Size = new Size(420, 190);
        var btnAdd = new Button { Text = "Add Groups...", Location = new Point(460, 110), Size = new Size(140, 28) };
        var btnRemove = new Button { Text = "Remove Selected", Location = new Point(460, 145), Size = new Size(140, 28) };
        btnAdd.Click += (_, _) =>
        {
            using var dialog = new GroupPickerDialog(_adService, PrivilegedGroupGrantPolicy.IsAllowed(_suUsername));
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                foreach (var name in dialog.SelectedGroupNames)
                {
                    if (!OnboardingGroupDefaults.IncludeDefaults(_ouDn, _lstGroups.Items.Cast<string>()).Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        _lstGroups.Items.Add(name);
                    }
                }
            }
        };
        btnRemove.Click += (_, _) =>
        {
            foreach (var item in _lstGroups.SelectedItems.Cast<object>().ToList())
            {
                _lstGroups.Items.Remove(item);
            }
        };
        panel.Controls.Add(lbl);
        panel.Controls.Add(_lstGroups);
        panel.Controls.Add(btnAdd);
        panel.Controls.Add(btnRemove);
        return panel;
    }

    private Panel BuildComputerStep()
    {
        var panel = new Panel();
        AddLabeledControl(panel, "Computer Name:", _txtComputer, 30, width: 220);
        var btnCheck = new Button { Text = "Check", Location = new Point(400, 27), Size = new Size(80, 26) };
        btnCheck.Click += (_, _) => CheckComputer();
        // Port of the PowerShell wizard's own Browse button for this step (Show-TransferTargetDialog
        // "Select Computer to Onboard") - missed in the original rewrite of this step; reuses the
        // same "available device" picker Transfer User already uses, rather than building a second
        // one.
        var btnBrowse = new Button { Text = "Browse...", Location = new Point(490, 27), Size = new Size(100, 26) };
        btnBrowse.Click += (_, _) => BrowseComputer();
        _lblComputerStatus.Location = new Point(30, 65);
        _lblComputerStatus.Size = new Size(560, 60);
        panel.Controls.Add(btnCheck);
        panel.Controls.Add(btnBrowse);
        panel.Controls.Add(_lblComputerStatus);
        return panel;
    }

    private void BrowseComputer()
    {
        // No "current device" to exclude here (unlike Transfer, which excludes the device being
        // transferred FROM) - Id -1 never matches a real inventory Id, so nothing gets excluded.
        using var dialog = new TransferTargetDialog(_store.Items, excludeId: -1, "Select Computer to Onboard", OnboardingComputerSourceStatuses);
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Selected is { } item)
        {
            _txtComputer.Text = item.DeviceName;
            CheckComputer();
        }
    }

    private void CheckComputer()
    {
        var name = _txtComputer.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            // Only reachable by clicking Check directly with an empty field - the Next-button
            // path already warns and refuses to advance before ever calling this. Matches the
            // PowerShell wizard's own "Enter a computer name to check." message.
            _computerFound = false;
            _existingAssignedComputer = null;
            _lblComputerStatus.ForeColor = Color.DarkRed;
            _lblComputerStatus.Text = "Enter a computer name to check.";
            return;
        }
        Cursor = Cursors.WaitCursor;
        try
        {
            var computer = _adService.GetComputer(name);
            _computerFound = computer is not null;
            var existingRow = _store.Items.FirstOrDefault(i => string.Equals(i.DeviceName.Trim(), name, StringComparison.OrdinalIgnoreCase));
            // Blank Description is this app's existing "nobody's currently assigned to this
            // device" signal (the same one TransferTargetDialog's own available-device list
            // filters on) - a non-blank Description means UpsertInventoryRow would otherwise
            // silently overwrite whoever currently has it with the new hire's info.
            _existingAssignedComputer = existingRow is not null && !string.IsNullOrWhiteSpace(existingRow.Description) ? existingRow : null;

            if (_existingAssignedComputer is { } conflict)
            {
                var assignedTo = !string.IsNullOrWhiteSpace(conflict.FullName) ? conflict.FullName : conflict.Username;
                _lblComputerStatus.ForeColor = Color.Firebrick;
                _lblComputerStatus.Text = $"'{name}' is currently assigned to {(string.IsNullOrWhiteSpace(assignedTo) ? "someone" : assignedTo)} (Description: '{conflict.Description}').\n" +
                    "Continuing will reassign this device away from them and overwrite its record. Pick a different, available device unless this is an intentional reassignment.";
            }
            // Port of the PowerShell wizard's own two-color, two-line status message - tells the
            // admin up front whether Finish will UPDATE an existing inventory row for this device
            // or CREATE a new one, not just whether AD found it.
            else if (_computerFound)
            {
                _lblComputerStatus.ForeColor = Color.DarkGreen;
                _lblComputerStatus.Text = $"'{name}' found in Active Directory. Its Description will be updated.\n" +
                    (existingRow is not null
                        ? $"An existing inventory record for '{name}' will be updated."
                        : $"A new inventory record will be created for '{name}'.");
            }
            else
            {
                _lblComputerStatus.ForeColor = Color.DarkOrange;
                _lblComputerStatus.Text = $"'{name}' was NOT found in Active Directory.\n" +
                    "You can still continue - the AD user and inventory record will be created, but the computer's AD Description won't be updated until it's joined and linked later (e.g. via Match User).";
            }
        }
        catch (Exception ex)
        {
            _computerFound = false;
            _existingAssignedComputer = null;
            _lblComputerStatus.ForeColor = Color.DarkRed;
            _lblComputerStatus.Text = $"Could not check Active Directory: {ex.Message}";
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private Panel BuildInventoryStep()
    {
        var panel = new Panel { AutoScroll = true };
        var fields = InventorySchema.VisibleFieldDefs.Where(f => !ExcludedFromInventoryStep.Contains(f.Key)).ToList();
        var half = (int)Math.Ceiling(fields.Count / 2.0);
        const int rowHeight = 35;
        const int startY = 15;

        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            int labelX, ctrlX, ctrlW, row;
            if (i < half) { labelX = 15; ctrlX = 135; ctrlW = 160; row = i; }
            else { labelX = 330; ctrlX = 450; ctrlW = 160; row = i - half; }
            var y = startY + (row * rowHeight);

            panel.Controls.Add(new Label { Text = $"{field.Label}:", Location = new Point(labelX, y), Size = new Size(115, 20) });

            Control control = field.Type switch
            {
                FieldType.Dropdown => BuildInventoryDropdown(field, ctrlX, y, ctrlW),
                FieldType.DynamicDropdown => BuildInventoryDynamicDropdown(field, ctrlX, y, ctrlW),
                _ => new TextBox { Location = new Point(ctrlX, y - 3), Size = new Size(ctrlW, 20) },
            };
            panel.Controls.Add(control);
            _inventoryControls[field.Key] = control;
        }
        return panel;
    }

    private static ComboBox BuildInventoryDropdown(FieldDefinition field, int x, int y, int width)
    {
        var combo = new ComboBox { Location = new Point(x, y - 3), Size = new Size(width, 20), DropDownStyle = ComboBoxStyle.DropDownList };
        combo.Items.AddRange(field.Options);
        combo.SelectedItem = field.Default;
        return combo;
    }

    private ComboBox BuildInventoryDynamicDropdown(FieldDefinition field, int x, int y, int width)
    {
        var combo = new ComboBox { Location = new Point(x, y - 3), Size = new Size(width, 20), DropDownStyle = ComboBoxStyle.DropDown };
        combo.Items.AddRange(InventorySchema.GetDistinctFieldValues(_store.Items, field.Key).ToArray());
        return combo;
    }

    private Panel BuildReviewStep()
    {
        var panel = new Panel();
        _txtReview.Location = new Point(20, 20);
        _txtReview.Size = new Size(620, 400);
        panel.Controls.Add(_txtReview);
        return panel;
    }

    private void BuildReviewText()
    {
        var groupsText = string.Join("\r\n  ", OnboardingGroupDefaults.IncludeDefaults(_ouDn, _lstGroups.Items.Cast<string>()));
        _txtReview.Text =
            $"Name:      {AdUserNaming.FormatName(_txtLastName.Text, _txtFirstName.Text)}\r\n" +
            $"Display name: {AdUserNaming.FormatName(_txtLastName.Text, _txtFirstName.Text)}\r\n" +
            $"Staff type: {_staffType.SelectedItem}\r\n" +
            $"Account:   {_txtSam.Text.Trim()}\r\n" +
            $"Login:     {_lblUpnValue.Text}\r\n" +
            $"Email:     {_lblUpnValue.Text}\r\n" +
            "Must change password at next logon: Required\r\n" +
            $"OU:        {_ouDn}\r\n" +
            $"Manager:   {_managerDisplay}\r\n" +
            $"Ticket #:  {InventoryManager.Core.Tickets.TicketRequirement.Display(InventoryManager.App.Dialogs.RequiredTicketField.Read(_txtTicket))}\r\n" +
            $"Description: {_txtDescription.Text.Trim()}\r\n" +
            $"Office / Department: {_txtOffice.Text.Trim()}\r\n" +
            $"Job Title: {_txtJobTitle.Text.Trim()}\r\n" +
            $"Company:   {DefaultCompany}\r\n" +
            $"Usage country: {UsageCountryDisplay}\r\n" +
            $"License: {(_noCloudLicense.Checked?"No license required":_licenseProduct.Text)}\r\n" +
            $"Groups:\r\n  {groupsText}\r\n" +
            "Cloud distribution list: exampleallstaff@contoso.example (automatic separate Exchange step)\r\n" +
            (_noLaptop.Checked ? "Computer: No laptop required — add to People only.\r\n\r\n" : $"Computer:  {_txtComputer.Text.Trim()} {(_computerFound ? "(found in AD)" : "(NOT found in AD)")}\r\n\r\n") +
            "Review the details, then choose Start onboarding. Synchronization, licensing and All Staff membership continue automatically on the server.";
    }

    private Task Finish()
    {
        if (QueuedJobId is not null) return Task.CompletedTask;
        var request = new OnboardingRequest(
            TicketNumber: InventoryManager.App.Dialogs.RequiredTicketField.Read(_txtTicket),
            FirstName: _txtFirstName.Text.Trim(),
            LastName: _txtLastName.Text.Trim(),
            Description: _txtDescription.Text.Trim(),
            Office: _txtOffice.Text.Trim(),
            JobTitle: _txtJobTitle.Text.Trim(),
            Department: _txtOffice.Text.Trim(),
            Company: DefaultCompany,
            SamAccountName: _txtSam.Text.Trim(),
            UpnSuffix: _upnSuffix,
            Password: _txtPassword.Text,
            MustChangePasswordAtLogon: true,
            OrganizationalUnitDn: _ouDn ?? "",
            ManagerDistinguishedName: _managerDn ?? "",
            ManagerDisplay: _managerDisplay ?? "",
            GroupNames: _lstGroups.Items.Cast<string>().ToList(),
            ComputerName: _noLaptop.Checked ? "" : _txtComputer.Text.Trim(),
            ComputerFoundInAd: !_noLaptop.Checked && _computerFound,
            SuUsername: _suUsername)
        {
            StaffType = _staffType.SelectedItem?.ToString() ?? "Regular Staff",
            NoLaptopRequired = _noLaptop.Checked
        };

        try
        {
            var fields = _inventoryControls.ToDictionary(pair => pair.Key, pair => pair.Value switch
            {
                ComboBox { DropDownStyle: ComboBoxStyle.DropDownList } combo => $"{combo.SelectedItem}",
                ComboBox combo => combo.Text.Trim(), TextBox text => text.Text.Trim(), _ => ""
            });
            var plan=OnboardingPlan.From(request,fields) with {NoCloudLicenseRequired=_noCloudLicense.Checked,
                LicenseProduct=_licenseProduct.SelectedItem?.ToString()??"STANDARDPACK",
                ExpectedDeviceUsername=_store.Items.FirstOrDefault(i=>i.DeviceName.Equals(request.ComputerName,StringComparison.OrdinalIgnoreCase))?.Username??""};
            var queue=new OnboardingJobStore(_store.DataFilePath);
            var job=queue.Create(plan,_suUsername,_emailRequestId);
            QueuedJobId=job.Id;_queuedPassword=request.Password;
            _log($"Onboarding queued for {request.SamAccountName}. It remains incomplete until every required step is verified. Job {job.Id}.",AppLogLevel.Info);
            _allowClose=true;DialogResult=DialogResult.OK;Close();
        }
        catch(Exception ex)
        {
            _log("Could not queue onboarding: "+OnboardingRunLog.Sanitize(ex.Message),AppLogLevel.Error);
            MessageBox.Show(this,"Onboarding was not started. "+ex.Message,"Could not queue onboarding",MessageBoxButtons.OK,MessageBoxIcon.Error);
        }
        return Task.CompletedTask;
    }

    public void StartQueuedJob(IWin32Window owner,Action changed)
    {
        if(QueuedJobId is null)return;
        var form=new OnboardingJobForm(_adService,_store.DataFilePath,_suUsername,_audit,_log,QueuedJobId,_queuedPassword,changed);
        _queuedPassword=null;_txtPassword.Clear();_txtConfirmPassword.Clear();
        form.Show(owner);
    }    private static void AddLabeledControl(Panel panel, string label, Control control, int y, int width = 250)
    {
        panel.Controls.Add(new Label { Text = label, Location = new Point(30, y), Size = new Size(120, 20) });
        control.Location = new Point(160, y - 3);
        control.Size = new Size(width, 20);
        panel.Controls.Add(control);
    }
}


