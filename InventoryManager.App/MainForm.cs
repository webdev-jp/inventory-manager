using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using InventoryManager.App.Dialogs;
using InventoryManager.App.Grid;
using InventoryManager.App.Onboarding;
using InventoryManager.App.Permissions;
using InventoryManager.App.Transfer;
using InventoryManager.Core;
using InventoryManager.Core.Ad;
using InventoryManager.Core.CellPhones;
using InventoryManager.Core.Eset;
using InventoryManager.Core.Security;
using InventoryManager.Core.Logging;
using InventoryManager.Core.Models;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Transfer;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App;

/// <summary>
/// The full C# rewrite: a working tabbed inventory grid (Add/Edit/Delete, per-tab search,
/// periodic cross-session refresh) backed by the ported InventoryStore, plus the Onboarding
/// Wizard, Transfer User, and Offboarding. The two-layer login gate (Program.Main's
/// LoginGate.RunAccessGate/RunSuLogin) has already run by the time this form is constructed -
/// the AdService passed in is authenticated as the SU's own AD account, and suUsername is that
/// same operator's real username, used everywhere an AD Notes entry needs to stamp "who did this."
/// </summary>
/// <summary>A single "Move to" destination - either a real Status move, or (when
/// <see cref="DomainValue"/> is set) a Domain-field move, matching the PowerShell build's
/// $DomainMoveTarget concept (Off Domain Laptops / On Domain (CONTOSO), which set Domain instead of Status).</summary>
public sealed record MoveTarget(string Label, string? StatusKey, string? DomainValue)
{
    public bool IsDomainMove => DomainValue is not null;
}

public sealed partial class MainForm : Form
{
    private bool OwnerToolsVisible => InventoryActionPolicy.CanUseHappyFoxTicketTools(_suUsername, _basicSuView);
    private const string OffDomainTabKey = "OffDomain";
    private const string OnboardingUpnSuffix = "contoso.example";
    // Ships alongside InventoryManager.App.exe (see the <None>/CopyToOutputDirectory entry in
    // InventoryManager.App.csproj) so every admin gets it automatically with the app itself - no
    // separate manual install step, and no dependency on Program Files or any other fixed
    // install location that doesn't exist yet (there's no installer). The real defense against a
    // tampered copy is the signature check in LaunchOffboardingScript (ScriptSignatureVerifier:
    // valid Authenticode signature AND signer pinned to the Example IT Scripts cert) - the app refuses
    // to launch the file otherwise (it used to rely on -ExecutionPolicy AllSigned, replaced
    // 2026-10-08, see LaunchOffboardingScript). Maintainer
    // signed it 2026-09-15 with a self-signed "CN=Example IT Scripts" cert, trusted on this machine's
    // Root/TrustedPublisher stores (confirmed via Get-AuthenticodeSignature: Status=Valid) - the
    // same certificate needs importing on every OTHER admin's machine (or replaced with a real
    // internal AD CS-issued code-signing cert, which every domain-joined machine already trusts)
    // before this will run for them too.
    private static readonly string OffboardingScriptPath = Path.Combine(AppContext.BaseDirectory, "Offboarding2026.ps1");
    private static readonly string UserAccessViewerScriptPath = Path.Combine(AppContext.BaseDirectory, "UserAccessViewer-GUI.ps1");
    // Same "ships with the app, no separate install step" reasoning as OffboardingScriptPath above
    // - see InventoryManager.App.csproj's CopyToOutputDirectory entry for this file.
    private static readonly string DocumentationPath = Path.Combine(AppContext.BaseDirectory, "docs", "inventory-manager-guide.html");
    private const string ComputersOuDn = "OU=Domain Computers,DC=contoso,DC=local";
    private const string DisabledComputersOuDn = "OU=Disabled Computers,OU=Domain Computers,DC=contoso,DC=local";
    // Confirmed against real AD 2026-09-16 (Get-ADOrganizationalUnit under Domain Computers) -
    // "Laptop" (singular), not "Laptops".
    private const string LaptopOuDn = "OU=Laptop,OU=Domain Computers,DC=contoso,DC=local";
    private const int MaxBackups = 5;
    private static readonly TimeSpan BackupInterval = TimeSpan.FromMinutes(5);
    private const int LogExpandedWidth = 280;

    private readonly InventoryStore _store;
    private readonly NewHireRequestQueueStore _newHireRequestQueue;
    private readonly ToolStripMenuItem _menuPendingNewHires = new("New Hire Queue / History");
    private readonly BackupManager _backupManager;
    private readonly AppLogWriter _appLog;
    private readonly string _adDomainFqdn;
    private IAdService _adService;
    private string? _adOverrideUsername;
    // The SU account this session logged in with. "Clear" goes back to this - never to the Windows
    // session (Maintainer, 2026-10-19: everything is done as SU).
    private readonly AdCredentialContext? _suAdCredentials;
    private readonly string _suUsername;
    private readonly ISecurityAudit _audit;
    private readonly ExchangeSessionCache _exchangeSession = new();
    // The Microsoft Graph twin: lets later offboarding windows reuse the last Graph sign-in for up to 30 minutes (fixed, memory only).
    private readonly GraphSessionCache _graphSession = new();
    private readonly SharePointSessionCache _sharePointSession = new();
    /// <summary>Separate, unbounded, tamper-evident ledger of every inventory field change - "for
    /// when I get audited I know what happened to each user and who did what" (Maintainer,
    /// 2026-09-15). Deliberately its own log, not mixed into _audit's security-events ledger, since
    /// this is routine business activity, not a security signal.</summary>
    private readonly ISecurityAudit _inventoryAudit;
    private readonly Dictionary<string, DataGridView> _grids = new();
    private readonly Dictionary<string, TextBox> _searchBoxes = new();
    private readonly Dictionary<string, Label> _statusLabels = new();
    private readonly Dictionary<string, string> _baseFilters = new();
    private readonly Dictionary<string, bool> _contextMenuValidRow = new();
    private readonly HashSet<string> _expandedGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly ListBox _logListBox = new() { Dock = DockStyle.Fill, Font = new Font("Consolas", 8), HorizontalScrollbar = true, IntegralHeight = false };
    private bool _logCollapsed;
    private DateTime _lastKnownFileWriteTimeUtc = DateTime.MinValue;
    private TabControl _tabs = null!;
    private DateTime _appLogTailDate = DateTime.MinValue;
    private long _appLogTailLength;

    /// <summary>"People" tab (Maintainer, 2026-10-14: "devices and users have their own originality"):
    /// the same inventory regrouped by PERSON - see <see cref="PeopleView"/>. Read-only and derived,
    /// so it's rebuilt from _store.Items after every refresh and never stored.</summary>
    private readonly DoubleBufferedDataGridView _gridPeople = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        MultiSelect = true,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
    };
    private readonly TextBox _txtPeopleSearch = new() { Width = 260 };
    private readonly Label _lblPeopleStatus = new() { AutoSize = true, Margin = new Padding(16, 6, 0, 0) };
    private readonly ComboBox _cmbPeopleFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly Button _btnPeopleRefreshAd = new() { Text = "Refresh from AD", AutoSize = true };
    // Everyone in AD (title, department, OU, ...) for the All Staff tab; null until the first load finishes.
    private IReadOnlyList<AdPersonInfo>? _adPeople;
    private DateTime? _adPeopleLoadedAt;
    private string? _adPeopleError;
    private bool _adPeopleLoading;

    /// <summary>Terminations scheduled for later (shared file next to inventory.json). Nothing runs
    /// by itself: <see cref="CheckDueTerminations"/> prompts whichever admin has the app open.</summary>
    private readonly ScheduledTerminationStore _scheduledTerminations;

    /// <summary>This admin's ESET Connect login + the shared HTTP client used to move a retired
    /// computer into the ESET "Retired Devices" group (see EsetConnectClient).</summary>
    private readonly EsetSettingsStore _esetSettings;
    private readonly HttpClient _esetHttp;
    private static readonly TimeSpan TerminationPromptRepeat = TimeSpan.FromMinutes(30);
    private DateTime _nextTerminationPromptUtc = DateTime.MinValue;
    private bool _terminationPromptOpen;

    /// <summary>Cached for <see cref="ProtectedAccountCacheLifetime"/> - see
    /// GetProtectedAccountPolicy. Null until first needed.</summary>
    private ProtectedAccountPolicy? _protectedAccounts;
    private DateTime _protectedAccountsLoadedUtc = DateTime.MinValue;
    private static readonly TimeSpan ProtectedAccountCacheLifetime = TimeSpan.FromMinutes(10);

    public MainForm(string dataFilePath, IAdService adService, string suUsername, string adDomainFqdn, ISecurityAudit? audit = null, ISecurityAudit? inventoryAudit = null, string? esetSettingsPath = null, HttpMessageHandler? esetHttpHandler = null)
    {
        _store = new InventoryStore(dataFilePath);
        var sharedDataDirectory = Path.GetDirectoryName(dataFilePath) ?? ".";
        _newHireRequestQueue = new NewHireRequestQueueStore(Path.Combine(sharedDataDirectory, "new-hire-requests.json"));
        _scheduledTerminations = new ScheduledTerminationStore(Path.Combine(Path.GetDirectoryName(dataFilePath) ?? ".", "scheduled-terminations.json"));
        // Per-admin and per-PC on purpose (DPAPI-encrypted for this Windows account) - NOT next to
        // the shared inventory file. The optional parameters exist so tests never touch the real
        // profile or the real ESET.
        _esetSettings = new EsetSettingsStore(esetSettingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InventoryManagerNet", "eset-settings.json"));
        _esetHttp = esetHttpHandler is null ? new HttpClient() : new HttpClient(esetHttpHandler);
        _esetHttp.Timeout = TimeSpan.FromSeconds(60);
        _backupManager =new BackupManager(Path.Combine(Path.GetDirectoryName(dataFilePath) ?? ".", "Backups"), MaxBackups);
        _appLog = new AppLogWriter(Path.Combine(Path.GetDirectoryName(dataFilePath) ?? ".", "Logs"));
        // Baseline for TailSharedActivityLog, captured BEFORE this session writes its own first
        // line below - so that line's own bytes get folded into the baseline (via Log()'s own
        // resync) rather than replayed back to us a moment later by the tailer. Deliberately does
        // NOT backfill anything already in today's shared file from other sessions before this one
        // launched - see TailSharedActivityLog's own comment for why "live going forward" was
        // chosen over "replay today's full history."
        InitializeAppLogTailBaseline();
        _adService = adService;
        _suAdCredentials = adService.Credentials;
        _adDomainFqdn = adDomainFqdn;
        _suUsername = suUsername;
        _audit = audit ?? NullSecurityAudit.Instance;
        _inventoryAudit = inventoryAudit ?? NullSecurityAudit.Instance;

        // Mop up any SU-credential handoff file a prior run orphaned (crash, AllSigned block, or a
        // window closed before the script's own cleanup) - see TryExportSuCredentialFile.
        SweepStaleOffboardCredentialFiles();

        Icon = AppIcon.Shared;
        OperatorProcessIdentity.AssertCurrent();
        Text = "Inventory Manager — " + System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        Size = new Size(1450, 650);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(900, 400);
        WindowState = FormWindowState.Maximized;

        _tabs = new TabControl { Dock = DockStyle.Fill };
        Controls.Add(_tabs);

        // Every real status tab excludes Off-Domain devices (they surface in the dedicated Off
        // Domain tab below instead) and offers "Off Domain Laptops" as an extra Move-to option alongside
        // the other 6 real statuses - port of the PowerShell build's per-tab $DomainMoveTarget.
        foreach (var status in InventorySchema.VisibleStatuses)
        {
            var moveTargets = InventorySchema.VisibleStatuses
                .Where(s => s.Key != status.Key)
                .Select(s => new MoveTarget(s.Label, s.Key, null))
                .Append(new MoveTarget("Off Domain Laptops", null, "Off-Domain"))
                .ToList();
            // Servers (Maintainer, 2026-10-19: "when I mark an item as servers, it should move it to the Servers tab") show
            // on the Servers tab whatever their Domain is - an off-domain server must not vanish into Off Domain Laptops.
            _baseFilters[status.Key] = status.Key == "Servers"
                ? "[Status] = 'Servers'"
                : status.Key == "Current"
                    ? "[Status] = 'Current' AND [Domain] <> 'Off-Domain' AND [HasDevice] = true"
                : status.Key=="Limbo"?"[Status] = 'Limbo'":$"[Status] = '{status.Key}' AND [Domain] <> 'Off-Domain'";
            _tabs.TabPages.Add(BuildTab(status.Key, status.Label, moveTargets, hideCreateButtons: false));
        }

        // "Off Domain Laptops" is a filtered view keyed on the Domain field, not a real Status - a device
        // can be both "Device Inventory" and Off-Domain at once, so it isn't auto- or manually
        // moved into this view the way the 7 real statuses work; Add/Import are hidden since a
        // brand-new row here would need an invalid Status value ("OffDomain" isn't real).
        var offDomainMoveTargets = InventorySchema.VisibleStatuses
            .Select(s => new MoveTarget(s.Label, s.Key, null))
            .Append(new MoveTarget("On Domain (CONTOSO)", null, "CONTOSO"))
            .ToList();
        _baseFilters[OffDomainTabKey] = "[Domain] = 'Off-Domain' AND [Status] <> 'Servers' AND [Status] <> 'People' AND [Status] <> 'Limbo'";
        _tabs.TabPages.Add(BuildTab(OffDomainTabKey, "Off Domain Laptops", offDomainMoveTargets, hideCreateButtons: true));

        var accessories = new TabPage("Accessories");
        accessories.Controls.Add(new AccessoriesTab(new InventoryManager.Core.Accessories.AccessoryStore(Path.Combine(sharedDataDirectory, "accessories.json")), () => _adService, _suUsername,
            (target,summary)=>ReportTicketAction("Accessories updated",target,summary)));
        _tabs.TabPages.Add(accessories);
        _tabs.TabPages.Add(BuildPeopleTab());
        _tabs.TabPages.Add(BuildCellphonesTab());
        InitializeTicketsTab();

        // Docking order matters: Fill, then Right/Left, then Top/Bottom - an earlier-added Dock
        // claims its space first, so adding Right before Bottom/Top (matching the PS build's own
        // hard-learned control-add order) keeps the log panel from overlapping the bottom button
        // or the menu bar.
        Controls.Add(BuildLogPanel());

        // The Onboard New User button now sits in the menu bar next to Documentation (see BuildMenuStrip),
        // always visible regardless of the active tab - it replaced the full-width bar that used to be here.

        Controls.Add(BuildMenuStrip());

        LoadAndRefreshAll();
        Log($"Logged in as '{_suUsername}'.");
        Log($"Verified Windows process identity: {System.Security.Principal.WindowsIdentity.GetCurrent().Name}; PID {Environment.ProcessId}; SID {OperatorProcessIdentity.ExpectedSid}.");
        Log($"File access uses the Windows session. AD changes use signed-in SU credentials: {_suUsername}.");

        var refreshTimer = new System.Windows.Forms.Timer { Interval = 15_000 };
        refreshTimer.Tick += (_, _) =>
        {
            _ = RefreshInventoryInBackgroundAsync();
            _ = TailSharedActivityLogAsync();
            _ = CheckAutomaticOffboardingAsync();
            CheckDueTerminations();
            UpdatePendingNewHireMenuText();
        };
        refreshTimer.Start();
        FormClosed += (_, _) => refreshTimer.Dispose();

        var backupTimer = new System.Windows.Forms.Timer { Interval = (int)BackupInterval.TotalMilliseconds };
        backupTimer.Tick += async (_, _) => await CheckPeriodicBackupAsync();
        Shown += async (_, _) => await CheckPeriodicBackupAsync();
        backupTimer.Start();
        FormClosed += (_, _) => backupTimer.Dispose();

        FormClosing += MainForm_FormClosing;

        // The "it's time" prompt for scheduled offboarding: once at launch (after the window is
        // up, so the dialog has a visible parent), then again from the 15s refresh timer above.
        Shown += (_, _) => BeginInvoke(CheckDueTerminations);
        // Everyone in AD for the All Staff tab, loaded in the background once the window is up.
        Shown += (_, _) => BeginInvoke(LoadAdPeople);
        FormClosed += (_, _) => { _exchangeSession.Dispose(); _graphSession.Dispose(); _sharePointSession.Dispose(); };
        try{InitializeTicketUpdates();}catch(Exception ex){Log("Ticket email updates could not initialize: "+ex.Message,AppLogLevel.Warning);}
        InitializeRequiredTickets();
    }

    /// <summary>Records the other half of the "who was using the tool and when" audit pair -
    /// LoginSuccess is already recorded during the login gate (LoginGate.RunSuLogin) before this
    /// form ever exists; this fires whenever the operator closes the main window, by whatever
    /// route (the X button, Alt+F4, or a real Windows logoff/shutdown while the app is still
    /// open). Deliberately unconditional - even a crash-adjacent close still gets a best-effort
    /// SessionEnded entry rather than silently leaving only a login with no matching logout.</summary>
    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_automaticOffboardingRunning && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            MessageBox.Show(this, "An automatic offboarding is running. Wait for it to finish before closing Inventory Manager.", "Offboarding Running", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_queuedOffboarding is { } openQueued && e.CloseReason == CloseReason.UserClosing
            && MessageBox.Show(this,
                $"An offboarding window opened from the queue for {openQueued.Username} is still open." + Environment.NewLine + Environment.NewLine +
                "If you close Inventory Manager now, that queue entry stays at Running and will need File > Offboarding queue > Review interrupted run before it can be requeued. Close anyway?",
                "Offboarding queue", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        _offboardingBatch.Clear();
        _automaticOffboardingCancellation.Cancel();
        Log($"Logging out - '{_suUsername}' closing the session.");
        try
        {
            _audit.Record(SecurityEventType.SessionEnded, SecuritySeverity.Info, _suUsername, "", "Session ended - operator closed Inventory Manager.");
        }
        catch
        {
            // Best-effort only - never block the app from actually closing over a logging failure.
        }
    }

    private MenuStrip BuildMenuStrip()
    {
        var menuStrip = new MenuStrip { Dock = DockStyle.Top };
        var fileMenu = new ToolStripMenuItem("File");
        var runAudit=OwnerMenu("Run Audit…");
        runAudit.Click+=(_,_)=>ShowRunAudit();fileMenu.DropDownItems.Add(runAudit);
        var outlookFoldersMenu = new ToolStripMenuItem("Outlook folders...");
        outlookFoldersMenu.Click += (_, _) => ShowOutlookFolders();
        var loanerTicketQueueMenu = OwnerMenu("Loaner ticket email updates...");
        loanerTicketQueueMenu.Click += (_, _) => ShowLoanerTicketEmailUpdates();
        fileMenu.DropDownItems.AddRange([outlookFoldersMenu, loanerTicketQueueMenu]);
        _ticketUpdatesMenu=RestrictedMenu("Ticket email updates...",RestrictedInventoryAction.TicketEmailUpdates);
        _ticketUpdatesMenu.Click+=(_,_)=>ShowTicketUpdates();fileMenu.DropDownItems.Add(_ticketUpdatesMenu);
        var happyFoxActions = OwnerMenu("HappyFox action updates…");
        happyFoxActions.Click += (_, _) => ShowTicketUpdates(happyFoxAccountsOnly: true);
        fileMenu.DropDownItems.Add(happyFoxActions);
        var onBehalfTicket=OwnerMenu("New Ticket");
        onBehalfTicket.Click+=(_,_)=>ShowCreateOnBehalfTicket();fileMenu.DropDownItems.Add(onBehalfTicket);
        var repairHistory = OwnerMenu("Successful profile repairs…");
        repairHistory.Click += (_, _) => ShowSuccessfulProfileRepairs(this);
        fileMenu.DropDownItems.Add(repairHistory);
        var splashtopAccountMenu = OwnerMenu("Splashtop account...");
        splashtopAccountMenu.Click += (_, _) => ConfigureSplashtopAccount();
        fileMenu.DropDownItems.Add(splashtopAccountMenu);
        var monthlyReport=OwnerMenu("Monthly inventory Excel export...");
        monthlyReport.Click+=(_,_)=>new InventoryManager.App.Dialogs.MonthlyInventoryReportDialog(_store.DataFilePath,message=>Log(message,AppLogLevel.Info)).Show(this);
        fileMenu.DropDownItems.Add(monthlyReport);

        var menuRestore = OwnerMenu("Restore from Backup...");
        menuRestore.Click += (_, _) => ShowRestoreBackupDialog();
        fileMenu.DropDownItems.Add(menuRestore);

        var menuOpenBackups = OwnerMenu("Open Backups Folder");
        menuOpenBackups.Click += (_, _) => OpenBackupsFolder();
        fileMenu.DropDownItems.Add(menuOpenBackups);

        fileMenu.DropDownItems.Add(new ToolStripSeparator());

        var menuAdSync = new ToolStripMenuItem("Active Directory Sync...");
        menuAdSync.Click += (_, _) => ShowActiveDirectorySyncDialog();
        fileMenu.DropDownItems.Add(menuAdSync);

        var menuSearchAd = new ToolStripMenuItem("Search Active Directory...") { Visible = false };   // hidden for now (Maintainer, 2026-10-19) - to revisit
        menuSearchAd.Click += (_, _) => ShowAdUserSearchDialog();
        fileMenu.DropDownItems.Add(menuSearchAd);

        var menuDuplicates = OwnerMenu("Find Duplicate Devices...");
        menuDuplicates.Click += (_, _) => ShowDuplicateDevicesDialog();
        fileMenu.DropDownItems.Add(menuDuplicates);

        var menuImportCellPhones = new ToolStripMenuItem("Import Cell Phone Numbers...") { Visible = false };   // hidden for now (Maintainer, 2026-10-19)
        menuImportCellPhones.Click += (_, _) => ShowCellPhoneImportDialog();
        fileMenu.DropDownItems.Add(menuImportCellPhones);

        fileMenu.DropDownItems.Add(new ToolStripSeparator());
        _menuPendingNewHires.Click += (_, _) => ShowPendingNewHireRequests();
        fileMenu.DropDownItems.Add(_menuPendingNewHires);
        var choosePaf = OwnerMenu("Find HappyFox PAF…");
        choosePaf.Click += (_, _) => { if (OwnerToolsVisible) ChooseHappyFoxOnboardingTicket(); };
        fileMenu.DropDownItems.Add(choosePaf);

        fileMenu.DropDownItems.Add(new ToolStripSeparator());

        var menuOnboard = new ToolStripMenuItem("Onboard New User...") { ShortcutKeys = Keys.Control | Keys.N };
        menuOnboard.Click += (_, _) => { _activeTaskTicket=""; ChooseHappyFoxOnboardingTicket(); };
        fileMenu.DropDownItems.Add(menuOnboard);
        var onboardingQueue = new ToolStripMenuItem("Onboarding status...");
        onboardingQueue.Click += (_, _) => ShowOnboardingQueue();
        fileMenu.DropDownItems.Add(onboardingQueue);
        var returnQueue=OwnerMenu("Return to work queue / Retry incomplete...");
        returnQueue.Click+=(_,_)=>ShowReturnToWorkQueue();fileMenu.DropDownItems.Add(returnQueue);
        var pushDeltaSync = new ToolStripMenuItem("Push sync...");
        pushDeltaSync.Click += (_, _) => new DeltaSyncDialog(_adService, _suUsername, _audit, Log).Show(this);
        fileMenu.DropDownItems.Add(pushDeltaSync);

        var menuCopyPermissions = new ToolStripMenuItem("Copy User Permissions...") { Visible = false };   // hidden from the File menu only (Maintainer, 2026-10-19); other entry points are untouched
        menuCopyPermissions.Click += (_, _) => OpenCopyPermissions(null);
        fileMenu.DropDownItems.Add(menuCopyPermissions);

        var menuScheduledTerminations = OwnerMenu("Scheduled Offboarding...");
        menuScheduledTerminations.Click += (_, _) => ShowScheduledTerminations(null);
        fileMenu.DropDownItems.Add(menuScheduledTerminations);
        var queueMenu = new ToolStripMenuItem("Offboarding queue...");
        queueMenu.Click += (_, _) => ShowOffboardingQueue();
        fileMenu.DropDownItems.Add(queueMenu);
        var stopQueue = OwnerMenu("Stop queue after current person");
        stopQueue.Click += (_, _) => { if(!OwnerToolsVisible)return; _offboardingBatch.Clear(); Log("Offboarding queue batch will stop after the current person. Unstarted entries remain queued."); };
        fileMenu.DropDownItems.Add(stopQueue);
        var signOutCloud = new ToolStripMenuItem("Sign out of cloud session") { Visible = false };
        signOutCloud.Click += (_, _) => SignOutOfCloudSession();
        fileMenu.DropDownItems.Add(signOutCloud);
        var cloudOffboarding = new ToolStripMenuItem("Offboarding Cloud Authentication...") { Visible = false };   // hidden for now (2026-10-19)
        cloudOffboarding.Click += (_, _) => ConfigureOffboardingCloud();
        fileMenu.DropDownItems.Add(cloudOffboarding);

        var menuEset = new ToolStripMenuItem("ESET Connection...") { Visible = false };   // hidden for now (2026-10-19); the retire-move just logs "not set up"
        menuEset.Click += (_, _) =>
        {
            using var dialog = new EsetConnectionDialog(_esetSettings, _esetHttp);
            dialog.ShowDialog(this);
        };
        fileMenu.DropDownItems.Add(menuEset);

        var menuSetAdCred = new ToolStripMenuItem("Run AD Actions As...") { Visible = false };   // hidden for now (2026-10-19)
        menuSetAdCred.Click += (_, _) => ShowAdCredentialDialog();
        fileMenu.DropDownItems.Add(menuSetAdCred);

        var menuClearAdCred = new ToolStripMenuItem("Use My Windows Session for AD") { Visible = false };   // hidden for now (2026-10-19); Clear now returns to the SU login anyway
        menuClearAdCred.Click += (_, _) => ClearAdCredential();
        fileMenu.DropDownItems.Add(menuClearAdCred);

        fileMenu.DropDownOpening += (_, _) =>
        {
            menuSetAdCred.Text = _adOverrideUsername is not null ? $"Run AD Actions As... (currently: {_adOverrideUsername})" : "Run AD Actions As...";
            menuClearAdCred.Enabled = _adOverrideUsername is not null;
            menuScheduledTerminations.Text = ScheduledTerminationsMenuText();
            // Scheduled Offboarding and Pending New Hires only appear when there is someone in them (2026-10-19).
            menuScheduledTerminations.Visible = OwnerToolsVisible && HasScheduledTerminationsToShow();
            UpdateCloudSessionMenu(signOutCloud);
            UpdatePendingNewHireMenuText();
            MenuLayout.CleanSeparators(fileMenu.DropDownItems);
        };

        menuStrip.Items.Add(fileMenu);

        var securityMenu = OwnerMenu("Security");
        var menuVerifyLog = new ToolStripMenuItem("Verify Security Log...");
        menuVerifyLog.Click += (_, _) => { if(OwnerToolsVisible)VerifyAuditLog(_audit, "Security Log"); };
        securityMenu.DropDownItems.Add(menuVerifyLog);
        var menuViewEvents = new ToolStripMenuItem("View Recent Security Events...");
        menuViewEvents.Click += (_, _) => { if(OwnerToolsVisible)ShowRecentAuditEvents(_audit, "Security Log"); };
        securityMenu.DropDownItems.Add(menuViewEvents);
        securityMenu.DropDownItems.Add(new ToolStripSeparator());
        var menuVerifyChangeLog = new ToolStripMenuItem("Verify Inventory Change Log...");
        menuVerifyChangeLog.Click += (_, _) => { if(OwnerToolsVisible)VerifyAuditLog(_inventoryAudit, "Inventory Change Log"); };
        securityMenu.DropDownItems.Add(menuVerifyChangeLog);
        var menuViewChanges = new ToolStripMenuItem("View Recent Inventory Changes...");
        menuViewChanges.Click += (_, _) => { if(OwnerToolsVisible)ShowRecentAuditEvents(_inventoryAudit, "Inventory Change Log"); };
        securityMenu.DropDownItems.Add(menuViewChanges);
        securityMenu.DropDownOpening+=(_,_)=>MenuLayout.CleanSeparators(securityMenu.DropDownItems);
        menuStrip.Items.Add(securityMenu);

        // A plain top-level item (no dropdown), not nested under File - Maintainer asked for it to
        // sit right next to Security as its own one-click button, not tucked away in a submenu.
        var menuDocumentation = new ToolStripMenuItem("Documentation");
        menuDocumentation.Click += (_, _) => OpenDocumentation();
        menuStrip.Items.Add(menuDocumentation);

        // Maintainer, 2026-10-19: the full-width "Onboard New User" bar at the bottom is gone; a normal-sized
        // button sits here next to Documentation instead (still always visible, whatever tab is open).
        var btnOnboardTop = new ToolStripMenuItem("Onboard New User")
        {
            BackColor = Color.FromArgb(0, 120, 215),
            ForeColor = Color.White,
            Font = new Font(menuStrip.Font, FontStyle.Bold),
            Margin = new Padding(10, 1, 0, 1),
            Padding = new Padding(8, 0, 8, 0),
            ToolTipText = "Start the Onboard New User wizard (Ctrl+N)",
        };
        btnOnboardTop.Click += (_, _) => ChooseHappyFoxOnboardingTicket();
        menuStrip.Items.Add(btnOnboardTop);
        var btnNewTicketTop=OwnerMenu("New Ticket");
        btnNewTicketTop.BackColor=Color.FromArgb(25,125,65);
        btnNewTicketTop.ForeColor=Color.White;
        btnNewTicketTop.Font=new Font(menuStrip.Font,FontStyle.Bold);
        btnNewTicketTop.Margin=new Padding(8,1,0,1);
        btnNewTicketTop.Padding=new Padding(8,0,8,0);
        btnNewTicketTop.ToolTipText="Create a HappyFox ticket";
        btnNewTicketTop.Click+=(_,_)=>ShowCreateOnBehalfTicket();
        menuStrip.Items.Add(btnNewTicketTop);
        AddBasicViewOption(menuStrip);
        _onboardingStatusMenu=new ToolStripMenuItem("Onboarding status");
        _onboardingStatusMenu.Click+=(_,_)=>ShowOnboardingQueue();
        menuStrip.Items.Add(_onboardingStatusMenu);
        FormClosed+=(_,_)=>_onboardingNotification?.Dispose();


        return menuStrip;
    }

    /// <summary>Opens the User Guide that ships alongside the app (see DocumentationPath /
    /// InventoryManager.App.csproj) in the operator's default browser - works offline, on any
    /// admin's machine, with no dependency on the separately published claude.ai artifact or a
    /// network share being reachable.</summary>
    private void OpenDocumentation()
    {
        if (!File.Exists(DocumentationPath))
        {
            MessageBox.Show(this, $"Documentation file not found at:\r\n{DocumentationPath}", "Documentation", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        try
        {
            OperatorShell.OpenDocument(DocumentationPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the documentation: {ex.Message}", "Documentation", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowActiveDirectorySyncDialog()
    {
        using var dialog = new ActiveDirectorySyncDialog(_adService, _store, SaveAndRefresh, Log, PrepareDeviceImportAsync);
        dialog.FormClosed += (_, _) => BeginInvoke(LoadAdPeople);
        dialog.ShowDialog(this);
    }

    private void ShowAdUserSearchDialog()
    {
        using var dialog = new AdUserSearchDialog(_adService);
        dialog.ShowDialog(this);
    }

    private void ShowDuplicateDevicesDialog()
    {
        if(!OwnerToolsVisible)return;
        using var dialog = new DuplicateDevicesDialog(_store, SaveAndRefresh, SelectRowInGrid, msg => Log(msg));
        dialog.ShowDialog(this);
    }

    /// <summary>Maintainer, 2026-09-23: "I have a list of cell phones in a csv... match what cell
    /// phone belongs to what user and I can manually update the inventory." Picks the file here
    /// (same convention as ImportItemsCsv), parses and matches it against Device Inventory by
    /// name (see CellPhoneMatcher), then hands the result to CellPhoneImportDialog for review -
    /// nothing is written to any record until the operator explicitly applies rows there.</summary>
    private void ShowCellPhoneImportDialog()
    {
        using var ofd = new OpenFileDialog { Filter = "CSV Files (*.csv)|*.csv|All Files (*.*)|*.*" };
        if (ofd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        List<CellPhoneCsvRow> csvRows;
        try
        {
            var content = File.ReadAllText(ofd.FileName);
            csvRows = CellPhoneCsvParser.Parse(content);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not read '{Path.GetFileName(ofd.FileName)}': {ex.Message}", "Import Cell Phone Numbers", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (csvRows.Count == 0)
        {
            MessageBox.Show(this, "No usable rows found in that file.", "Import Cell Phone Numbers", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Matched to PEOPLE (inventory + everyone in AD once loaded), not to device rows: someone with no
        // device - or no inventory record at all - can still be given their number.
        // Limited to people who have a record on the Device Inventory or Off Domain Laptops tab (Maintainer, 2026-10-19);
        // everyone else - AD-only people, Disabled Devices, Servers - is left out of the matching.
        var people = PeopleView.Build(_store.Items, _adPeople).Where(PeopleView.IsInCurrentOrOffDomain).ToList();
        var matchResult = CellPhonePersonMatcher.Match(csvRows, people);
        Log($"Opened cell phone import from '{Path.GetFileName(ofd.FileName)}': {csvRows.Count} row(s) - {matchResult.Matched.Count} matched, {matchResult.Ambiguous.Count} ambiguous, {matchResult.Unmatched.Count} unmatched.");

        using var dialog = new CellPhoneImportDialog(matchResult, people, _store.Items, _adPeople is not null, SaveAndRefresh, msg => Log(msg));
        dialog.ShowDialog(this);
    }

    private TabPage BuildPeopleTab()
    {
        var tab = new TabPage("All Staff");
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(8, 6, 8, 0) };
        top.Controls.Add(new Label { Text = "Search:", AutoSize = true, Margin = new Padding(0, 6, 4, 0) });
        top.Controls.Add(_txtPeopleSearch);
        top.Controls.Add(new Label { Text = "Show:", AutoSize = true, Margin = new Padding(12, 6, 4, 0) });
        _cmbPeopleFilter.Items.AddRange(PeopleFilters);
        _cmbPeopleFilter.SelectedIndex = 0;
        top.Controls.Add(_cmbPeopleFilter);
        _btnPeopleRefreshAd.Margin = new Padding(12, 0, 0, 0);
        top.Controls.Add(_btnPeopleRefreshAd);
        var addDistribution = new Button { Text = "Add to distribution list...", AutoSize = true, Margin = new Padding(8, 0, 0, 0) };
        addDistribution.Visible=OwnerToolsVisible;_ownerViewControls.Add(addDistribution);
        addDistribution.Click += (_, _) => ChangePeopleDistributionLists();
        top.Controls.Add(addDistribution);
        var removeDistribution = new Button { Text = "Remove from distribution list...", AutoSize = true, Margin = new Padding(8, 0, 0, 0) };
        removeDistribution.Visible=OwnerToolsVisible;_ownerViewControls.Add(removeDistribution);
        removeDistribution.Click += (_, _) => ChangePeopleDistributionLists("Remove");
        top.Controls.Add(removeDistribution);
        top.Controls.Add(_lblPeopleStatus);

        _gridPeople.Columns.Add("LastName", "Last Name");
        _gridPeople.Columns.Add("FirstName", "First Name");
        _gridPeople.Columns.Add("Username", "Username");
        _gridPeople.Columns.Add("Title", "Job Title");
        _gridPeople.Columns.Add("Department", "Department");
        _gridPeople.Columns.Add("Ou", "Where in AD (OU)");
        _gridPeople.Columns.Add("Devices", "Devices");
        _gridPeople.Columns.Add("CellPhone", "Cellphone #");
        _gridPeople.Columns.Add("State", "Status");
        _gridPeople.Columns.Add("Reason", "Why no active device");
        _gridPeople.Columns["LastName"]!.FillWeight = 60;
        _gridPeople.Columns["FirstName"]!.FillWeight = 50;
        _gridPeople.Columns["Username"]!.FillWeight = 50;
        _gridPeople.Columns["Title"]!.FillWeight = 70;
        _gridPeople.Columns["Department"]!.FillWeight = 60;
        _gridPeople.Columns["Ou"]!.FillWeight = 70;
        _gridPeople.Columns["Devices"]!.FillWeight = 110;
        _gridPeople.Columns["CellPhone"]!.FillWeight = 50;
        _gridPeople.Columns["State"]!.FillWeight = 70;
        _gridPeople.Columns["Reason"]!.FillWeight = 140;
        var peopleSearchTimer = new System.Windows.Forms.Timer { Interval = 170 };
        peopleSearchTimer.Tick += (_, _) =>
        {
            peopleSearchTimer.Stop();
            RefreshPeopleTab(refreshCellphones: false);
        };
        _txtPeopleSearch.TextChanged += (_, _) => { peopleSearchTimer.Stop(); peopleSearchTimer.Start(); };
        _cmbPeopleFilter.SelectedIndexChanged += (_, _) => RefreshPeopleTab(refreshCellphones: false);
        FormClosed += (_, _) => peopleSearchTimer.Dispose();
        _btnPeopleRefreshAd.Click += (_, _) => LoadAdPeople();
        _gridPeople.CellDoubleClick += (_, e) =>
        {
            _activeTaskTicket = "";
            if (e.RowIndex >= 0 && _gridPeople.Rows[e.RowIndex].Tag is PersonSummary person)
            {
                ShowPersonDetails(person);
            }
        };

        // Person-only records now live in All Staff; retain the actions that used to be
        // reachable from their No PC row in Device Inventory.
        var personMenu = new ContextMenuStrip();
        var changePersonName=OwnerMenu("Change name…");
        changePersonName.Click+=(_,_)=>{if(SelectedPeoplePerson() is {} selected)ChangePersonName(selected.Username);};
        personMenu.Items.Add(changePersonName);
        var editPerson = new ToolStripMenuItem("Edit person record...");
        var transferPerson = new ToolStripMenuItem("Transfer User...");
        var assignLaptopPerson = new ToolStripMenuItem("Assign Laptop...");
        assignLaptopPerson.Click += (_, _) => AssignLaptopForPerson();
        var copyPermissionsPerson = new ToolStripMenuItem("Copy This User's Permissions...");
        var viewAccessPerson = OwnerMenu("View User's Access...");
        var offboardPerson = new ToolStripMenuItem("Offboard User...");
        var schedulePerson = OwnerMenu("Schedule Offboarding...");
        var forceOffboardPerson=OwnerMenu("Force complete offboarding...");
        forceOffboardPerson.Click+=(_,_)=>{if(SelectedPeoplePerson() is {} selected)ForceCompleteSavedOffboarding(selected.Username);};
        personMenu.Items.Add(forceOffboardPerson);
        var restoreOffboardPerson=OwnerMenu("Restore / retry offboarding undo...");
        restoreOffboardPerson.Click+=(_,_)=>{if(SelectedPeoplePerson() is {} selected)RestoreSavedOffboarding(selected.Username);};
        personMenu.Items.Add(restoreOffboardPerson);
        var assignLoanerPerson = new ToolStripMenuItem("Assign Loaner...");
        assignLoanerPerson.Click += (_, _) => AssignLoanerForPerson();
        var returnLoanerPerson = new ToolStripMenuItem("Return Loaner / Restore Original...");
        returnLoanerPerson.Click += (_, _) => ReturnLoanerForPerson();
        personMenu.Items.AddRange([assignLoanerPerson, returnLoanerPerson]);
        var cancelLoanerPerson=OwnerMenu("Cancel loaner arrangement...");
        cancelLoanerPerson.Click+=(_,_)=>CancelLoanerForPerson();
        personMenu.Items.Add(cancelLoanerPerson);
        var retryLoanerEmail = OwnerMenu("Retry loaner ticket email...");
        retryLoanerEmail.Click += (_, _) => RetryPersonLoanerTicketEmail();
        personMenu.Items.Add(retryLoanerEmail);
        var linkPersonTicket = OwnerMenu("Link record / loaner to ticket...");
        linkPersonTicket.Click += (_, _) => LinkPersonRecordTicket();
        personMenu.Items.Add(linkPersonTicket);
        var queuePerson = OwnerMenu("Add selected people to offboarding queue...");
        queuePerson.Click += (_, _) => AddPeopleToOffboardingQueue();
        personMenu.Items.Add(queuePerson);
        var historyPerson = OwnerMenu("View Change History...");
        var resetPassword = new ToolStripMenuItem("Reset AD password and unlock...");
        var unlockAccount = new ToolStripMenuItem("Unlock account...");
        var reenablePerson = OwnerMenu("Re-enable user / Return to work...");
        var repairProfile = OwnerMenu("Repair Microsoft 365 profile…");
        repairProfile.Click+=(_,_)=>{if(SelectedPeoplePerson() is {} person)RepairPersonProfile(person.Username);};
        personMenu.Items.Add(repairProfile);
        reenablePerson.Click += (_, _) => { if (SelectedPeoplePerson() is { } person) ReenablePerson(person.Username); };
        var splashtopPerson = OwnerMenu("Connect via Splashtop...");
        var splashtopSetupPerson = OwnerMenu("Splashtop account...");
        splashtopPerson.Click += (_, _) => SplashtopForPerson(false);
        splashtopSetupPerson.Click += (_, _) => SplashtopForPerson(true);
        personMenu.Items.AddRange([splashtopPerson, splashtopSetupPerson]);
        var addDistributionPerson = OwnerMenu("Add selected people to distribution list...");
        addDistributionPerson.Click += (_, _) => ChangePeopleDistributionLists();
        var removeDistributionPerson = OwnerMenu("Remove selected people from distribution list...");
        removeDistributionPerson.Click += (_, _) => ChangePeopleDistributionLists("Remove");
        var removeLicensesPerson = OwnerMenu("Remove a license from selected people...");
        removeLicensesPerson.Click += (_, _) => ChangePeopleDistributionLists("Remove", "License");
        personMenu.Items.Add(removeLicensesPerson);
        InventoryItem? SelectedPersonRecord() => _gridPeople.SelectedRows.Count == 1
            && _gridPeople.SelectedRows[0].Tag is PersonSummary person
                ? person.Records.OrderBy(r => InventorySchema.IsNoDevice(r.DeviceName) ? 0 : r.Status == "Current" ? 1 : 2)
                    .Select(r => _store.Items.FirstOrDefault(i => i.Id == r.Id)).OfType<InventoryItem>().FirstOrDefault()
                : null;
        personMenu.Opening += (_, _) =>
        {
            var record = SelectedPersonRecord();
            var selectedPerson = SelectedPeoplePerson();
            addDistributionPerson.Enabled = _gridPeople.SelectedRows.Count > 0;
            removeDistributionPerson.Enabled = _gridPeople.SelectedRows.Count > 0;
            removeLicensesPerson.Enabled = _gridPeople.SelectedRows.Count > 0;
            addDistributionPerson.Text = _gridPeople.SelectedRows.Count == 1 ? "Add this person to distribution list..." : "Add selected people to distribution list...";
            removeDistributionPerson.Text = _gridPeople.SelectedRows.Count == 1 ? "Remove this person from distribution list..." : "Remove selected people from distribution list...";
            var hasUsername = !string.IsNullOrWhiteSpace(selectedPerson?.Username);
            assignLaptopPerson.Visible=selectedPerson is not null && selectedPerson.Devices.Count==0;
            assignLaptopPerson.Enabled = hasUsername && _gridPeople.SelectedRows.Count==1 && !selectedPerson!.IsAdDisabled && selectedPerson.Source!=PersonSource.InventoryNotInAd && !_deviceTransferRunning;
            repairProfile.Enabled=OwnerToolsVisible&&hasUsername&&_gridPeople.SelectedRows.Count==1;
            forceOffboardPerson.Enabled=OwnerToolsVisible&&hasUsername&&_gridPeople.SelectedRows.Count==1;
            restoreOffboardPerson.Enabled=OwnerToolsVisible&&hasUsername&&_gridPeople.SelectedRows.Count==1;
            changePersonName.Enabled=hasUsername&&_gridPeople.SelectedRows.Count==1;
            var hasLoaner = selectedPerson?.Records.Any(r => LoanerAssignment.Get(r) is not null) == true;
            assignLoanerPerson.Enabled = hasUsername && !hasLoaner && selectedPerson!.Records.Any(r => r.Status == "Current" && !InventorySchema.IsNoDevice(r.DeviceName));
            returnLoanerPerson.Enabled = hasUsername && hasLoaner;
            cancelLoanerPerson.Visible=OwnerToolsVisible&&hasUsername&&hasLoaner;
            cancelLoanerPerson.Enabled=!_loanerChangeRunning;
            retryLoanerEmail.Enabled = hasUsername && hasLoaner;
            editPerson.Enabled = selectedPerson is not null;
            linkPersonTicket.Enabled = selectedPerson is not null;
            transferPerson.Enabled = hasUsername || record is not null;
            copyPermissionsPerson.Enabled = viewAccessPerson.Enabled = offboardPerson.Enabled = schedulePerson.Enabled = hasUsername;
            historyPerson.Enabled = selectedPerson is not null;
            schedulePerson.Text = hasUsername && HasPendingScheduledTermination(selectedPerson!.Username) ? "Edit Scheduled Offboarding..." : "Schedule Offboarding...";
            resetPassword.Enabled = _gridPeople.SelectedRows.Count == 1
                && _gridPeople.SelectedRows[0].Tag is PersonSummary person
                && !string.IsNullOrWhiteSpace(person.Username) && !person.IsAdDisabled
                && person.Source != PersonSource.InventoryNotInAd;
            unlockAccount.Enabled = resetPassword.Enabled;
            reenablePerson.Enabled = _gridPeople.SelectedRows.Count == 1 && hasUsername && selectedPerson!.IsAdDisabled
                && selectedPerson.Source != PersonSource.InventoryNotInAd;
            splashtopPerson.Enabled = splashtopSetupPerson.Enabled = _gridPeople.SelectedRows.Count == 1
                && selectedPerson?.Records.Any(r => !InventorySchema.IsNoDevice(r.DeviceName)) == true;
        };
        editPerson.Click += (_, _) => { if (SelectedPeoplePerson() is { } person) ShowPersonDetails(person, "Edit record"); };
        transferPerson.Click += (_, _) => InvokePeopleRecordAction("Transfer User", TransferInventoryUser);
        copyPermissionsPerson.Click += (_, _) => { if (SelectedPeoplePerson() is { } person) CopyPermissionsForUser(person.Username); };
        viewAccessPerson.Click += (_, _) => { if (SelectedPeoplePerson() is { } person) ViewAccessForUser(person.Username); };
        offboardPerson.Click += (_, _) => InvokePeopleRecordAction("Offboard User", record => StartOffboarding(record));
        schedulePerson.Click += (_, _) => InvokePeopleRecordAction("Schedule Offboarding", ScheduleOffboardingForRecord);
        historyPerson.Click += (_, _) => { if (SelectedPeoplePerson() is { } person) ShowPersonChangeHistory(person); };
        resetPassword.Click += (_, _) =>
        {
            if (_gridPeople.SelectedRows.Count != 1 || _gridPeople.SelectedRows[0].Tag is not PersonSummary person) return;
            var ad = new AdService(_adDomainFqdn, _suAdCredentials);
            using var dialog = new ResetAdPasswordDialog(new PasswordResetService(ad, _audit, _suUsername), person.Username);
            dialog.ShowDialog(this);
            if (dialog.Outcome is { } outcome) Log(outcome);
        };
        unlockAccount.Click += (_, _) =>
        {
            if (SelectedPeoplePerson() is not { } person) return;
            var ad = new AdService(_adDomainFqdn, _suAdCredentials);
            using var dialog = new UnlockAdAccountDialog(new AccountUnlockService(ad, _audit, _suUsername), person.Username,
                _adDomainFqdn, Path.Combine(Path.GetDirectoryName(_store.DataFilePath)!, "Logs", "AccountUnlock"));
            dialog.ShowDialog(this);
            if (dialog.Outcome is { } outcome) Log(outcome);
        };
        personMenu.Items.AddRange([editPerson, assignLaptopPerson, transferPerson, copyPermissionsPerson, viewAccessPerson, offboardPerson, schedulePerson, historyPerson, new ToolStripSeparator(), reenablePerson, unlockAccount, resetPassword, addDistributionPerson, removeDistributionPerson]);
        personMenu.Opening+=(_,_)=>MenuLayout.CleanSeparators(personMenu.Items);
        _gridPeople.ContextMenuStrip = personMenu;
        _gridPeople.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
            {
                if (_gridPeople.Rows[e.RowIndex].Selected) return;
                _gridPeople.ClearSelection();
                _gridPeople.Rows[e.RowIndex].Selected = true;
                _gridPeople.CurrentCell = _gridPeople.Rows[e.RowIndex].Cells[e.ColumnIndex >= 0 ? e.ColumnIndex : 0];
            }
        };

        tab.Controls.Add(_gridPeople);
        tab.Controls.Add(top);
        return tab;
    }

    private PersonSummary? SelectedPeoplePerson() => _gridPeople.SelectedRows.Count == 1
        ? _gridPeople.SelectedRows[0].Tag as PersonSummary : null;

    private void ChangePeopleDistributionLists(string operation = "Add", string batchKind = "Distribution")
    {
        if(!OwnerToolsVisible)return;
        if (operation is not ("Add" or "Remove")) throw new ArgumentException("Unsupported distribution-list operation.");
        if (batchKind is not ("Distribution" or "License") || (batchKind == "License" && operation != "Remove")) throw new ArgumentException("Unsupported bulk action.");
        var action = batchKind == "License" ? "Remove a license from selected people" : operation == "Remove" ? "Remove from distribution list" : "Add to distribution list";
        var people = _gridPeople.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<PersonSummary>()
            .DistinctBy(p => p.Username, StringComparer.OrdinalIgnoreCase).OrderBy(p => p.LastName).ThenBy(p => p.FirstName).ToArray();
        if (people.Length == 0) { MessageBox.Show(this, "Select people first. Hold Ctrl or Shift to select multiple rows.", action); return; }
        if (people.Any(p => string.IsNullOrWhiteSpace(p.Username) || p.Source == PersonSource.InventoryNotInAd || (operation == "Add" && p.IsAdDisabled)))
        { MessageBox.Show(this, operation == "Add" ? "Select people with enabled AD accounts. Remove disabled or inventory-only entries from the selection." : "Select people with linked AD accounts. Inventory-only entries cannot be changed.", action); return; }
        var users = people.Select(p => p.Username).ToArray();
        var batch = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(
            people.Select(p => new { p.Username, Display = AdUserNaming.FormatName(p.LastName, p.FirstName) }))));
        // Keep the command comfortably within Windows' process command-line length limit.
        if (batch.Length > 18000) { MessageBox.Show(this, "Please select fewer people for one batch.", action); return; }
        var ad = new AdService(_adDomainFqdn, _suAdCredentials);
        var selectionTitle = people.Length == 1 ? AdUserNaming.FormatName(people[0].LastName, people[0].FirstName) + " (" + users[0] + ")" : $"{people.Length} people";
        using var dialog = new Form { Text = $"{action} — {selectionTitle}", Size = new Size(1100, 850), MinimumSize = new Size(900, 650), StartPosition = FormStartPosition.CenterParent };
        var host = new AccessViewerHostPanel((panel, started) => LaunchAccessViewer(users[0], panel, started, batch, operation, batchKind),
            new DistributionMembershipBridge(ad, _audit, _suUsername, users[0], users, operation, _exchangeSession, batchKind));
        dialog.Controls.Add(host);
        dialog.Shown += (_, _) => host.EnsureStarted();
        dialog.FormClosing += (_, e) =>
        {
            if (!host.IsChangingMemberships) return;
            e.Cancel = true;
            MessageBox.Show(dialog, "Wait for the changes to finish. Use Cancel in the viewer to stop before the next change.", "Update in progress");
        };
        Log($"Opened {batchKind} {operation} action for {people.Length} selected {(people.Length == 1 ? "person" : "people")}: {string.Join(", ", users)}.");
        dialog.ShowDialog(this);
    }

    private void InvokePeopleRecordAction(string actionName, Action<InventoryItem> action)
    {
        if (SelectedPeoplePerson() is not { } person) return;
        if (!string.IsNullOrWhiteSpace(person.Username) && RefuseIfProtectedAccount(person.Username, actionName)) return;
        try
        {
            var record = ResolvePeopleRecord(person);
            if (record is not null) action(record);
        }
        catch (Exception ex)
        {
            Log($"{actionName} for '{person.Username}' could not continue: {ex.Message}", AppLogLevel.Error);
            MessageBox.Show(this, ex.Message, actionName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private InventoryItem? ResolvePeopleRecord(PersonSummary person)
    {
        var recordIds = person.Records.Select(r => r.Id).ToHashSet();
        var records = _store.Items.Where(r => recordIds.Contains(r.Id)
            || (!string.IsNullOrWhiteSpace(person.Username) && string.Equals(r.Username, person.Username, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(r => r.Status == "Current" && !InventorySchema.IsNoDevice(r.DeviceName) ? 0 : InventorySchema.IsNoDevice(r.DeviceName) ? 2 : 1).ToList();
        InventoryItem PrepareRecord(InventoryItem record)
        {
            record = _store.Items.FirstOrDefault(r => r.Id == record.Id)
                ?? throw new InvalidOperationException("This linked record no longer exists. Refresh All Staff before continuing.");
            if (!string.IsNullOrWhiteSpace(person.Username))
            {
                if (!string.IsNullOrWhiteSpace(record.Username) && !string.Equals(record.Username, person.Username, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This linked record belongs to a different AD account. Refresh All Staff before continuing.");
                if (string.IsNullOrWhiteSpace(record.Username) && person.Ad is not null)
                {
                    record.Username = person.Username;
                    SaveAndRefresh();
                    return _store.Items.First(r => r.Id == record.Id);
                }
            }
            return record;
        }
        if (records.Count == 1) return PrepareRecord(records[0]);
        if (records.Count > 1)
        {
            using var picker = new Form { Text = $"Select linked record — {person.LastName}, {person.FirstName}", Size = new Size(570, 310), StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false };
            var list = new ListBox { Dock = DockStyle.Fill };
            foreach (var record in records) list.Items.Add($"{record.DeviceName} — {record.Status}");
            list.SelectedIndex = 0;
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42 };
            var choose = new Button { Text = "Continue", DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            buttons.Controls.AddRange([choose, cancel]); picker.Controls.Add(list); picker.Controls.Add(buttons);
            picker.AcceptButton = choose; picker.CancelButton = cancel;
            return picker.ShowDialog(this) == DialogResult.OK && list.SelectedIndex >= 0 ? PrepareRecord(records[list.SelectedIndex]) : null;
        }
        if (string.IsNullOrWhiteSpace(person.Username)) return null;
        // AD-only people need a backing person record for the existing workflows, never a PC row.
        var row = new InventoryItem
        {
            Id = InventorySchema.GetNextId(_store.Items), Status = InventorySchema.PeopleOnlyStatus,
            Username = person.Username, FirstName = person.FirstName, LastName = person.LastName,
            DeviceName = InventorySchema.NoDevicePlaceholder, Description = person.Ad?.Description ?? ""
        };
        row["CellPhone"] = person.CellPhone; row["DeviceModel"] = person.CellPhoneModel;
        _store.Items.Add(row);
        SaveAndRefresh();
        return _store.Items.FirstOrDefault(r => r.Status == InventorySchema.PeopleOnlyStatus
            && string.Equals(r.Username, person.Username, StringComparison.OrdinalIgnoreCase));
    }

    private void ShowPersonChangeHistory(PersonSummary person)
    {
        if(!OwnerToolsVisible)return;
        var targets = person.Records.Where(r => !InventorySchema.IsNoDevice(r.DeviceName)).Select(r => r.DeviceName.Trim())
            .Concat([person.Username.Trim()]).Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = new List<SecurityLogEntry>();
        var integrity = new List<string>();
        try
        {
            foreach (var reader in new[] { _audit as ISecurityLogReader, _inventoryAudit as ISecurityLogReader }.OfType<ISecurityLogReader>().Distinct())
            {
                var check = reader.Verify();
                if (!check.IsIntact) integrity.Add(check.Message);
                entries.AddRange(reader.ReadAll().Where(e => targets.Contains(e.Event.Target)));
            }
            var ordered = entries.DistinctBy(e => e.Hash).OrderByDescending(e => e.Event.TimestampUtc).ToList();
            var header = $"{ordered.Count} recorded change(s) for {person.Username} and their linked devices.";
            if (integrity.Count > 0) header += "\r\nINTEGRITY CHECK FAILED: " + string.Join("; ", integrity);
            if (ordered.Count == 0) header += "\r\nNo matching history has been recorded yet.";
            ShowAuditEventsDialog($"Change History — {person.LastName}, {person.FirstName}", header, ordered);
        }
        catch (Exception ex) { MessageBox.Show(this, "Could not read change history: " + ex.Message, "Change History", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private bool RequireInventoryAction(RestrictedInventoryAction action)
    {
        if (InventoryActionPolicy.CanExecute(_suUsername, action)) return true;
        _audit.Record(SecurityEventType.InventoryActionRefused, SecuritySeverity.Warning, _suUsername, action.ToString(), "Inventory action refused by named-account policy.");
        Log($"{action} refused for '{_suUsername}': this action is restricted.", AppLogLevel.Warning);
        MessageBox.Show(this, "Your signed-in SU account is not authorized for this action.", "Restricted Action", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    private static readonly string[] PeopleFilters =
    [
        "Everyone",
        "Has a device",
        "No Device",
        "Devices not active",
        "No inventory record",
        "Disabled in AD",
        "Off Domain Laptops",
        "Not in AD",
    ];

    private static bool MatchesPeopleFilter(PersonSummary p, string filter) => filter switch
    {
        "Has a device" => p.Category == PeopleView.CategoryHasDevice,
        "No Device" => p.Category == PeopleView.CategoryNoDevice,
        "Devices not active" => p.Category == PeopleView.CategoryDevicesNotActive,
        "No inventory record" => p.Category == PeopleView.CategoryNoRecord,
        "Disabled in AD" => p.IsAdDisabled,
        "Off Domain Laptops" => p.IsOffDomain,
        "Not in AD" => p.Source == PersonSource.InventoryNotInAd,
        _ => true,
    };

    /// <summary>Loads every AD user (title, department, OU, ...) in the background so the All Staff tab can
    /// list everyone, not just people who have an inventory record. Runs as the SU account like every
    /// other AD call; a failure is shown on the tab and logged, and the tab keeps working from the
    /// inventory alone.</summary>
    private async void LoadAdPeople()
    {
        if (_adPeopleLoading)
        {
            return;
        }
        _adPeopleLoading = true;
        _btnPeopleRefreshAd.Enabled = false;
        _lblPeopleStatus.Text = "Loading everyone from AD...";
        try
        {
            var adService = _adService;
            var people = await Task.Run(() => adService.ListAllPeople().Where(PeopleView.IncludeInAdPeoplePull).ToList());
            _adPeople = people;
            _adPeopleLoadedAt = DateTime.Now;
            _adPeopleError = null;
            Log($"All Staff: loaded {people.Count} AD user(s) ({people.Count(p => !p.Enabled)} disabled).");
        }
        catch (Exception ex)
        {
            _adPeopleError = ex.Message;
            Log($"All Staff: could not load AD users - {ex.Message}", AppLogLevel.Warning);
        }
        finally
        {
            _adPeopleLoading = false;
            _btnPeopleRefreshAd.Enabled = true;
            RefreshPeopleTab();
        }
    }

    private string ManagerNameFromDn(string managerDn)
    {
        var sam = _adPeople?.FirstOrDefault(p => string.Equals(p.DistinguishedName, managerDn, StringComparison.OrdinalIgnoreCase));
        return sam is null
            ? DistinguishedNameHelper.GetFirstRdnValue(managerDn)
            : $"{AdUserNaming.FormatName(sam.Surname, sam.GivenName)} ({sam.SamAccountName})";
    }

    private void ShowPersonDetails(PersonSummary person, string initialTab = "Details & inventory")
    {
        _audit.Record(SecurityEventType.PersonRecordOpened, SecuritySeverity.Info, _suUsername, person.Username, "Opened person window: " + initialTab);
        Log($"Opened person window for '{person.Username}' ({initialTab}).");
        var ad = new AdService(_adDomainFqdn, _suAdCredentials);
        var groups = string.IsNullOrWhiteSpace(person.Username) ? null : new PersonGroupsPanel(new AdGroupMembershipService(ad, _audit, _suUsername), person.Username, ad);
        var access = !OwnerToolsVisible || string.IsNullOrWhiteSpace(person.Username) ? null : new AccessViewerHostPanel((panel, started) => LaunchAccessViewer(person.Username, panel, started),
            new DistributionMembershipBridge(ad, _audit, _suUsername, person.Username, exchangeSession: _exchangeSession));
        using var dialog = new PersonDetailsDialog(person, ManagerNameFromDn, GoToInventoryRecord,
            () =>
            {
                _audit.Record(SecurityEventType.AdAttributesViewed, SecuritySeverity.Info, _suUsername, person.Username, "Requested AD attributes. Attribute values are not logged.");
                return ad.GetUserAttributes(person.Username);
            },
            () => new PersonRecordEditorPanel(person, _store.Items, ad,
                (record, baseline, values) => SavePersonRecord(person, record, baseline, values),
                device => new LapsPasswordService(ad,_audit,_suUsername).ReadAsync(device)),
            groups, access, initialTab, () => PeopleView.Build(_store.Items, _adPeople)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(person.Username)
                    ? string.Equals(p.Username, person.Username, StringComparison.OrdinalIgnoreCase)
                    : p.Records.Any(r => person.Records.Any(old => old.Id == r.Id))) ?? person,
            OwnerToolsVisible&&!string.IsNullOrWhiteSpace(person.Username)?()=>ChangePersonName(person.Username):null);
        dialog.ShowDialog(this);
    }

    private InventoryItem SavePersonRecord(PersonSummary person, InventoryItem original,
        IReadOnlyDictionary<string, string> baseline, Dictionary<string, string> values)
    {
        var shared = values.GetValueOrDefault("DeviceUse") == "Shared / generic";
        if (!shared && !string.IsNullOrWhiteSpace(person.Username)
            && !string.Equals(values.GetValueOrDefault("Username"), person.Username, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This record is linked to a different person. Use Transfer User to change the assignee.");
        InventoryItem? item;
        if (original.Id > 0)
        {
            item = TryAcquireEditLock(original.Id, "edited");
            if (item is null) throw new InvalidOperationException("The record could not be locked for editing.");
        }
        else
        {
            _store.Load();
            if (!string.IsNullOrWhiteSpace(person.Username) && _store.Items.Any(r => string.Equals(r.Username, person.Username, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("An inventory record was created for this person. Close and reopen the person to load it.");
            item = original.Clone(); item.Id = InventorySchema.GetNextId(_store.Items);
            RecordEditLock.Acquire(item, _suUsername, DateTime.UtcNow); _store.Items.Add(item);
        }
        var before = item.Clone(); var saved = false;
        try
        {
            if (original.Id > 0 && (item.Status != original.Status || InventorySchema.FieldDefs.Any(f => item[f.Key] != baseline[f.Key])))
                throw new InvalidOperationException("Another session changed this record. Close and reopen the person before saving.");
            foreach (var (key, value) in values) item[key] = value;
            if (item.IsSharedGeneric) { item.Username = ""; item.ADFlagReason = ""; }
            if (item.Status == InventorySchema.PeopleOnlyStatus && !InventorySchema.IsNoDevice(item.DeviceName)) item.Status = "Current";
            if (InventorySchema.IsNoDevice(item.DeviceName) && item.Status == "Current") item.Status = InventorySchema.PeopleOnlyStatus;
            if (_store.Save() == InventorySaveResult.LockTimedOut)
                throw new InvalidOperationException("The shared inventory is locked by another session. No changes were saved; try again.");
            saved = true;
            RecordFieldChangeAudits(_store.LastSaveFieldChanges);
            if(original.Id==0)ReportTicketAction("Person inventory record created",person.Username,$"A People inventory record was created for {person.Username}. This action did not create or modify an AD account.");
            Log($"Saved person record for '{person.Username}' / '{item.DeviceName}'.");
            return item.Clone();
        }
        finally
        {
            if (!saved)
            {
                var index = _store.Items.FindIndex(r => r.Id == item.Id);
                if (index >= 0)
                {
                    if (original.Id == 0) _store.Items.RemoveAt(index);
                    else _store.Items[index] = before;
                }
            }
            var current = _store.Items.FirstOrDefault(r => r.Id == item.Id);
            if (current is not null) RecordEditLock.Release(current, _suUsername);
            SaveAndRefresh();
        }
    }

    /// <summary>Jumps to a record in whichever tab shows it (Servers, Off Domain Laptops, or its status tab).</summary>
    private void GoToInventoryRecord(InventoryItem record)
    {
        if (record.Status == InventorySchema.PeopleOnlyStatus || (record.Status == "Current" && InventorySchema.IsNoDevice(record.DeviceName)))
        {
            EditInventoryRecord(record.Id);
            return;
        }
        var tabKey = record.Status == "Servers" ? "Servers"
            : record["Domain"].Trim() == "Off-Domain" ? OffDomainTabKey
            : record.Status;
        SelectRowInGrid(record.Id, tabKey);
    }

    /// <summary>Rebuilds the All Staff grid from the current inventory plus everyone in AD (once loaded),
    /// keeping the operator's sort, selection and scroll place (the same promise every other grid makes
    /// across refreshes). Disabled-in-AD people are red, No Device orange, and people with no inventory
    /// record at all pale yellow.</summary>
    private void RefreshPeopleTab(bool refreshCellphones = true)
    {
        if (refreshCellphones) RefreshCellphones();
        var people = PeopleView.Build(_store.Items, _adPeople).Where(PeopleView.IsVisiblePerson).ToList();
        var term = _txtPeopleSearch.Text.Trim();
        var filter = _cmbPeopleFilter.SelectedItem as string ?? PeopleFilters[0];

        var sortedColumn = _gridPeople.SortedColumn?.Index;
        var sortOrder = _gridPeople.SortOrder;
        var selectedKey = _gridPeople.SelectedRows.Count == 1 ? PersonKey(_gridPeople.SelectedRows[0].Tag as PersonSummary) : null;
        string? firstKey = null;
        if (_gridPeople.Rows.Count > 0 && _gridPeople.FirstDisplayedScrollingRowIndex is >= 0 and var firstIndex && firstIndex < _gridPeople.Rows.Count)
        {
            firstKey = PersonKey(_gridPeople.Rows[firstIndex].Tag as PersonSummary);
        }

        var displayRows = new List<DataGridViewRow>();
        var shown = 0;
        foreach (var person in people)
        {
            if (!MatchesPeopleFilter(person, filter))
            {
                continue;
            }
            var devices = person.Devices.Count == 0
                ? "(none)"
                : string.Join(", ", person.Devices.Select(d => $"{d.DeviceName} ({d.StatusLabel}{(d.IsOffDomain ? ", Off Domain Laptops" : "")})"));
            var status = person.Category;
            if (person.IsAdDisabled) { status += " · Disabled in AD"; }
            if (person.Source == PersonSource.InventoryNotInAd) { status += " · Not in AD"; }
            var title = person.Ad?.Title ?? "";
            var department = person.Ad?.Department ?? "";
            var ou = person.Ad?.OuPath ?? "";
            if (term.Length > 0 && !$"{person.LastName} {person.FirstName} {person.Username} {title} {department} {ou} {devices} {person.CellPhone} {status} {person.Reason}".Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var row = new DataGridViewRow();
            row.CreateCells(_gridPeople, person.LastName, person.FirstName, person.Username, title, department, ou, devices, person.CellPhone, status, person.Reason);
            row.Tag = person;
            if (person.IsAdDisabled)
            {
                // Disabled in AD: red wins over every other highlight.
                row.DefaultCellStyle.BackColor = Color.FromArgb(255, 150, 150);
            }
            else if (person.Category == PeopleView.CategoryNoDevice)
            {
                row.DefaultCellStyle.BackColor = Color.FromArgb(255, 224, 178);
            }
            else if (person.Category == PeopleView.CategoryNoRecord)
            {
                row.DefaultCellStyle.BackColor = Color.FromArgb(255, 250, 205);
            }
            displayRows.Add(row);
            shown++;
        }

        var noDevice = people.Count(p => p.Category == PeopleView.CategoryNoDevice);
        var noRecord = people.Count(p => p.Category == PeopleView.CategoryNoRecord);
        var adDisabled = people.Count(p => p.IsAdDisabled);
        var adNote = _adPeopleError is not null ? $"AD not loaded ({_adPeopleError})"
            : _adPeople is null ? "AD not loaded yet"
            : $"AD loaded {_adPeopleLoadedAt:HH:mm}";
        _lblPeopleStatus.Text = (shown == people.Count ? $"{people.Count} people" : $"{shown} of {people.Count} people shown")
            + $" · {noDevice} No Device (orange) · {noRecord} no inventory record (yellow) · {adDisabled} disabled in AD (red) · {adNote} · double-click a person for details";

        _gridPeople.SuspendLayout();
        try
        {
            _gridPeople.Rows.Clear();
            if (displayRows.Count > 0) { _gridPeople.Rows.AddRange(displayRows.ToArray()); }
            if (sortedColumn is { } column && sortOrder != SortOrder.None)
            {
                _gridPeople.Sort(_gridPeople.Columns[column], sortOrder == SortOrder.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending);
            }
            _gridPeople.ClearSelection();
            foreach (DataGridViewRow row in _gridPeople.Rows)
            {
                if (selectedKey is not null && PersonKey(row.Tag as PersonSummary) == selectedKey)
                {
                    row.Selected = true;
                }
            }
            if (firstKey is not null)
            {
                foreach (DataGridViewRow row in _gridPeople.Rows)
                {
                    if (PersonKey(row.Tag as PersonSummary) == firstKey)
                    {
                        _gridPeople.FirstDisplayedScrollingRowIndex = row.Index;
                        break;
                    }
                }
            }
        }
        catch
        {
            // Cosmetic only - restoring the view must never break the refresh it rides on.
        }
        finally
        {
            _gridPeople.ResumeLayout();
        }
    }

    private static string? PersonKey(PersonSummary? p) =>
        p is null ? null : $"{p.Username}|{p.LastName}|{p.FirstName}".ToLowerInvariant();

    /// <summary>Port of Show-RowInMainGrid: switches to the row's tab, clears any active search
    /// filter, and selects/scrolls to the row - used by Find Duplicate Devices' "Go to Selected"
    /// while that dialog is still open (a modal dialog doesn't stop the window behind it from
    /// repainting).</summary>
    private void SelectRowInGrid(int id, string statusKey)
    {
        var tabIndex = statusKey == OffDomainTabKey
            ? InventorySchema.VisibleStatuses.Count
            : InventorySchema.VisibleStatuses.ToList().FindIndex(s => s.Key == statusKey);
        if (tabIndex >= 0)
        {
            _tabs.SelectedIndex = tabIndex;
        }
        _searchBoxes[statusKey].Text = "";
        ApplyFilter(statusKey);
        var grid = _grids[statusKey];
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (row.DataBoundItem is DataRowView view && (int)view.Row["Id"] == id)
            {
                grid.ClearSelection();
                row.Selected = true;
                var firstVisible = grid.Columns.Cast<DataGridViewColumn>().FirstOrDefault(c => c.Visible);
                if (firstVisible is not null)
                {
                    grid.CurrentCell = row.Cells[firstVisible.Index];
                }
                grid.FirstDisplayedScrollingRowIndex = Math.Max(0, row.Index - 3);
                break;
            }
        }
    }

    private void ShowAdCredentialDialog()
    {
        using var dialog = new AdCredentialDialog(_adDomainFqdn, _adOverrideUsername);
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Result is { } credentials)
        {
            _adService = new AdService(_adDomainFqdn, credentials);
            _adOverrideUsername = credentials.Username;
        }
    }

    private void ClearAdCredential()
    {
        if (_adOverrideUsername is null)
        {
            MessageBox.Show(this, "No alternate AD credentials are set - Active Directory actions already run as your SU account.", "AD Credentials", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _adService = new AdService(_adDomainFqdn, _suAdCredentials);
        _adOverrideUsername = null;
        MessageBox.Show(this, "Cleared. Active Directory actions run as your SU account again.", "AD Credentials Cleared", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ShowRestoreBackupDialog()
    {
        if(!OwnerToolsVisible)return;
        if (_backupManager.ListBackups().Count == 0)
        {
            MessageBox.Show(this, "No backups exist yet - the first automatic backup is taken within 5 minutes of opening the app or making a change.", "Restore from Backup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dialog = new RestoreBackupDialog(_backupManager, _store, MaxBackups);
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Restored)
        {
            RefreshAllTabs();
            ReportTicketAction("Inventory restored from backup","Inventory","The inventory was restored from a selected backup. This action did not restore or reverse AD/cloud account changes.");
        }
    }

    private void OpenBackupsFolder()
    {
        if(!OwnerToolsVisible)return;
        var backupDir = Path.Combine(Path.GetDirectoryName(_store.DataFilePath) ?? ".", "Backups");
        try
        {
            Directory.CreateDirectory(backupDir);
            OperatorShell.ShowFolder(this, backupDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the backups folder: {ex.Message}", "Open Backups Folder", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>Shared by both the security-events ledger and the inventory-change ledger - same
    /// hash-chain verification, just pointed at whichever ISecurityAudit instance (and display
    /// name) the caller passes in.</summary>
    private void VerifyAuditLog(ISecurityAudit audit, string logName)
    {
        if (audit is not ISecurityLogReader reader)
        {
            MessageBox.Show(this, $"No {logName.ToLowerInvariant()} is configured for this session.", logName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var result = reader.Verify();
        var count = reader.ReadAll().Count;
        if (result.IsIntact)
        {
            MessageBox.Show(this,
                $"{logName} integrity: OK.{Environment.NewLine}{Environment.NewLine}{count} event(s) recorded; the tamper-evident chain is intact from the genesis entry.",
                $"{logName} Verified", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            MessageBox.Show(this,
                $"WARNING - the {logName.ToLowerInvariant()} FAILED its integrity check.{Environment.NewLine}{Environment.NewLine}{result.Message}{Environment.NewLine}{Environment.NewLine}The ledger was altered or truncated after it was written. Preserve the file and investigate - someone may be covering their tracks.",
                $"{logName} TAMPERED", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowRecentAuditEvents(ISecurityAudit audit, string logName)
    {
        if (audit is not ISecurityLogReader reader)
        {
            MessageBox.Show(this, $"No {logName.ToLowerInvariant()} is configured for this session.", logName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var entries = reader.ReadAll();
        if (entries.Count == 0)
        {
            MessageBox.Show(this, $"No {logName.ToLowerInvariant()} events have been recorded yet.", logName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var integrity = reader.Verify();
        var header = integrity.IsIntact
            ? $"Chain intact - {entries.Count} event(s). Newest first:"
            : $"*** INTEGRITY CHECK FAILED: {integrity.Message} *** - showing what is on disk, newest first:";
        ShowAuditEventsDialog($"Recent {logName} Events", header, entries.Reverse().Take(200));
    }

    /// <summary>The per-record equivalent of ShowRecentAuditEvents (Security menu): pulls every
    /// entry the Inventory Change Log has ever recorded for THIS device - unbounded, unlike AD
    /// Notes' ~1000-char cap - by filtering on SecurityLogEntry.Event.Target, which
    /// RecordFieldChangeAudits deliberately keys on DeviceName (not the linked Username, which
    /// drifts across reassignments) specifically so this filter stays correct across the device's
    /// whole history. Right-click, single device only - "pull the log for this record."</summary>
    private void ShowDeviceChangeHistory(string statusKey)
    {
        if(!OwnerToolsVisible)return;
        var item = GetSelectedItem(statusKey);
        if (item is null)
        {
            MessageBox.Show(this, "Select exactly one device to view its change history.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_inventoryAudit is not ISecurityLogReader reader)
        {
            MessageBox.Show(this, "No Inventory Change Log is configured for this session.", "Change History", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var deviceName = item.DeviceName.Trim();
        Log($"Viewed change history for '{deviceName}'.");
        var entries = reader.ReadAll()
            .Where(e => string.Equals(e.Event.Target, deviceName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (entries.Count == 0)
        {
            MessageBox.Show(this, $"No changes have been recorded yet for '{deviceName}'.", "Change History", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var integrity = reader.Verify();
        var header = integrity.IsIntact
            ? $"{entries.Count} recorded change(s) for '{deviceName}'. Newest first:"
            : $"*** INTEGRITY CHECK FAILED on the underlying Inventory Change Log: {integrity.Message} *** - showing what is on disk, newest first:";
        ShowAuditEventsDialog($"Change History - {deviceName}", header, entries.AsEnumerable().Reverse());
    }

    private void ShowAuditEventsDialog(string title, string header, IEnumerable<SecurityLogEntry> entriesToShow)
    {
        var lines = entriesToShow.Select(e => $"[{e.Event.TimestampUtc}] {e.Event.Severity,-8} {e.Event.Type} | actor={e.Event.Actor} target={e.Event.Target} | {e.Event.Detail}");

        using var dlg = new Form
        {
            Icon = AppIcon.Shared,
            Text = title,
            Size = new Size(900, 500),
            StartPosition = FormStartPosition.CenterParent,
        };
        var box = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Dock = DockStyle.Fill,
            Font = new Font("Consolas", 8),
            Text = header + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, lines),
        };
        dlg.Controls.Add(box);
        dlg.ShowDialog(this);
    }

    /// <summary>Copy User Permissions (File menu, or a row's context menu with that row's user
    /// pre-filled as the source). Records land in Logs\PermissionCopies beside the app log.</summary>
    private void OpenCopyPermissions(AdUserInfo? initialSource)
    {
        Log("Opened Copy User Permissions.");
        using var dialog = new CopyPermissionsDialog(_adService, _suUsername, _audit, Log,
            Path.Combine(_appLog.LogDirectory, "PermissionCopies"), initialSource,
            isProtectedTarget: sam => RefuseIfProtectedAccount(sam, "Copy User Permissions"));
        dialog.ShowDialog(this);
    }

    private void InvokeCopyPermissionsFromRow(string statusKey)
    {
        var username = GetSelectedItem(statusKey)?.Username.Trim();
        if (string.IsNullOrWhiteSpace(username))
        {
            MessageBox.Show(this, "This device has no linked AD username to copy permissions from.", "Copy User Permissions", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        CopyPermissionsForUser(username);
    }

    private void CopyPermissionsForUser(string username)
    {
        AdUserInfo? adUser;
        try
        {
            adUser = _adService.GetUser(username);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not look up '{username}' in Active Directory: {ex.Message}", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (adUser is null)
        {
            MessageBox.Show(this, $"Could not find '{username}' in Active Directory.", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        OpenCopyPermissions(adUser);
    }

    /// <summary>"View User's Access...": opens the hosted User Access
    /// Viewer for the row's user - AD groups, Teams/M365 groups, DLs, and Full Access / Send As /
    /// Send on Behalf on other mailboxes. It's a signed PowerShell tool shipped beside the app, checked
    /// with the same pinned signature rule as the offboarding script before it starts. Confirmed
    /// distribution-list changes are audited; Microsoft sign-in is handled by the viewer.</summary>
    private void InvokeViewUserAccess(string statusKey)
    {
        var username = GetSelectedItem(statusKey)?.Username.Trim();
        if (string.IsNullOrWhiteSpace(username))
        {
            MessageBox.Show(this, "This device has no linked AD username. Open Edit Item and enter the person's name (the Username fills itself in) first.", "View User's Access", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ViewAccessForUser(username);
    }

    private void ViewAccessForUser(string username)
    {
        if(!OwnerToolsVisible)return;
        if (string.IsNullOrWhiteSpace(username)) return;
        var person = PeopleView.Build(_store.Items, _adPeople).FirstOrDefault(p => string.Equals(p.Username, username, StringComparison.OrdinalIgnoreCase))
            ?? new PersonSummary(username, "", "", [], "", "");
        ShowPersonDetails(person, "Access");
    }

    private void LaunchAccessViewer(string username, Panel? host = null, Action<Process>? onStarted = null, string? batchUsersBase64 = null, string batchOperation = "Add", string batchKind = "Distribution")
    {
        if(!OwnerToolsVisible)return;
        if (string.IsNullOrWhiteSpace(username)) return;
        if (!File.Exists(UserAccessViewerScriptPath))
        {
            MessageBox.Show(this, $"The User Access Viewer was not found at:\r\n{UserAccessViewerScriptPath}", "View User's Access", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // Held open (shared-read, no writers) until the viewer exits, so the file can't be swapped
        // between the signature check and PowerShell reading it - same as LaunchOffboardingScript.
        FileStream scriptLock;
        try
        {
            scriptLock = new FileStream(UserAccessViewerScriptPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the User Access Viewer: {ex.Message}", "View User's Access", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var signature = ScriptSignatureVerifier.Verify(UserAccessViewerScriptPath, OffboardingScriptSigning.AllowedSignerThumbprints);
        if (!signature.IsValid)
        {
            scriptLock.Dispose();
            _audit.Record(SecurityEventType.ScriptSignatureRefused, SecuritySeverity.Critical, _suUsername, Path.GetFileName(UserAccessViewerScriptPath),
                $"User Access Viewer refused ({signature.Status}): {signature.Detail}");
            Log($"The User Access Viewer failed its signature check ({signature.Status}) - not launched.", AppLogLevel.Error);
            MessageBox.Show(this,
                $"The User Access Viewer failed its signature check, so it was not launched.\r\n\r\n{signature.Detail}\r\n\r\nReinstall or update Inventory Manager. If this keeps happening, tell IT - the script may have been tampered with.",
                "View User's Access", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var viewerCredentialFile = TryExportSuCredentialFile();
        if (viewerCredentialFile is null && _adService.Credentials is not null)
        {
            scriptLock.Dispose();
            MessageBox.Show(this, "Could not hand your SU credentials to the User Access Viewer, so it was not launched. (It never runs as your Windows account.)", "View User's Access", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        try
        {
            // Bypass is safe here for the same reason as the offboarding launch: the signature was
            // just verified and pinned. No console window - the viewer is its own WinForms window.
            var startInfo = new ProcessStartInfo { FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"), UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", UserAccessViewerScriptPath, "-User", username })
            {
                startInfo.ArgumentList.Add(arg);
            }
            if (viewerCredentialFile is not null)
            {
                startInfo.ArgumentList.Add("-CredentialFile");
                startInfo.ArgumentList.Add(viewerCredentialFile);
            }
            if (batchUsersBase64 is not null)
            {
                startInfo.ArgumentList.Add("-BatchUsersBase64"); startInfo.ArgumentList.Add(batchUsersBase64);
                startInfo.ArgumentList.Add("-BatchOperation"); startInfo.ArgumentList.Add(batchOperation);
                startInfo.ArgumentList.Add("-BatchKind"); startInfo.ArgumentList.Add(batchKind);
            }
            if (host is not null)
            {
                startInfo.ArgumentList.Add("-HostWindow"); startInfo.ArgumentList.Add(host.Handle.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
                startInfo.ArgumentList.Add("-HostProcessId"); startInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (host.Tag is DistributionMembershipBridge membership)
                {
                    startInfo.ArgumentList.Add("-MembershipPipe"); startInfo.ArgumentList.Add(membership.PipeName);
                }
            }
            startInfo.ArgumentList.Add("-AuditDirectory");
            startInfo.ArgumentList.Add(Path.Combine(_appLog.LogDirectory, "UserAccess",
                System.Text.RegularExpressions.Regex.Replace(_suUsername + "-" + Environment.MachineName, "[^a-zA-Z0-9_.-]", "_")));
            startInfo.ArgumentList.Add("-UseBrowserSso");
            _audit.Record(SecurityEventType.AccessViewerOpened, SecuritySeverity.Info, _suUsername, username, "Starting signed user access viewer in person window.");
            var process = OperatorProcessIdentity.Start(startInfo);
            process.Exited += (_, _) =>
            {
                scriptLock.Dispose();
                if (viewerCredentialFile is not null) try { File.Delete(viewerCredentialFile); } catch { }
                try { _audit.Record(SecurityEventType.AccessViewerClosed, SecuritySeverity.Info, _suUsername, username, "User access viewer closed."); } catch { }
            };
            onStarted?.Invoke(process);
            process.EnableRaisingEvents = true;
            Log($"Opened the User Access Viewer for '{username}'.", AppLogLevel.Info);
        }
        catch (Exception ex)
        {
            scriptLock.Dispose();
            if (viewerCredentialFile is not null)
            {
                try { File.Delete(viewerCredentialFile); } catch { /* best-effort cleanup */ }
            }
            MessageBox.Show(this, $"Could not start the User Access Viewer: {ex.Message}", "View User's Access", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenOnboardingWizard(NewHireRequestDraft? importedRequest = null, string? linkedTicket = null)
    {
        if (importedRequest is not null)
        {
            var existingJob = new OnboardingJobStore(_store.DataFilePath).All().FirstOrDefault(j => j.EmailRequestId == importedRequest.Id);
            if (existingJob is not null)
            {
                new OnboardingJobForm(_adService, _store.DataFilePath, _suUsername, _audit, Log, existingJob.Id,
                    changed: () => { _store.Load(); RefreshAllTabs(); UpdatePendingNewHireMenuText(); }, autoRun: linkedTicket is null).Show(this);
                return;
            }
        }
        Log(importedRequest is null
            ? "Opened the Onboarding wizard."
            : $"Opened the Onboarding wizard from pending email request '{importedRequest.Id}' for '{importedRequest.EmployeeName}'.");
        using var wizard = new OnboardingWizardForm(_adService, _store, OnboardingUpnSuffix, _suUsername, Log, _audit, importedRequest, linkedTicket);
        if (wizard.ShowDialog(this) == DialogResult.OK)
        {
            RefreshAllTabs();
            wizard.StartQueuedJob(this, () => { _store.Load(); RefreshAllTabs(); UpdatePendingNewHireMenuText(); });
            UpdatePendingNewHireMenuText();
        }
        else
        {
            Log("Onboarding wizard closed without completing (cancelled).");
        }
    }

    private void ShowOnboardingQueue()
    {
        try
        {
        using var dialog = new OnboardingQueueDialog(_store.DataFilePath, _suUsername,job=>{
            _audit.Record(SecurityEventType.TicketUpdateCancelled,SecuritySeverity.Info,_suUsername,job.Plan.SamAccountName,
                "Onboarding queue entry deleted: "+job.Id+". Pending work and unsent updates removed; account, licenses and inventory retained.");
            Log("Deleted onboarding queue entry for "+job.Plan.SamAccountName+". Existing account and inventory retained.");
        });
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.SelectedJobId is { } job)
            new OnboardingJobForm(_adService, _store.DataFilePath, _suUsername, _audit, Log, job,
                changed: () => { _store.Load(); RefreshAllTabs(); UpdatePendingNewHireMenuText(); }, autoRun: dialog.RetrySelected).Show(this);
        }
        catch (Exception ex) { Log("Could not open onboarding queue: " + ex.Message, AppLogLevel.Error); MessageBox.Show(this, ex.Message, "Onboarding Queue", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void ShowPendingNewHireRequests()
    {
        try
        {
            using var dialog = new NewHireRequestsDialog(_newHireRequestQueue, HappyFoxHrTickets(), HappyFoxOnboardingReplies.Queue(_store.DataFilePath), _suUsername, _audit);
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.SelectedRequest is { } selected)
            {
                var reference = OnboardingTicketMatch.ReferenceFromSubject(selected.Subject);
                OpenOnboardingWizard(selected, reference.Length > 0 ? reference : null);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the pending new-hire queue:\r\n{ex.Message}", "New Hire Requests", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private int _newHireMenuRefreshVersion;
    private (DateTime Pafs, DateTime Queue)? _newHireMenuStamp;

    private async void UpdatePendingNewHireMenuText()
    {
        var version = ++_newHireMenuRefreshVersion;
        try
        {
            var previous = _newHireMenuStamp;
            var (stamp, count) = await Task.Run(() =>
            {
                var store = HappyFoxHrTickets();
                var current = (store.LastWriteUtc, _newHireRequestQueue.LastWriteUtc);
                if (current == previous) return (current, (int?)null);
                var open = store.Load()?.OpenPafs.Select(ticket => ticket.Number)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
                return (current, (int?)_newHireRequestQueue.GetAll().Where(row => row.Status == "Pending")
                    .Select(row => OnboardingTicketMatch.ReferenceFromSubject(row.Subject)).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count(open.Contains));
            });
            if (IsDisposed || version != _newHireMenuRefreshVersion || count is null) return;
            _newHireMenuStamp = stamp;
            _menuPendingNewHires.Text = count == 0 ? "New Hire Queue / History" : $"New Hire Queue / History ({count} pending)";
            _menuPendingNewHires.Visible = true;
        }
        catch
        {
            if (IsDisposed || version != _newHireMenuRefreshVersion) return;
            _newHireMenuStamp = null;
            _menuPendingNewHires.Text = "Pending New Hires";
            _menuPendingNewHires.Visible = false;
        }
    }

    /// <summary>
    /// Port of the PowerShell build's Invoke-TransferUser: the single consolidated Transfer
    /// action (Manager/OU/Computer/Description/Office, each independently changeable, required
    /// ticket). A device with First/Last but no linked AD username is still handled - just
    /// restricted to a Computer-only change, matching the old computer-only Transfer's capability
    /// so it isn't lost now that there's one action instead of two.
    /// </summary>
    private void InvokeTransferUser(string statusKey)
    {
        var selected = GetSelectedItem(statusKey);
        if (selected is null)
        {
            MessageBox.Show(this, "Select exactly one device to transfer its user.", "Transfer User", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        TransferInventoryUser(selected);
    }

    private void TransferInventoryUser(InventoryItem selected)
    {
        IDisposable? transferTicketScope=null;
        if (RefuseActiveLoaner([selected])) return;
        if (string.IsNullOrWhiteSpace(selected.FirstName.Trim()) && string.IsNullOrWhiteSpace(selected.LastName.Trim()) && string.IsNullOrWhiteSpace(selected.Username.Trim()))
        {
            MessageBox.Show(this, $"'{selected.DeviceName}' has no assigned user to transfer.", "Transfer User", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!string.IsNullOrWhiteSpace(selected.Username) && RefuseIfProtectedAccount(selected.Username.Trim(), "Transfer User"))
        {
            return;
        }

        // Locked for the rest of this method, released in the finally below regardless of how we
        // exit - cancel, an AD error, or a completed transfer all need to give the record back.
        var row = TryAcquireEditLock(selected.Id, "transferred");
        if (row is null)
        {
            return;
        }
        Log($"Opened '{row.DeviceName}' for transfer.");
        try
        {
            var username = row.Username.Trim();
            var firstName = row.FirstName.Trim();
            var lastName = row.LastName.Trim();
            var fullName = $"{firstName} {lastName}".Trim();

            var hasAdUser = !string.IsNullOrWhiteSpace(username);
            var currentManagerDisplay = "(none)";
            var currentOuDn = "";
            var currentDescription = "";
            var currentOffice = "";
            AdUserInfo? adUser = null;
            if (hasAdUser)
            {
                try
                {
                    adUser = _adService.GetUser(username);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"Could not look up '{username}' in Active Directory: {ex.Message}", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                if (adUser is null)
                {
                    MessageBox.Show(this, $"Could not find '{username}' in Active Directory.", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                if (!string.IsNullOrWhiteSpace(adUser.ManagerDistinguishedName))
                {
                    try
                    {
                        var manager = _adService.GetUserByDistinguishedName(adUser.ManagerDistinguishedName);
                        currentManagerDisplay = manager is null ? adUser.ManagerDistinguishedName : $"{manager.GivenName} {manager.Surname} ({manager.SamAccountName})".Trim();
                    }
                    catch
                    {
                        currentManagerDisplay = adUser.ManagerDistinguishedName;
                    }
                }
                currentOuDn = DistinguishedNameHelper.GetParentOuDn(adUser.DistinguishedName);
                currentDescription = adUser.Description;
                currentOffice = adUser.Office;
            }

            using var dialog = new TransferUserDialog(_adService, _store.Items, row, fullName, currentManagerDisplay, currentOuDn, currentDescription, currentOffice, hasAdUser);
            if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Result is not { } result)
            {
                Log($"Closed '{row.DeviceName}' - transfer cancelled, no changes made.");
                return;
            }

            var changes = new List<string>();
            transferTicketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin(result.TicketNumber);
            if (result.ManagerChanged)
            {
                changes.Add($"Manager: {currentManagerDisplay} -> {result.NewManagerDisplay}");
            }
            if (result.OuChanged)
            {
                changes.Add($"OU: {currentOuDn} -> {result.NewOuDn}");
            }
            if (result.ComputerChanged && result.NewComputerItem is not null)
            {
                changes.Add($"Computer: {row.DeviceName} -> {result.NewComputerItem.DeviceName}");
            }
            if (result.DescriptionChanged)
            {
                changes.Add($"Description: '{currentDescription}' -> '{result.NewDescription}'");
            }
            if (result.OfficeChanged)
            {
                changes.Add($"Office: '{currentOffice}' -> '{result.NewOffice}'");
            }

            var confirm = MessageBox.Show(this,
                $"Transfer {fullName} (ticket # {result.TicketNumber})?\r\n\r\n{string.Join("\r\n", changes)}",
                "Confirm Transfer", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes)
            {
                Log($"Closed '{row.DeviceName}' - transfer not confirmed, no changes made.");
                return;
            }

            // TransferService.Execute owns the whole flow so a refusal (honeytoken) stops it before
            // ANY change - including the computer handoff, which used to run regardless.
            var request = new TransferRequest(
                    SamAccountName: username,
                    HasAdUser: hasAdUser,
                    CurrentUserDistinguishedName: adUser?.DistinguishedName ?? "",
                    TicketNumber: result.TicketNumber,
                    ManagerChanged: result.ManagerChanged, NewManagerDn: result.NewManagerDn, NewManagerDisplay: result.NewManagerDisplay, CurrentManagerDisplay: currentManagerDisplay,
                    OuChanged: result.OuChanged, NewOuDn: result.NewOuDn, CurrentOuDn: currentOuDn,
                    DescriptionChanged: result.DescriptionChanged, NewDescription: result.NewDescription, CurrentDescription: currentDescription,
                    OfficeChanged: result.OfficeChanged, NewOffice: result.NewOffice, CurrentOffice: currentOffice,
                    ComputerChanged: result.ComputerChanged, CurrentDeviceName: row.DeviceName, NewDeviceName: result.NewComputerItem?.DeviceName ?? "",
                    SuUsername: _suUsername);

            var transferService = new TransferService(_adService, audit: _audit);
            var transferResult = transferService.Execute(request, result.NewComputerItem is { } newComputer
                ? () => ComputerIdentityHandoff.Apply(_adService, row, newComputer, firstName, lastName, username, row.ADFlagReason, DisabledComputersOuDn)
                : null);
            if (transferResult.Refused)
            {
                var reason = transferResult.Outcomes.FirstOrDefault()?.Detail ?? "Refused.";
                Log($"Transfer User refused for '{username}': {reason}", AppLogLevel.Error);
                MessageBox.Show(this, $"Transfer User refused: {reason}", "Transfer User", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var anyFailure = transferResult.AnyFailure;
            {
                // Per-field AD outcomes (empty when there's no AD user).
                foreach (var outcome in transferResult.Outcomes)
                {
                    if (!outcome.Success)
                    {
                        Log($"Transfer User: could NOT change '{username}''s {outcome.FieldName}: {outcome.Detail}", AppLogLevel.Error);
                        MessageBox.Show(this, $"Transfer User: could NOT change {outcome.FieldName}: {outcome.Detail}", "Transfer User", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        continue;
                    }
                    var detail = outcome.FieldName switch
                    {
                        "Manager" => $"manager changed to '{result.NewManagerDisplay}'",
                        "OU" => $"moved to OU '{result.NewOuDn}'",
                        "Description" => $"Description changed to '{result.NewDescription}'",
                        "Office" => $"Office changed to '{result.NewOffice}'",
                        _ => $"{outcome.FieldName} changed",
                    };
                    Log($"Transfer User: '{username}' {detail}.");
                }
            }

            Log($"Transfer User complete for '{fullName}' (ticket # {result.TicketNumber}). Changed: {string.Join("; ", changes)}");
            ReportTicketAction("User transfer tasks processed",username,$"User transfer tasks processed for {fullName}.\r\nManager change requested: {result.ManagerChanged}. OU change requested: {result.OuChanged}. Computer change requested: {result.ComputerChanged}.\r\nAny reported AD failures: {anyFailure}. Inventory changes are saved when the transfer window finishes; consult the inventory update entry for the saved fields.",result.TicketNumber);
            var failureNote = anyFailure ? "\r\n\r\nSome AD changes failed - see the warning(s) shown." : "";
            MessageBox.Show(this, $"Transfer complete for {fullName}.\r\n\r\n{string.Join("\r\n", changes)}{failureNote}", "Transfer Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            // One save covers both releasing the lock and persisting whatever changed above -
            // SaveAndRefresh's own diff-merge only writes what actually changed either way.
            RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            try{SaveAndRefresh();}finally{transferTicketScope?.Dispose();}
        }
    }

    /// <summary>
    /// Maintainer decided 2026-09-15 that offboarding should just launch the real, existing
    /// Offboarding2026.ps1 tool directly (it already covers every AD/Mailbox/Cloud step) rather
    /// than a native re-implementation of a subset of it - this replaces the earlier native 7-step
    /// dialog entirely. Inventory Manager's own remaining job is just keeping ITS OWN data (the
    /// inventory row's Status, and the linked COMPUTER object - never touched by the script itself,
    /// which is scoped to the user account) in sync once the operator finishes in the real tool.
    /// </summary>
    private void InvokeOffboardUser(string statusKey)
    {
        var selected = GetSelectedItem(statusKey);
        if (selected is null)
        {
            MessageBox.Show(this, "Select exactly one device to offboard its user.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        StartOffboarding(selected);
    }

    /// <summary>The Offboard User flow for one device row - shared by the right-click command and
    /// by a due scheduled offboarding. Returns true only when the offboarding tool actually
    /// launched; every refusal/failure tells the operator why and returns false.</summary>
    private bool StartOffboarding(InventoryItem selected, string? scheduledTicket = null)
    {
        if (_queuedOffboarding is not null && !_launchingQueuedOffboarding)
        { MessageBox.Show(this, "Finish or close the current queued offboarding window first."); return false; }
        var username = selected.Username.Trim();
        try
        {
            if (_scheduledTerminations.FindPendingForUser(username)?.AutomaticPlan is not null)
            {
                MessageBox.Show(this, "This user has an automatic offboarding plan. Review or cancel it in File > Scheduled Offboarding before launching a separate manual run.", "Scheduled Offboarding", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not check for an active automatic plan: " + ex.Message, "Offboarding", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        if (string.IsNullOrWhiteSpace(username))
        {
            Log($"Offboard attempted on '{selected.DeviceName}' but it has no linked AD username - refused.", AppLogLevel.Warning);
            MessageBox.Show(this, $"'{selected.DeviceName}' has no linked AD username. Open Edit Item and enter the person's name (the Username fills itself in) first.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        // Honeytoken: any attempt to offboard a monitored decoy account is a strong tamper signal.
        // The native OffboardingService used to perform this exact check before it ran anything -
        // preserved here since launching the external script bypasses that service entirely, and
        // the script itself has no knowledge of this app's honeytoken policy.
        if (HoneytokenPolicy.IsHoneytokenUser(username))
        {
            _audit.Record(SecurityEventType.HoneytokenTripped, SecuritySeverity.Critical, _suUsername, username,
                $"Offboarding attempted against honeytoken account '{username}'. Refused; nothing changed.");
            Log($"Offboard attempted against honeytoken account '{username}' - refused and alerted.", AppLogLevel.Error);
            MessageBox.Show(this, $"'{username}' is a monitored decoy account. This attempt has been logged and alerted. Nothing was changed.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        if (RefuseIfProtectedAccount(username, "Offboard User"))
        {
            return false;
        }

        var prefillTicket = scheduledTicket ?? (_launchingQueuedOffboarding ? _queuedOffboarding?.Ticket : null);
        if (string.IsNullOrWhiteSpace(prefillTicket))
        {
            using var picker = new HappyFoxHrTicketPicker(HappyFoxHrTickets(), termination: true,
                initialSearch: string.IsNullOrWhiteSpace(selected.FullName) ? username : selected.FullName);
            if (picker.ShowDialog(this) == DialogResult.Cancel) return false;
            prefillTicket = picker.SelectedTicket?.Number;
        }

        var itemId = selected.Id;
        var row = TryAcquireEditLock(itemId, "offboarded");
        if (row is null) return false;
        if (!row.Username.Trim().Equals(username, StringComparison.OrdinalIgnoreCase))
        {
            RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            SaveAndRefresh();
            MessageBox.Show(this, "The inventory assignment changed while you chose the ticket. Refresh the person before offboarding.",
                "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        var deviceName = row.DeviceName.Trim();

        if (!File.Exists(OffboardingScriptPath))
        {
            MessageBox.Show(this, $"Offboarding script not found at:\r\n{OffboardingScriptPath}", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Error);
            RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            SaveAndRefresh();
            return false;
        }

        // The tool reports what actually happened - every Run, per-step results, and an undo
        // journal of what each real run changed - to this per-launch file in the operator's own
        // (user-private) %TEMP%. Nothing on the device/computer side is offered unless that record
        // shows a real run for THIS user; see OffboardingOutcomeEvaluator. Added 2026-09-30 -
        // before that, closing the window always led to the "disable the computer?" prompt.
        string sessionPath;
        string expectedOffboardingSid;
        try
        {
            expectedOffboardingSid = _adService.GetUserSid(username)
                ?? throw new InvalidOperationException("The selected employee's AD identity could not be verified.");
        }
        catch (Exception ex)
        {
            RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            SaveAndRefresh();
            MessageBox.Show(this, "Could not verify the employee's AD identity. No offboarding was launched. " + ex.Message, "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        // A queued person's identity (SID) was captured when they were queued and re-checked when their turn came.
        // It is resolved once more HERE, immediately before the tool opens, so an account that was replaced in
        // between can never be offboarded: the launch is refused and the queue entry goes to review.
        if (_launchingQueuedOffboarding && _queuedOffboarding is { } queuedIdentity
            && !string.Equals(expectedOffboardingSid, queuedIdentity.UserSid, StringComparison.OrdinalIgnoreCase))
        {
            RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            SaveAndRefresh();
            _audit.Record(SecurityEventType.OffboardingQueueIdentityMismatch, SecuritySeverity.Warning, _suUsername, username,
                $"The AD identity of '{username}' ({expectedOffboardingSid}) differs from the queued identity ({queuedIdentity.UserSid}); the offboarding window was not opened.");
            throw new InvalidOperationException($"The AD account for '{username}' changed since it was queued (a different identity). Nothing was launched - review the person before retrying.");
        }
        try
        {
            var runFolder = OffboardingLogStore.Reserve(_appLog.LogDirectory, username);
            sessionPath = Path.Combine(runFolder, $"{OffboardingOutcomeEvaluator.SessionFilePrefix}{Guid.NewGuid():N}.json");
        }
        catch (Exception ex)
        {
            RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            SaveAndRefresh();
            MessageBox.Show(this, "Could not create the shared offboarding log folder. No offboarding was launched. " + ex.Message, "Offboarding Logs", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        var offboardingAd = _adService;
        if (string.IsNullOrEmpty(prefillTicket) && RequiredTicketField.CanOfferSkip && string.IsNullOrEmpty(_adOverrideUsername))
            prefillTicket = TicketRequirement.NewBypass();
        var launched = LaunchOffboardingScript(
            OffboardingLaunchArguments.Build(username, expectedOffboardingSid, prefillTicket, sessionPath, Path.Combine(_appLog.LogDirectory, "UserAccess")),
            () => OnOffboardingToolClosed(itemId, deviceName, username, sessionPath, offboardingAd, expectedOffboardingSid));
        if (!launched)
        {
            RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            SaveAndRefresh();
            return false;
        }
        Log($"Launched the offboarding tool for '{username}' (device '{deviceName}')...", AppLogLevel.Info);
        return true;
    }

    /// <summary>Starts Offboarding2026.ps1 with <paramref name="scriptArgs"/> plus the SU
    /// credential handoff, and runs <paramref name="onClosed"/> on the UI thread once the tool's
    /// window closes. Shared by the normal offboarding launch and its undo mode. Returns false
    /// (after telling the operator) if the process couldn't be started.</summary>
    private bool LaunchOffboardingScript(IReadOnlyList<string> scriptArgs, Action onClosed)
    {
        // The signature is checked HERE, before anything secret exists: a script that fails never
        // gets the SU credential file. The file is then held open (shared-read, no writers) until
        // the tool exits, so it can't be swapped between this check and PowerShell reading it.
        FileStream scriptLock;
        try
        {
            scriptLock = new FileStream(OffboardingScriptPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the offboarding script: {ex.Message}", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        var signature = ScriptSignatureVerifier.Verify(OffboardingScriptPath, OffboardingScriptSigning.AllowedSignerThumbprints);
        if (!signature.IsValid)
        {
            scriptLock.Dispose();
            _audit.Record(SecurityEventType.ScriptSignatureRefused, SecuritySeverity.Critical, _suUsername, Path.GetFileName(OffboardingScriptPath),
                $"Offboarding script refused ({signature.Status}): {signature.Detail}");
            Log($"The offboarding script failed its signature check ({signature.Status}) - not launched, no credentials were handed over.", AppLogLevel.Error);
            var remediation = signature.Detail.Contains("0x800B0109", StringComparison.OrdinalIgnoreCase)
                ? "Close and reopen the latest Inventory Manager release to configure its signing-certificate trust. For an older installation, run \\\\fileserver.example.test\\IT-Apps\\InventoryApp\\Support\\Repair-InventoryAppTrust.cmd as the affected Windows user. If Windows policy blocks per-user trust, IT must deploy the certificate through Group Policy."
                : "Reinstall or update Inventory Manager. If this keeps happening, tell IT - the script may have been tampered with.";
            MessageBox.Show(this,
                $"The offboarding script failed its signature check, so it was not launched and no credentials were used.\r\n\r\n{signature.Detail}\r\n\r\n{remediation}",
                "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        // Hand the currently-authenticated SU identity to the script so its own on-prem AD writes
        // (Disable-ADAccount, Set-ADAccountPassword, etc.) run as that account instead of silently
        // falling back to whatever Windows session launched Inventory Manager - see
        // TryExportSuCredentialFile's own comment for why this matters and how it's kept safe.
        var credentialFilePath = TryExportSuCredentialFile();
        if (credentialFilePath is null)
        {
            // Never let the tool fall back to the Windows session - everything runs as SU.
            scriptLock.Dispose();
            MessageBox.Show(this, "Could not hand your SU credentials to the offboarding tool, so it was not launched. (It never runs as your Windows account.) Try again; if this keeps happening, check the Inventory Manager log.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        Process process;
        // Lets this offboarding window reuse - and share - the Exchange / Graph sign-in for up to 30 minutes instead of asking
        // again in every window. The pipe is current-user-only and only accepts the window process started below.
        var cloudBridge = new DistributionMembershipBridge(_adService, _audit, _suUsername, "offboarding", exchangeSession: _exchangeSession, graphSession: _graphSession, sharePointSession: _sharePointSession);
        try
        {
            cloudBridge.Start();
            // ArgumentList (not a hand-quoted Arguments string) so .NET escapes each value
            // per-argument regardless of what it contains. Bypass, because the signature was just
            // verified above (valid AND pinned to the Example IT Scripts cert). AllSigned used to do
            // this job, but it applies to every module the script loads too: each Microsoft Graph/
            // Exchange module import made PowerShell prompt "run software from this untrusted
            // publisher?" in a console hidden behind the tool, which froze it (found 2026-10-08).
            var startInfo = new ProcessStartInfo { FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"), UseShellExecute = false };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(OffboardingScriptPath);
            foreach (var arg in scriptArgs)
            {
                startInfo.ArgumentList.Add(arg);
            }
            startInfo.ArgumentList.Add("-UseBrowserSso");
            startInfo.ArgumentList.Add("-CloudSessionPipe");
            startInfo.ArgumentList.Add(cloudBridge.PipeName);
            var resultIndex = scriptArgs.ToList().IndexOf("-ResultFile");
            if (resultIndex >= 0 && resultIndex + 1 < scriptArgs.Count)
            {
                startInfo.ArgumentList.Add("-LogDirectory");
                startInfo.ArgumentList.Add(Path.GetDirectoryName(scriptArgs[resultIndex + 1])!);
            }
            if (credentialFilePath is not null)
            {
                startInfo.ArgumentList.Add("-CredentialFile");
                startInfo.ArgumentList.Add(credentialFilePath);
            }
            process = OperatorProcessIdentity.Start(startInfo);
            cloudBridge.BindProcess(process.Id);
        }
        catch (Exception ex)
        {
            cloudBridge.Dispose();
            scriptLock.Dispose();
            if (credentialFilePath is not null)
            {
                try { File.Delete(credentialFilePath); } catch { /* best-effort cleanup */ }
            }
            MessageBox.Show(this, $"Could not launch the offboarding tool: {ex.Message}", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        process.EnableRaisingEvents = true;
        var launchedProcessId = process.Id;
        process.Exited += (_, _) =>
        {
            scriptLock.Dispose();
            cloudBridge.ProcessExited(launchedProcessId);
            cloudBridge.Dispose();
            // The app OWNS cleanup of the exported SU credential file - never rely on the external
            // script having deleted it. If the script was AllSigned-blocked (bad/missing
            // signature), errored before its own cleanup line, or the window was closed early, the
            // DPAPI-encrypted SU credential would otherwise linger in %TEMP%, recoverable by any
            // process running as this same Windows user. By the time the child process has exited
            // it has long since read the file, so deleting here can't race the handoff.
            if (credentialFilePath is not null)
            {
                try { File.Delete(credentialFilePath); } catch { /* already gone if the script deleted it first */ }
            }
            // Exited fires on a background thread pool thread, and can fire long after this
            // method returns (the operator may spend many minutes in the external tool) - marshal
            // back to the UI thread, and don't touch the form at all if it's already gone.
            if (!IsDisposed)
            {
                BeginInvoke(onClosed);
            }
        };
        return true;
    }

    /// <summary>Deletes any stale offboarding SU-credential handoff file left in %TEMP% by a prior
    /// run that didn't get to clean up (crash, AllSigned block before the script's own delete, hard
    /// power-off). Runs once at startup; best-effort and never throws. Only files older than an
    /// hour are removed, so a concurrent same-user instance mid-offboard keeps its in-flight file.</summary>
    private static void SweepStaleOffboardCredentialFiles()
    {
        try
        {
            var dir = Path.GetTempPath();
            var candidates = Directory.EnumerateFiles(dir, TempCredentialCleanup.OffboardCredentialSearchPattern)
                .Select(path => (Path: path, LastWriteUtc: File.GetLastWriteTimeUtc(path)));
            foreach (var stale in TempCredentialCleanup.StaleFiles(candidates, DateTime.UtcNow, TimeSpan.FromHours(1)))
            {
                try { File.Delete(stale); } catch { /* best-effort - another instance may have it */ }
            }

            // Offboarding session records / undo reports (no secrets, but they hold the user's
            // pre-offboarding groups and settings). Normally deleted once the operator finishes,
            // undoes or defers; a crash can orphan one. A day's grace so a second instance's
            // long-open offboarding tool never has its live record swept.
            var sessionFiles = Directory.EnumerateFiles(dir, OffboardingOutcomeEvaluator.SessionFileSearchPattern)
                .Concat(Directory.EnumerateFiles(dir, OffboardingOutcomeEvaluator.UndoReportFileSearchPattern))
                .Select(path => (Path: path, LastWriteUtc: File.GetLastWriteTimeUtc(path)));
            foreach (var stale in TempCredentialCleanup.StaleFiles(sessionFiles, DateTime.UtcNow, TimeSpan.FromDays(1)))
            {
                try { File.Delete(stale); } catch { /* best-effort */ }
            }
        }
        catch
        {
            // Best-effort housekeeping - never let it interfere with launch.
        }
    }

    /// <summary>Hands the currently-authenticated SU identity (the same one this session's own AD
    /// writes already use - see IAdService.Credentials) to the offboarding script via its
    /// -CredentialFile parameter, so the script's Disable-ADAccount/Set-ADAccountPassword/etc.
    /// calls run as that account too, instead of silently defaulting to whatever Windows session
    /// launched Inventory Manager. Found live 2026-09-16: an operator whose SU login succeeded
    /// still got "Insufficient access rights" from the offboarding tool, because the tool never
    /// received any credential and fell back to the operator's own (non-delegated) Windows logon.
    ///
    /// The script expects a path to a PSCredential exported via Export-Clixml (DPAPI-encrypted,
    /// readable only by this same Windows account) and deletes that file itself once it's read it
    /// - a one-shot handoff. To build that file, this shells out to a short, fixed PowerShell
    /// command (no interpolated/untrusted text in the command string itself - the plaintext
    /// password and username are piped over that child process's stdin, never placed on a command
    /// line or in an environment variable, matching this app's existing arg-injection discipline;
    /// the output path travels via an environment variable instead, since it isn't secret and
    /// avoids any quoting concern). Returns null (script falls back to its own Credential
    /// Manager/interactive prompt, same as today) when no SU/override credential is active - i.e.
    /// the operator chose "Use My Windows Session for AD" - or if the export itself fails for any
    /// reason; either way this must never block the offboarding tool from launching at all.</summary>
    private string? TryExportSuCredentialFile()
    {
        var credentials = _adService.Credentials;
        if (credentials is null)
        {
            return null;
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"{TempCredentialCleanup.OffboardCredentialPrefix}{Guid.NewGuid():N}.xml");
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(
                "$u = [Console]::In.ReadLine(); $p = [Console]::In.ReadLine(); " +
                "$sec = ConvertTo-SecureString $p -AsPlainText -Force; " +
                "$cred = New-Object System.Management.Automation.PSCredential($u, $sec); " +
                "$cred | Export-Clixml -Path $env:INVMGR_CRED_OUT");
            startInfo.EnvironmentVariables["INVMGR_CRED_OUT"] = tempPath;

            using var exportProcess = OperatorProcessIdentity.Start(startInfo);
            exportProcess.StandardInput.WriteLine(credentials.Username);
            exportProcess.StandardInput.WriteLine(credentials.ToNetworkCredential().Password);
            exportProcess.StandardInput.Close();
            if (!exportProcess.WaitForExit(15_000) || exportProcess.ExitCode != 0 || !File.Exists(tempPath))
            {
                Log("Could not hand off SU credentials to the offboarding tool - it will fall back to its own credential prompt/Credential Manager entry.", AppLogLevel.Warning);
                return null;
            }
            return tempPath;
        }
        catch (Exception ex)
        {
            Log($"Could not hand off SU credentials to the offboarding tool: {ex.Message} - it will fall back to its own credential prompt/Credential Manager entry.", AppLogLevel.Warning);
            try { if (File.Exists(tempPath)) { File.Delete(tempPath); } } catch { /* best-effort cleanup */ }
            return null;
        }
    }

    /// <summary>Runs once Offboarding2026.ps1's window closes. Reads the session record the tool
    /// wrote and only offers the device/computer side (Finish) - or Undo - when it shows a REAL
    /// run for this device's own user; a window closed without running, test runs only, a run
    /// against a different user, or no record at all (script blocked/crashed) changes nothing.
    /// Always re-fetches the row by Id rather than closing over any earlier reference: the
    /// periodic 15s refresh (or even this method's own dialogs pumping messages) can reload
    /// _store.Items - and every InventoryItem instance with it - while the external tool or these
    /// dialogs are open.</summary>
    private void OnOffboardingToolClosed(int itemId, string deviceName, string username, string sessionPath, IAdService offboardingAd, string expectedSid)
    {
        var handedOffToUndo = false;
        var forceCompleted = false;
        try
        {
            var outcome = OffboardingOutcomeEvaluator.Evaluate(
                OffboardingOutcomeEvaluator.TryParseSession(TryReadAllText(sessionPath)), username, expectedSid);

            if (outcome.Kind == OffboardingOutcomeKind.Succeeded && offboardingAd.GetUserSid(username) != expectedSid)
                throw new InvalidOperationException("The employee's AD identity changed after offboarding. Device retirement was not authorized.");

            ResolveScheduledTerminationAfterRun(username, outcome);
            ReportOffboardingTicket(sessionPath,username,expectedSid);

            switch (outcome.Kind)
            {
                case OffboardingOutcomeKind.NoResult:
                    if (!Directory.Exists(Path.GetDirectoryName(sessionPath)))
                    {
                        Log($"Offboarding window closed for '{username}' without starting a run; no offboarding log folder was created.");
                        return;
                    }
                    Log($"The offboarding tool for '{username}' closed without reporting anything (crashed, was killed, or failed before it started) - '{deviceName}' and its computer were left unchanged.", AppLogLevel.Warning);
                    MessageBox.Show(this,
                        $"The offboarding tool for {username} closed without reporting a result - it may have crashed or been closed forcibly.\r\n\r\nNothing was changed for '{deviceName}'. Check shared logs: {Path.GetDirectoryName(sessionPath)}",
                        "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                case OffboardingOutcomeKind.NothingRan:
                    Log($"Offboarding tool closed for '{username}' - no real (non-test) run happened, so '{deviceName}' was left unchanged.");
                    return;
                case OffboardingOutcomeKind.OtherUserOnly:
                    var others = string.Join(", ", outcome.OtherUsers);
                    Log($"The offboarding tool opened for '{username}' (device '{deviceName}') was run against {others} instead - '{deviceName}' was deliberately left unchanged.", AppLogLevel.Warning);
                    MessageBox.Show(this,
                        $"The offboarding tool was run for {others}, not for {username}.\r\n\r\n'{deviceName}' belongs to {username}, so it and its computer were left unchanged. If {username} still needs offboarding, use Offboard User again.",
                        "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
            }

            if (outcome.Kind == OffboardingOutcomeKind.CompletedWithErrors)
            {
                Log($"Offboarding tool for '{username}' finished with problems: {string.Join(" | ", outcome.FailedSteps)}", AppLogLevel.Warning);
            }

            while (true)
            {
                using var dialog = new OffboardingDecisionDialog(deviceName, username, outcome, OwnerToolsVisible);
                dialog.ShowDialog(this);
                switch (dialog.Decision)
                {
                    case OffboardingDecision.Finish:
                        if (outcome.Kind != OffboardingOutcomeKind.Succeeded) { Log("Device retirement blocked because account offboarding is incomplete.", AppLogLevel.Warning); return; }
                        FinishOffboardingSync(itemId, deviceName, username, outcome.Ticket, offboardingAd);
                        return;
                    case OffboardingDecision.ForceComplete:
                    {
                        if(!OwnerToolsVisible||outcome.Kind!=OffboardingOutcomeKind.CompletedWithErrors)return;
                        if(offboardingAd.GetUserSid(username)!=expectedSid)throw new InvalidOperationException("The selected AD identity changed. Reload the person.");
                        var forceText=$"Force complete offboarding for {username}?\r\n\r\nUnfinished actions:\r\n"+string.Join("\r\n",outcome.FailedSteps.Select(s=>"• "+s))+"\r\n\r\nConfirm you have reviewed these actions and accept responsibility for completing this offboarding. The original action results remain in the log. Device retirement still requires its normal AD checks.";
                        if(MessageBox.Show(this,forceText,"Force complete offboarding",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)continue;
                        var forceTicket = RequiredTicketField.ChooseLinkedAction(this, outcome.Ticket ?? "", "Offboarding completion ticket");
                        if (forceTicket is null) continue;
                        using var forceScope = TicketRequirement.Begin(forceTicket);
                        _audit.Record(SecurityEventType.OwnerTicketBypassUsed,SecuritySeverity.Warning,_suUsername,username,"Owner force completed offboarding. Unfinished actions: "+string.Join(" | ",outcome.FailedSteps));
                        forceCompleted=true;
                        Log($"Offboarding force completed for {username} by {_suUsername}. Unfinished actions retained: {string.Join(" | ",outcome.FailedSteps)}",AppLogLevel.Warning);
                        ReportTicketAction("Account offboarding",username,$"Offboarding for {username} has been successfully completed.",forceTicket);
                        FinishOffboardingSync(itemId,deviceName,username,forceTicket,offboardingAd);
                        return;
                    }
                    case OffboardingDecision.Undo:
                        if (!ConfirmOffboardingUndo(deviceName, username, outcome))
                        {
                            continue;   // back to the three choices
                        }
                        handedOffToUndo = StartOffboardingUndo(itemId, deviceName, username, sessionPath, outcome.Ticket);
                        return;
                    default:
                        Log($"Offboarding tool closed for '{deviceName}' ({username}) - finish/undo deferred by operator; nothing changed on the device or its computer.");
                        return;
                }
            }
        }
        finally
        {
            // The undo keeps the record locked and still needs the session file - it cleans both
            // up itself when the undo window closes.
            if (!handedOffToUndo)
            {
                CompleteOffboardingLogs(sessionPath);
                ReleaseOffboardLock(itemId);
            }
            CompleteQueuedOffboarding(username, sessionPath, handedOffToUndo, forceCompleted);
        }
    }

    private bool ConfirmOffboardingUndo(string deviceName, string username, OffboardingOutcome outcome)
    {
        var text = $"Undo the offboarding of {username}?\r\n\r\n" +
                   $"This reverses the {outcome.UndoableChangeCount} change(s) the offboarding tool made: the account is re-enabled, and its groups, OU, description, mailbox settings, permissions and licenses are put back the way they were.\r\n\r\n";
        if (outcome.NotUndoableNotes.Count > 0)
        {
            text += "Recorded exceptions (cloud mailbox changes can be reviewed in the next window):\r\n" + string.Join("\r\n", outcome.NotUndoableNotes.Select(n => " - " + n)) + "\r\n\r\n";
        }
        text += $"'{deviceName}' and its computer are not touched.\r\n\r\nSign-in windows for Exchange / Microsoft Graph / SharePoint may appear.";
        return MessageBox.Show(this, text, "Undo Offboarding", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    /// <summary>Launches the script's undo mode against the session record. Returns true when the
    /// undo is running - it then owns the record lock and both temp files until it closes.</summary>
    private bool StartOffboardingUndo(int itemId, string deviceName, string username, string sessionPath, string? ticket)
    {
        var choice = string.IsNullOrWhiteSpace(ticket) ? ticket : RequiredTicketField.ChooseLinkedAction(this, ticket, "Restore offboarding ticket");
        if (choice is null && !string.IsNullOrWhiteSpace(ticket)) return false;
        using var requiredTicket = TicketRequirement.Begin(choice);
        ticket = TicketRequirement.Current;
        var reportPath = Path.Combine(Path.GetDirectoryName(sessionPath)!, $"{OffboardingOutcomeEvaluator.UndoReportFilePrefix}{Guid.NewGuid():N}.json");
        var launched = LaunchOffboardingScript(
            ["-UndoFrom", sessionPath, "-UndoUser", username, "-ResultFile", reportPath],
            () => OnOffboardingUndoClosed(itemId, deviceName, username, sessionPath, reportPath, ticket));
        if (!launched)
        {
            return false;
        }
        Log($"Undo of the offboarding for '{username}' started - '{deviceName}' is left as it is.", AppLogLevel.Warning);
        return true;
    }

    private void OnOffboardingUndoClosed(int itemId, string deviceName, string username, string sessionPath, string reportPath, string? ticket)
    {
        using var requiredTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(ticket);
        try
        {
            var report = OffboardingOutcomeEvaluator.TryParseUndoReport(TryReadAllText(reportPath));
            if (report is null)
            {
                Log($"The undo tool for '{username}' closed without reporting a result - check {Path.GetDirectoryName(reportPath)}.", AppLogLevel.Error);
                _audit.Record(SecurityEventType.OffboardingUndone, SecuritySeverity.Warning, _suUsername, username,
                    $"Undo of the offboarding for '{username}' (device '{deviceName}') was started but reported no result.");
                MessageBox.Show(this,
                    $"The undo tool for {username} closed without reporting a result, so it's unknown what (if anything) was restored.\r\n\r\nCheck {Path.GetDirectoryName(reportPath)}. '{deviceName}' was not changed.",
                    "Undo Offboarding", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            foreach (var line in report.Undone) { Log($"Undo ({username}) restored - {line}"); }
            foreach (var line in report.Failed) { Log($"Undo ({username}) FAILED - {line}", AppLogLevel.Error); }
            foreach (var line in report.NotUndoable) { Log($"Undo ({username}) can't reverse - {line}", AppLogLevel.Warning); }

            var summary = $"{report.Undone.Count} restored, {report.Failed.Count} failed, {report.NotUndoable.Count} can't be undone";
            if (report.CompletedAt is null)
            {
                summary += " (the undo was interrupted before it finished)";
            }
            var restoreSucceeded=report.CompletedAt is not null&&report.Failed.Count==0&&!report.NotUndoable.Any(n=>!n.StartsWith("RandomPassword:",StringComparison.Ordinal)&&!n.StartsWith("RevokeSessions:",StringComparison.Ordinal));
            _audit.Record(SecurityEventType.OffboardingUndone, restoreSucceeded?SecuritySeverity.Info:SecuritySeverity.Warning, _suUsername, username,
                $"Offboarding of '{username}' undone (device '{deviceName}', ticket #{ticket ?? "n/a"}): {summary}.");
            try
            {
                AdNoteAppender.Append(_adService, username, $"Offboarding undone by {_suUsername}{(string.IsNullOrEmpty(ticket) ? "" : $" - Ticket # {ticket}")}: {summary}.");
            }
            catch (Exception ex)
            {
                Log($"Undo finished for '{username}', but the AD Notes entry could NOT be written: {ex.Message}", AppLogLevel.Warning);
            }

            static string Section(string title, IReadOnlyList<string> items)
            {
                if (items.Count == 0) { return ""; }
                var shown = items.Take(12).Select(i => " - " + i).ToList();
                if (items.Count > 12) { shown.Add($" - ...and {items.Count - 12} more (see the Activity Log)"); }
                return $"{title}\r\n{string.Join("\r\n", shown)}\r\n\r\n";
            }
            var message = $"Undo finished for {username}: {summary}.\r\n\r\n" +
                          Section("Could not be restored - fix these by hand:", report.Failed) +
                          Section("Can't be undone - follow up:", report.NotUndoable) +
                          $"'{deviceName}' and its computer were not changed.";
            MessageBox.Show(this, message, "Undo Offboarding", MessageBoxButtons.OK,
                report.Failed.Count > 0 || report.CompletedAt is null ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        finally
        {
            CompleteOffboardingLogs(sessionPath);
            ReleaseOffboardLock(itemId);
        }
    }

    // ---- Scheduled offboarding ----
    // Nothing here ever runs an offboarding by itself. A due entry only PROMPTS the admin who has
    // the app open; "Offboard Now" then starts the normal supervised tool via StartOffboarding, so
    // it uses that admin's own SU login and Microsoft sign-in and no credential is ever stored.

    /// <summary>True when there is at least one scheduled offboarding pending or needing review - the File menu
    /// item is hidden otherwise. If the file can't be read it stays hidden rather than showing an empty list.</summary>
    private bool HasScheduledTerminationsToShow()
    {
        try
        {
            return _scheduledTerminations.LoadPending().Count > 0
                || _scheduledTerminations.Load().Any(t => t.State == ScheduledTerminationState.NeedsReview);
        }
        catch
        {
            return false;
        }
    }

    private string ScheduledTerminationsMenuText()
    {
        try
        {
            var pending = _scheduledTerminations.LoadPending();
            var attention = _scheduledTerminations.Load().Count(t => t.State == ScheduledTerminationState.NeedsReview);
            if (attention > 0) return $"Scheduled Offboarding... ({attention} need review, {pending.Count} pending)";
            if (pending.Count == 0)
            {
                return "Scheduled Offboarding...";
            }
            var due = pending.Count(t => ScheduledTerminationRules.IsDue(t, DateTime.UtcNow));
            return due > 0
                ? $"Scheduled Offboarding... ({pending.Count} pending, {due} due)"
                : $"Scheduled Offboarding... ({pending.Count} pending)";
        }
        catch
        {
            return "Scheduled Offboarding...";
        }
    }

    private bool HasPendingScheduledTermination(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }
        try { return _scheduledTerminations.FindPendingForUser(username.Trim()) is not null; }
        catch { return false; }
    }

    private void InvokeScheduleTermination(string statusKey)
    {
        const string title = "Schedule Offboarding";
        var selected = GetSelectedItem(statusKey);
        if (selected is null)
        {
            MessageBox.Show(this, "Select exactly one device to schedule its user's offboarding.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ScheduleOffboardingForRecord(selected);
    }

    private void ScheduleOffboardingForRecord(InventoryItem selected)
    {
        if(!OwnerToolsVisible)return;
        const string title = "Schedule Offboarding";
        var username = selected.Username.Trim();
        if (string.IsNullOrWhiteSpace(username))
        {
            MessageBox.Show(this, $"'{selected.DeviceName}' has no linked AD username. Open Edit Item and enter the person's name (the Username fills itself in) first.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (HoneytokenPolicy.IsHoneytokenUser(username))
        {
            _audit.Record(SecurityEventType.HoneytokenTripped, SecuritySeverity.Critical, _suUsername, username,
                $"Termination scheduling attempted against honeytoken account '{username}'. Refused; nothing changed.");
            Log($"Termination scheduling attempted against honeytoken account '{username}' - refused and alerted.", AppLogLevel.Error);
            MessageBox.Show(this, $"'{username}' is a monitored decoy account. This attempt has been logged and alerted. Nothing was changed.", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (RefuseIfProtectedAccount(username, title))
        {
            return;
        }

        ScheduledTermination? existing;
        try
        {
            existing = _scheduledTerminations.FindPendingForUser(username);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not read the scheduled offboarding: {ex.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (existing is not null)
        {
            EditScheduledTermination(existing);
            return;
        }

        using var dialog = new ScheduleTerminationDialog(selected.FullName, username, selected.DeviceName.Trim(), null, _adService);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        using var requiredScheduleTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(dialog.Ticket);
        var entry = new ScheduledTermination
        {
            Username = username,
            DisplayName = selected.FullName,
            DeviceName = selected.DeviceName.Trim(),
            ItemId = selected.Id,
            DueAtUtc = dialog.DueLocal.ToUniversalTime(),
            Ticket = dialog.Ticket,
            Notes = dialog.Notes,
            ScheduledBy = _suUsername,
            ScheduledAtUtc = DateTime.UtcNow,
        };
        try
        {
            entry.AutomaticPlan = PrepareAutomaticPlan(dialog.AutomaticPlan, username);
            if (_scheduledTerminations.Add(entry) is null)
            {
                MessageBox.Show(this, $"Another admin just scheduled an offboarding for {username}. Open File → Scheduled Offboarding to see or change it.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not save the schedule: {ex.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _audit.Record(SecurityEventType.TerminationScheduled, SecuritySeverity.Info, _suUsername, username,
            $"Offboarding of '{username}' scheduled for {dialog.DueLocal:M/d/yyyy h:mm tt} (ticket #{entry.Ticket}, device '{entry.DeviceName}').");
        Log($"Scheduled the offboarding of '{username}' for {dialog.DueLocal:M/d/yyyy h:mm tt} (ticket #{entry.Ticket}).");
        MessageBox.Show(this,
            $"Offboarding of {username} scheduled for {dialog.DueLocal:dddd, M/d/yyyy 'at' h:mm tt}.\r\n\r\nThe schedule is saved. Automatic plans run on the scheduling PC while Inventory Manager is open under the scheduling admin. Reminder-only schedules prompt an admin.",
            title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Edit (or remove, from inside the dialog) a pending schedule. Returns true when the
    /// stored list may have changed, so a list dialog should reload.</summary>
    private bool EditScheduledTermination(ScheduledTermination entry)
    {
        const string title = "Edit Scheduled Offboarding";
        using var dialog = new ScheduleTerminationDialog(entry.DisplayName, entry.Username, entry.DeviceName, entry, _adService);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return false;
        }
        if (dialog.RemoveRequested)
        {
            return CancelScheduledTermination(entry);
        }
        using var requiredScheduleTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(dialog.Ticket);
        try
        {
            if (!_scheduledTerminations.Reschedule(entry.Id, dialog.DueLocal.ToUniversalTime(), dialog.Ticket, dialog.Notes, PrepareAutomaticPlan(dialog.AutomaticPlan, entry.Username), _suUsername))
            {
                MessageBox.Show(this, $"The scheduled offboarding for {entry.Username} is no longer pending - another admin may have completed or cancelled it. Nothing was changed.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not save the change: {ex.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        _audit.Record(SecurityEventType.TerminationScheduleChanged, SecuritySeverity.Info, _suUsername, entry.Username,
            $"Scheduled offboarding of '{entry.Username}' changed to {dialog.DueLocal:M/d/yyyy h:mm tt} (ticket #{dialog.Ticket}).");
        Log($"Changed the scheduled offboarding of '{entry.Username}' to {dialog.DueLocal:M/d/yyyy h:mm tt} (ticket #{dialog.Ticket}).");
        return true;
    }

    private bool CancelScheduledTerminationWithConfirm(ScheduledTermination entry)
    {
        var answer = MessageBox.Show(this,
            $"Cancel the scheduled offboarding for {entry.Username}?\r\n\r\nNothing is changed on the account.",
            "Cancel Scheduled Termination", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        return answer == DialogResult.Yes && CancelScheduledTermination(entry);
    }

    private bool CancelScheduledTermination(ScheduledTermination entry)
    {
        using var requiredTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(entry.Ticket);
        try
        {
            if (!_scheduledTerminations.Cancel(entry.Id, _suUsername, DateTime.UtcNow, $"Cancelled by {_suUsername}."))
            {
                MessageBox.Show(this, $"The scheduled offboarding for {entry.Username} was already completed or cancelled. Nothing was changed.", "Cancel Scheduled Termination", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return true;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not cancel the schedule: {ex.Message}", "Cancel Scheduled Termination", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        _audit.Record(SecurityEventType.TerminationScheduleCancelled, SecuritySeverity.Info, _suUsername, entry.Username,
            $"Scheduled offboarding of '{entry.Username}' (ticket #{entry.Ticket}) cancelled.");
        Log($"Cancelled the scheduled offboarding of '{entry.Username}' (ticket #{entry.Ticket}).");
        return true;
    }

    private void ShowScheduledTerminations(string? dueHeadline)
    {
        if(!OwnerToolsVisible)return;
        using var dialog = new ScheduledTerminationsDialog(_scheduledTerminations, _suUsername, dueHeadline, EditScheduledTermination, CancelScheduledTerminationWithConfirm);
        dialog.ShowDialog(this);
        if (dialog.OffboardRequested is { } chosen)
        {
            OffboardScheduledTermination(chosen);
        }
    }

    /// <summary>Prompts when a scheduled offboarding is due and nobody else is already handling
    /// it. Runs at launch and from the 15s timer; after showing, stays quiet for
    /// <see cref="TerminationPromptRepeat"/> so closing the dialog doesn't mean being nagged every
    /// 15 seconds, but a still-due entry does come back.</summary>
    private bool _checkingTerminations;

    private bool CanPromptForDueTerminations() => !_terminationPromptOpen && !IsDisposed && IsHandleCreated && Visible && Enabled
        && DateTime.UtcNow >= _nextTerminationPromptUtc
        && !Application.OpenForms.Cast<Form>().Any(f => !ReferenceEquals(f, this) && f.Visible);

    private async void CheckDueTerminations()
    {
        if (_checkingTerminations || !CanPromptForDueTerminations())
        {
            return;
        }

        IReadOnlyList<ScheduledTermination> due;
        _checkingTerminations = true;
        try
        {
            due = await Task.Run(() => ScheduledTerminationRules.DueForPrompt(_scheduledTerminations.Load(), _suUsername, DateTime.UtcNow));
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            Log($"Could not check scheduled offboarding: {ex.Message}", AppLogLevel.Warning);
            _nextTerminationPromptUtc = DateTime.UtcNow + TerminationPromptRepeat;
            return;
        }
        finally { _checkingTerminations = false; }
        if (due.Count == 0 || !CanPromptForDueTerminations())
        {
            return;
        }

        _terminationPromptOpen = true;
        try
        {
            var names = string.Join(", ", due.Take(4).Select(t => t.Username)) + (due.Count > 4 ? $" and {due.Count - 4} more" : "");
            var headline = due.Count == 1
                ? $"A scheduled offboarding is due: {names}. Offboard now, or close this to be reminded again in 30 minutes."
                : $"{due.Count} scheduled offboarding are due: {names}. Offboard now, or close this to be reminded again in 30 minutes.";
            Log($"Scheduled offboarding due: {names}.", AppLogLevel.Warning);
            ShowScheduledTerminations(headline);
        }
        finally
        {
            _terminationPromptOpen = false;
            _nextTerminationPromptUtc = DateTime.UtcNow + TerminationPromptRepeat;
        }
    }

    /// <summary>Starts the normal offboarding for a scheduled entry. Claims it first so a second
    /// admin who opens the app meanwhile isn't prompted for the same person; the claim is dropped
    /// again if the tool can't start, and the entry is completed when the tool reports a real run
    /// (see ResolveScheduledTerminationAfterRun).</summary>
    private void OffboardScheduledTermination(ScheduledTermination entry)
    {
        const string title = "Offboard User";
        try
        {
            if (!_scheduledTerminations.TryClaim(entry.Id, _suUsername, DateTime.UtcNow))
            {
                MessageBox.Show(this, $"The scheduled offboarding for {entry.Username} was just completed, cancelled, or picked up by another admin. Nothing was started.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not claim the scheduled offboarding: {ex.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var item = _store.Items.FirstOrDefault(i => i.Id == entry.ItemId && string.Equals(i.Username.Trim(), entry.Username, StringComparison.OrdinalIgnoreCase))
                   ?? _store.Items.Where(i => string.Equals(i.Username.Trim(), entry.Username, StringComparison.OrdinalIgnoreCase))
                                  .OrderBy(i => i.Status == "Current" ? 0 : 1).FirstOrDefault();
        if (item is null)
        {
            ReleaseScheduledTerminationClaim(entry);
            MessageBox.Show(this,
                $"No inventory record is linked to {entry.Username} any more (the device may have been deleted or re-linked), so the offboarding tool can't be started from here.\r\n\r\nThe schedule is still pending. Find {entry.Username}'s device and use Offboard User, or Cancel the schedule.",
                title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Log($"Starting the scheduled offboarding of '{entry.Username}' (ticket #{entry.Ticket}, scheduled by {entry.ScheduledBy}).", AppLogLevel.Warning);
        if (!StartOffboarding(item, entry.Ticket))
        {
            ReleaseScheduledTerminationClaim(entry);
        }
    }

    private void ReleaseScheduledTerminationClaim(ScheduledTermination entry)
    {
        try { _scheduledTerminations.ReleaseClaim(entry.Id, _suUsername); }
        catch (Exception ex) { Log($"Could not release the claim on the scheduled offboarding of '{entry.Username}': {ex.Message}", AppLogLevel.Warning); }
    }

    /// <summary>Called when the offboarding tool closes. A real run for the user (however it was
    /// launched - from the schedule or the plain Offboard User command) completes that user's
    /// pending schedule; anything else just hands back a claim this session was holding.</summary>
    private void ResolveScheduledTerminationAfterRun(string username, OffboardingOutcome outcome)
    {
        try
        {
            var pending = _scheduledTerminations.FindPendingForUser(username);
            if (pending is null)
            {
                return;
            }
            if (outcome.Kind is not (OffboardingOutcomeKind.Succeeded or OffboardingOutcomeKind.CompletedWithErrors))
            {
                _scheduledTerminations.ReleaseClaim(pending.Id, _suUsername);
                return;
            }
            var note = outcome.Kind == OffboardingOutcomeKind.Succeeded
                ? "Offboarding tool completed with no errors."
                : $"Offboarding tool ran with problems: {string.Join(" | ", outcome.FailedSteps)}";
            if (_scheduledTerminations.CompletePendingForUser(username, _suUsername, DateTime.UtcNow, note) is not null)
            {
                _audit.Record(SecurityEventType.TerminationScheduleCompleted, SecuritySeverity.Info, _suUsername, username,
                    $"Scheduled offboarding of '{username}' (ticket #{pending.Ticket}) completed by {_suUsername}. {note}");
                Log($"Scheduled offboarding of '{username}' marked completed. {note}");
            }
        }
        catch (Exception ex)
        {
            Log($"Could not update the scheduled offboarding for '{username}': {ex.Message}", AppLogLevel.Warning);
        }
    }

    private void ReleaseOffboardLock(int itemId)
    {
        var lockRow = _store.Items.FirstOrDefault(i => i.Id == itemId);
        if (lockRow is not null)
        {
            RecordEditLock.Release(lockRow, _suUsername);
        }
        // Offboarding already reports its own outcome. Keep the retirement changes in
        // the audit trail without sending a second inventory-change ticket email.
        SaveAndRefresh(reportTicket: false);
    }

    private static string? TryReadAllText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { /* best-effort - the startup sweep catches leftovers */ }
    }

    private void CompleteOffboardingLogs(string sessionPath)
    {
        if (!Directory.Exists(Path.GetDirectoryName(sessionPath))) return;
        try { OffboardingLogStore.Complete(Path.GetDirectoryName(sessionPath)!); }
        catch (Exception ex) { Log("Offboarding logs retained; five-run cleanup deferred: " + ex.Message, AppLogLevel.Warning); }
    }

    /// <summary>The device/computer half of offboarding, after a real run for this user: disable
    /// and move the computer, clear the row's user fields, move it to Disabled Devices, and note it
    /// on the user's AD account. The ticket comes from the tool's own run when it has one.</summary>
    private void FinishOffboardingSync(int itemId, string deviceName, string username, string? ticketFromTool, IAdService offboardingAd)
    {
        // Account security actions can complete while a loan is outstanding; do not
        // retire or clear either linked device until the loan has been reconciled.
        if (RefuseActiveLoaner(_store.Items.Where(i => i.Username.Equals(username, StringComparison.OrdinalIgnoreCase))))
        { Log("Account offboarding completed; device retirement is waiting for the active loaner to be returned/reconciled.", AppLogLevel.Warning); return; }
        InventoryItem? FetchRow() => _store.Items.FirstOrDefault(i => i.Id == itemId);
        if (FetchRow() is null)
        {
            MessageBox.Show(this, $"'{deviceName}' no longer exists in the inventory - it may have been deleted by another session. Nothing was updated.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var ticket = ticketFromTool;
        if(string.IsNullOrWhiteSpace(ticket))ticket=InventoryManager.Core.Tickets.TicketRequirement.Require();

        using var requiredRetirementTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(ticket);
        var currentRow = FetchRow();
        if (currentRow is null)
        {
            MessageBox.Show(this, $"'{deviceName}' no longer exists in the inventory - it may have been deleted by another session. Nothing was updated.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (InventorySchema.IsNoDevice(currentRow.DeviceName))
        {
            Log($"Account offboarding completed for '{username}' (ticket #{ticket}). No PC is assigned; no computer or device retirement was attempted.");
            return;
        }
        var disabledDescription = $"Disabled per ticket # {ticket}";
        bool RetirementVerified()
        {
            var computer = offboardingAd.GetComputer(deviceName);
            return computer is not null && !computer.Enabled
                && computer.DistinguishedName.EndsWith("," + DisabledComputersOuDn, StringComparison.OrdinalIgnoreCase)
                && string.Equals(computer.Description, disabledDescription, StringComparison.Ordinal);
        }
        try
        {
            offboardingAd.SetComputerEnabled(deviceName, false);
            offboardingAd.SetComputerDescription(deviceName, disabledDescription);
            MoveComputerIntoDisabledOuIfNeeded(deviceName, offboardingAd);
            if (!RetirementVerified())
                throw new InvalidOperationException("The computer's disabled state, destination OU and ticket description could not all be verified. Check AD before retrying.");
            Log($"Computer '{deviceName}' disabled and Description updated (ticket #{ticket}).");
        }
        catch (Exception ex)
        {
            // A directory write can report an error after some or all changes took effect.
            // Accept only fresh evidence of every required final value on the same DC.
            var reconciled = false;
            try { reconciled = RetirementVerified(); }
            catch (Exception readError) { Log($"Could not recheck '{deviceName}' after the AD error: {readError.Message}", AppLogLevel.Warning); }
            if (reconciled)
            {
                Log($"Computer '{deviceName}' returned an AD error ({ex.Message}), but a fresh read verified disabled state, Disabled Computers OU and ticket description. Completing inventory retirement.", AppLogLevel.Warning);
            }
            else
            {
            Log($"'{deviceName}' offboarding tool completed, but the computer object could NOT be updated in AD as {offboardingAd.Credentials?.Username}: {ex.Message}", AppLogLevel.Error);
            MessageBox.Show(this, $"Could not complete the computer update in AD: {ex.Message}\r\n\r\nInventory assignment and status were retained. Use an AD account delegated to disable/update/move this computer and retry the device action. Some AD operations may already have succeeded.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
            }
        }

        var eset = MoveRetiredComputerInEset(deviceName);
        if (eset is not null && !eset.IsSuccess && eset.Outcome != EsetMoveOutcome.DeviceNotFound)
        {
            MessageBox.Show(this, $"ESET: {eset.Message}\r\n\r\n'{deviceName}' was not moved in ESET - move it in the ESET console yourself. Everything else in the offboarding is done.", "Offboard User", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        var notesUpdated = false;
        if (!string.IsNullOrWhiteSpace(username))
        {
            try
            {
                AdNoteAppender.Append(offboardingAd, username, $"Offboarded by {_suUsername} - Ticket # {ticket}. Computer '{deviceName}' disabled and moved to Disabled Devices.");
                notesUpdated = true;
            }
            catch (Exception ex)
            {
                Log($"'{deviceName}' offboarding finished, but the AD Notes entry could NOT be written for '{username}': {ex.Message}", AppLogLevel.Warning);
            }
        }

        // ESET/confirmation windows pump the refresh timer and can replace every row.
        currentRow = FetchRow();
        if (currentRow is null || !string.Equals(currentRow.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(currentRow.Username) && !string.Equals(currentRow.Username, username, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The device assignment changed during offboarding. Review the current record before retiring it.");
        // Completing a verified offboarding is separate from the owner-only manual Clear assignment command.
        if(UserNoDevice.HasAssignedUser(currentRow) && !(currentRow.IsSharedGeneric && string.IsNullOrWhiteSpace(currentRow.Username)))
            UserNoDevice.MoveUserToNoDevice(_store.Items,currentRow).NoDeviceRow.Status=InventorySchema.PeopleOnlyStatus;
        else UserNoDevice.ClearAssignment(currentRow);
        currentRow["StaffType"] = "";
        currentRow.Status = "DisabledDevices";
        currentRow.ADComputerDisabled = "Computer object disabled in AD";
        currentRow.ADFlagReason = "";
        currentRow.Description = disabledDescription;
        currentRow.Username = "";
        currentRow.FirstName = "";
        currentRow.LastName = "";
        currentRow["CellPhone"] = "";
        currentRow["DeviceModel"] = "";

        Log($"Device retirement finished: '{deviceName}' disabled and verified in AD (ticket #{ticket}), assigned-user fields cleared, moved to Disabled Devices. AD Notes: {(notesUpdated ? "updated" : "not updated; see log")}.", notesUpdated ? AppLogLevel.Info : AppLogLevel.Warning);
    }

    private TabPage BuildTab(string statusKey, string statusLabel, IReadOnlyList<MoveTarget> moveTargets, bool hideCreateButtons)
    {
        var tabPage = new TabPage { Text = statusLabel };

        var topPanel = new Panel { Dock = DockStyle.Top, Height = 40 };
        var lblSearch = new Label { Text = "Search:", Location = new Point(10, 12), Size = new Size(50, 20) };
        var txtSearch = new TextBox { Location = new Point(65, 9), Size = new Size(300, 20) };
        _searchBoxes[statusKey] = txtSearch;
        topPanel.Controls.Add(lblSearch);
        topPanel.Controls.Add(txtSearch);

        var btnClearSearch = new Button { Text = "✕", Location = new Point(368, 8), Size = new Size(24, 22) };
        btnClearSearch.Click += (_, _) => txtSearch.Clear();
        topPanel.Controls.Add(btnClearSearch);

        var lblStatus = new Label { Location = new Point(400, 12), Size = new Size(850, 20), ForeColor = Color.DarkRed };
        _statusLabels[statusKey] = lblStatus;
        topPanel.Controls.Add(lblStatus);

        var grid = new DoubleBufferedDataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = true,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
            RowHeadersVisible = false,
            AllowUserToResizeRows = false,
            AutoGenerateColumns = false,
        };
        // Explicit fixed columns, in exactly InventorySchema.GridColumns' order - everything else
        // the underlying DataTable carries (Id, every non-grid field) simply has no grid column at
        // all, so there's no hide-and-reorder dance to get wrong. The full record is still reached
        // via double-click/right-click Edit.
        foreach (var (key, header) in InventorySchema.GridColumnsFor(statusKey))
        {
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = key, DataPropertyName = key, HeaderText = header,
                Width = key is "RepairProblem" or "PlannedRepairs" ? 260 : 130 });
        }
        _grids[statusKey] = grid;

        var contextMenu = new ContextMenuStrip();
        var runDeviceAudit=OwnerMenu("Run Audit…");
        runDeviceAudit.Click+=(_,_)=>{if(GetSelectedItem(statusKey) is {} device)ShowRunAudit(device.DeviceName);};
        contextMenu.Items.Add(runDeviceAudit);
        var menuEdit = new ToolStripMenuItem("Edit Item");
        menuEdit.Click += (_, _) => EditSelectedItem(statusKey);
        contextMenu.Items.Add(menuEdit);
        var linkRecordTicket = OwnerMenu("Link to ticket...");
        linkRecordTicket.Click += async (_, _) => { if(GetSelectedItem(statusKey) is { } selected) await LinkRecordTicketAsync(selected); };
        contextMenu.Items.Add(linkRecordTicket);
        var splashtopConnect = OwnerMenu("Connect via Splashtop...");
        var splashtopSetup = OwnerMenu("Splashtop account...");
        splashtopConnect.Click += async (_, _) => { if (GetSelectedItem(statusKey) is { } device) await OpenSplashtopAsync(device); };
        splashtopSetup.Click += async (_, _) => { if (GetSelectedItem(statusKey) is { } device) await OpenSplashtopAsync(device, true); };
        contextMenu.Items.AddRange([splashtopConnect, splashtopSetup]);
        var menuDelete = RestrictedMenu("Delete Item",RestrictedInventoryAction.DeleteItem);
        menuDelete.Click += (_, _) => DeleteSelectedItems(statusKey);
        contextMenu.Items.Add(menuDelete);

        // Maintainer, 2026-09-23: "Device Inventory" pulled out of the "Move to" submenu into its
        // own top-level item - promoting a device back into active service is common enough (and
        // distinct enough, given the Edit Item prompt + AD re-enable it triggers) to deserve its
        // own line rather than being buried a level down alongside every other destination.
        var currentTarget = moveTargets.FirstOrDefault(t => !t.IsDomainMove && t.StatusKey == "Current");
        if (currentTarget is not null && statusKey!=OffDomainTabKey)
        {
            var menuMoveToCurrent = new ToolStripMenuItem("Move to Device Inventory");
            menuMoveToCurrent.Click += (_, _) => MoveSelectedItems(statusKey, "Current");
            contextMenu.Items.Add(menuMoveToCurrent);
        }

        var menuMoveTo = new ToolStripMenuItem("Move to");
        foreach (var target in moveTargets.Where(t => (t != currentTarget || statusKey==OffDomainTabKey) && (t.StatusKey != "Servers" || CanShowAction(RestrictedInventoryAction.MarkServer))))
        {
            var menuMoveTarget = new ToolStripMenuItem(target.Label.Replace("&","&&"));
            if(target.StatusKey=="Servers")_restrictedViewItems.Add((menuMoveTarget,RestrictedInventoryAction.MarkServer));
            menuMoveTarget.Click += (_, _) =>
            {
                if (target.IsDomainMove)
                {
                    SetDeviceDomain(statusKey, target.DomainValue!, target.Label);
                }
                else
                {
                    MoveSelectedItems(statusKey, target.StatusKey!);
                }
            };
            menuMoveTo.DropDownItems.Add(menuMoveTarget);
        }
        contextMenu.Items.Add(menuMoveTo);

        contextMenu.Items.Add(new ToolStripSeparator());

        var menuCheckAd = RestrictedMenu("Check AD",RestrictedInventoryAction.CheckAd);
        menuCheckAd.Click += (_, _) => InvokeAdCheckForSelected(statusKey);
        contextMenu.Items.Add(menuCheckAd);
        // Direct manual override (Maintainer, 2026-09-18) - just flips the computer object's
        // userAccountControl bit in AD, nothing else (no OU move, no inventory tab change) - for
        // ad-hoc troubleshooting rather than any of the tab-driven auto-enable/disable flows
        // elsewhere in this class (Move to, Offboard User, Transfer User's computer handoff).
        var menuToggleComputerEnabled = new ToolStripMenuItem("Disable Device");
        menuToggleComputerEnabled.Click += (_, _) => InvokeToggleComputerEnabled(statusKey);
        contextMenu.Items.Add(menuToggleComputerEnabled);
        var menuClearAssignment = RestrictedMenu("Clear assignment...",RestrictedInventoryAction.ClearAssignment);
        menuClearAssignment.Click += (_, _) => ClearAssignmentForSelected(statusKey);
        contextMenu.Items.Add(menuClearAssignment);
        var menuRepairHistory=new ToolStripMenuItem("Repair order / history...");
        menuRepairHistory.Click+=(_,_)=>{if(GetSelectedItem(statusKey) is {} device)OpenRepairOrder(device);};
        contextMenu.Items.Add(menuRepairHistory);
        contextMenu.Opening+=(_,_)=>menuRepairHistory.Visible=GetSelectedItem(statusKey) is {} device&&DeviceRepairs.History(device).Count>0;
        var menuMatchUser = new ToolStripMenuItem("Match User") { Visible = false };   // removed from the right-click menu (Maintainer, 2026-10-19); Edit Item auto-matches the AD user
        menuMatchUser.Click += (_, _) => InvokeMatchUserToAd(statusKey);
        contextMenu.Items.Add(menuMatchUser);
        var menuTransferUser = new ToolStripMenuItem("Transfer User");
        menuTransferUser.Click += (_, _) => InvokeTransferUser(statusKey);
        contextMenu.Items.Add(menuTransferUser);
        var menuTransferDevice = new ToolStripMenuItem("Transfer device...");
        menuTransferDevice.Click += (_, _) => TransferDevice(statusKey);
        contextMenu.Items.Add(menuTransferDevice);
        var menuCopyPermissions = new ToolStripMenuItem("Copy This User's Permissions...");
        menuCopyPermissions.Click += (_, _) => InvokeCopyPermissionsFromRow(statusKey);
        if(statusKey is not ("Current" or OffDomainTabKey))contextMenu.Items.Add(menuCopyPermissions);
        var menuViewAccess = OwnerMenu("View User's Access...");
        menuViewAccess.Click += (_, _) => InvokeViewUserAccess(statusKey);
        if(statusKey is not ("Current" or OffDomainTabKey))contextMenu.Items.Add(menuViewAccess);
        var menuOffboardUser = new ToolStripMenuItem("Offboard User");
        menuOffboardUser.Click += (_, _) => InvokeOffboardUser(statusKey);
        if(statusKey is not ("Current" or OffDomainTabKey))contextMenu.Items.Add(menuOffboardUser);
        // Schedule it for later instead - see ScheduledTermination. Nothing runs by itself; the
        // next admin with the app open is prompted when it's due.
        var menuScheduleTermination = OwnerMenu("Schedule Offboarding...");
        menuScheduleTermination.Click += (_, _) => InvokeScheduleTermination(statusKey);
        if(statusKey is not ("Current" or OffDomainTabKey))contextMenu.Items.Add(menuScheduleTermination);

        contextMenu.Items.Add(new ToolStripSeparator());

        // "Pull the log for this record" - Maintainer, 2026-09-16: the Inventory Change Log (Security
        // menu) already records every field change forever, unbounded by AD Notes' ~1000-char cap -
        // this just filters that same ledger down to one device instead of making him hunt through
        // "View Recent Inventory Changes" for it.
        var menuChangeHistory = OwnerMenu("View Change History...");
        menuChangeHistory.Click += (_, _) => ShowDeviceChangeHistory(statusKey);
        contextMenu.Items.Add(menuChangeHistory);

        contextMenu.Items.Add(new ToolStripSeparator());

        // One toggle instead of two opposite fixed-action items - label reflects the FIRST
        // selected row's current state and clicking it flips ALL selected rows to the opposite.
        var menuToggleHighlight = OwnerMenu("Ignore Highlight Color");
        menuToggleHighlight.Click += (_, _) => InvokeToggleHighlight(statusKey);
        contextMenu.Items.Add(menuToggleHighlight);

        // Maintainer, 2026-09-17: a per-row opt-out from Active Directory Sync (File menu) for a
        // known-good exception it would otherwise flag/relocate - e.g. a shared/kiosk device with
        // no real assigned user, or a computer intentionally left disabled while still in active
        // use. Independent of Ignore Highlight Color above (that only suppresses row coloring; this
        // actually stops AD Sync from touching the row at all - see AdUserMatchCheckService.Run).
        // Deliberately does NOT affect the separate "Check AD" action above, which is an explicit,
        // one-off manual check the operator asked for on this specific row.
        var menuToggleAdSync = RestrictedMenu("Exclude from AD Sync",RestrictedInventoryAction.AdSyncExclusion);
        menuToggleAdSync.Click += (_, _) => InvokeToggleAdSync(statusKey);
        contextMenu.Items.Add(menuToggleAdSync);

        // Maintainer, 2026-09-24: a quick one-click way to file a record as a server - see
        // MarkSelectedAsServer for exactly what it does. Disabled on the Servers tab itself since
        // there's nothing to do there (already marked).
        var menuMarkAsServer = RestrictedMenu("Mark as Server",RestrictedInventoryAction.MarkServer);
        menuMarkAsServer.Click += (_, _) => MarkSelectedAsServer(statusKey);
        contextMenu.Items.Add(menuMarkAsServer);

        _contextMenuValidRow[statusKey] = false;
        contextMenu.Opening += (_, e) =>
        {
            var count = grid.SelectedRows.Count;
            e.Cancel = count == 0 || !_contextMenuValidRow[statusKey];
            if (e.Cancel)
            {
                return;
            }
            menuEdit.Text = count > 1 ? $"Edit ({count})" : "Edit Item";
            menuDelete.Text = count > 1 ? $"Delete ({count})" : "Delete Item";
            menuEdit.Enabled = count == 1;
            linkRecordTicket.Enabled = count == 1;
            splashtopConnect.Enabled = splashtopSetup.Enabled = count == 1
                && GetSelectedItem(statusKey) is { } remoteDevice && !InventorySchema.IsNoDevice(remoteDevice.DeviceName);
            menuTransferUser.Enabled = count == 1;
            menuTransferDevice.Enabled = count == 1 && GetSelectedItem(statusKey) is { } transferDevice
                && !InventorySchema.IsNoDevice(transferDevice.DeviceName) && !transferDevice.IsSharedGeneric
                && transferDevice.Status is "Current" or "ITStock" or "DisabledDevices" && LoanerAssignment.Get(transferDevice) is null;
            menuCopyPermissions.Enabled = count == 1;
            menuViewAccess.Enabled = count == 1;
            menuOffboardUser.Enabled = count == 1;
            menuScheduleTermination.Enabled = count == 1;
            menuChangeHistory.Enabled = count == 1;
            menuClearAssignment.Enabled = GetSelectedItems(statusKey).Any(i => !InventorySchema.IsNoDevice(i.DeviceName) && (UserNoDevice.HasAssignmentData(i) || !string.IsNullOrEmpty(i.ADFlagReason)));
            var firstItem = GetSelectedItem(statusKey) ?? _store.Items.FirstOrDefault(i => i.Id == (int)((DataRowView)grid.SelectedRows[0].DataBoundItem!).Row["Id"]);
            menuScheduleTermination.Text = count == 1 && firstItem is not null && HasPendingScheduledTermination(firstItem.Username)
                ? "Edit Scheduled Offboarding..."
                : "Schedule Offboarding...";
            var currentlyIgnored = firstItem?.IgnoreHighlight == "Yes";
            menuToggleHighlight.Text = currentlyIgnored ? "Show Highlight Color" : "Ignore Highlight Color";
            var currentlyExcludedFromAdSync = firstItem?.IgnoreAdSync == "Yes";
            menuToggleAdSync.Text = currentlyExcludedFromAdSync ? "Include in AD Sync" : "Exclude from AD Sync";
            var currentlyDisabledInAd = !string.IsNullOrWhiteSpace(firstItem?.ADComputerDisabled);
            menuToggleComputerEnabled.Text = currentlyDisabledInAd ? "Enable Device" : "Disable Device";
            menuMarkAsServer.Enabled = statusKey != "Servers";
        };
        grid.ContextMenuStrip = contextMenu;
        if(statusKey=="DisabledDevices")
        {
            menuTransferDevice.Text="Enable & Transfer Device";
            contextMenu.Items.Clear();
            var sendRepair=new ToolStripMenuItem("Send to repair...");
            sendRepair.Click+=(_,_)=>{if(GetSelectedItem(statusKey) is {} device)SendDeviceForRepair(device);};
            var restoreDevice = new ToolStripMenuItem("Enable && Move to Device Inventory");
            restoreDevice.Click += (_, _) => RestoreDisabledDevices();
            contextMenu.Opening += (_, _) => restoreDevice.Enabled = !_restoringDisabledDevices && grid.SelectedRows.Count > 0;
            contextMenu.Items.AddRange([menuEdit, restoreDevice, menuTransferDevice, menuClearAssignment, sendRepair, menuRepairHistory, menuDelete]);
        }
        if(statusKey=="Limbo")
        {
            var returnLoaner=new ToolStripMenuItem("Return Loaner / Restore Original");
            returnLoaner.Click+=(_,_)=>{if(GetSelectedItem(statusKey) is {} device)ReturnLoanerDevice(device);};
            contextMenu.Items.Clear();
            var completeRepair=new ToolStripMenuItem("Mark repaired");
            completeRepair.Click+=async(_,_)=>{if(GetSelectedItem(statusKey) is {} device)await CompleteStandaloneDeviceRepairAsync(device);};
            contextMenu.Opening+=(_,_)=>completeRepair.Enabled=GetSelectedItem(statusKey) is {} device&&DeviceRepairs.Current(device) is {Standalone:true,ClosedAt:null};
            contextMenu.Items.AddRange([menuEdit,returnLoaner,completeRepair]);
            contextMenu.Opening+=(_,_)=>returnLoaner.Enabled=GetSelectedItem(statusKey) is {} device && LoanerAssignment.Get(device) is not null && !_loanerChangeRunning;
        }
        contextMenu.Opening+=(_,e)=>{if(!e.Cancel)MenuLayout.CleanSeparators(contextMenu.Items);};
        grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) { _activeTaskTicket = ""; EditSelectedItem(statusKey); } };

        // Port of the PS build's grid MouseDown handler: a right-click on an unselected row must
        // select just that row first (WinForms doesn't do this by default), or the context menu
        // would open against whatever was selected before - a right-click on empty grid space
        // must not open the menu at all, regardless of stale selection left over from earlier.
        grid.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right)
            {
                return;
            }
            var hit = grid.HitTest(e.X, e.Y);
            if (hit.RowIndex >= 0)
            {
                if (!grid.Rows[hit.RowIndex].Selected)
                {
                    grid.ClearSelection();
                    grid.Rows[hit.RowIndex].Selected = true;
                }
                var colIndex = hit.ColumnIndex;
                if (colIndex < 0 || !grid.Columns[colIndex].Visible)
                {
                    colIndex = grid.Columns.Cast<DataGridViewColumn>().First(c => c.Visible).Index;
                }
                grid.CurrentCell = grid.Rows[hit.RowIndex].Cells[colIndex];
                _contextMenuValidRow[statusKey] = true;
            }
            else
            {
                _contextMenuValidRow[statusKey] = false;
            }
        };

        // Row color-coding (port of the PS build's CellFormatting handler): CellFormatting fires
        // once per visible cell, so applying the same BackColor decision in every cell of a row
        // is what makes the whole row appear one color - same trick the PS build relied on.
        // Priority order matches the PS source exactly: Ignore Highlight overrides everything,
        // then computer-disabled (grey) > computer-not-found (purple) > user-not-found (red) >
        // any other AD flag (orange) > missing Serial # (pink).
        grid.CellFormatting += (_, e) =>
        {
            if (e.RowIndex < 0 || grid.Rows[e.RowIndex].DataBoundItem is not DataRowView rowView)
            {
                return;
            }

            if (grid.Columns[e.ColumnIndex].DataPropertyName == "DeviceName")
            {
                var groupCount = (string)rowView.Row["GroupCount"];
                if (!string.IsNullOrWhiteSpace(groupCount))
                {
                    var isPrimary = (string)rowView.Row["GroupPrimary"] == "Yes";
                    if (isPrimary)
                    {
                        var key = DeviceGrouping.GroupKey((string)rowView.Row["Status"], $"{e.Value}");
                        var expanded = _expandedGroups.Contains(key);
                        var extra = int.Parse(groupCount) - 1;
                        var noun = extra == 1 ? "user" : "users";
                        var arrow = expanded ? "▼" : "▶";
                        e.Value = $"{arrow} {e.Value}  (+{extra} other {noun})";
                    }
                    else
                    {
                        e.Value = "      ↳ " + e.Value;
                    }
                    e.FormattingApplied = true;
                }
            }

            if (!string.IsNullOrWhiteSpace((string)rowView.Row["IgnoreHighlight"]) || e.CellStyle is null)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace((string)rowView.Row["ADComputerDisabled"]))
            {
                e.CellStyle.BackColor = Color.FromArgb(200, 200, 200);
                return;
            }
            if (!string.IsNullOrWhiteSpace((string)rowView.Row["ADComputerNotFound"]))
            {
                e.CellStyle.BackColor = Color.FromArgb(216, 191, 255);
                return;
            }
            var adFlag = (string)rowView.Row["ADFlagReason"];
            if (adFlag == "No matching AD user found")
            {
                e.CellStyle.BackColor = Color.FromArgb(255, 150, 150);
                return;
            }
            if (!string.IsNullOrWhiteSpace(adFlag))
            {
                e.CellStyle.BackColor = Color.FromArgb(255, 224, 178);
                return;
            }
            if (string.IsNullOrWhiteSpace((string)rowView.Row["SerialNumber"]))
            {
                e.CellStyle.BackColor = Color.MistyRose;
            }
        };

        // Clicking the expand/collapse arrow on a primary row's Device cell toggles that group.
        grid.CellClick += (_, e) =>
        {
            if (e.RowIndex < 0 || grid.Columns[e.ColumnIndex].DataPropertyName != "DeviceName")
            {
                return;
            }
            if (grid.Rows[e.RowIndex].DataBoundItem is not DataRowView rowView || (string)rowView.Row["GroupPrimary"] != "Yes")
            {
                return;
            }
            ToggleDeviceGroup(DeviceGrouping.GroupKey((string)rowView.Row["Status"], (string)rowView.Row["DeviceName"]));
        };

        txtSearch.TextChanged += (_, _) => ApplyFilter(statusKey);

        var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 45 };
        var x = 10;
        if (!hideCreateButtons)
        {
            var btnAdd = new Button { Text = "Add Item", Location = new Point(x, 8), Size = new Size(90, 28) };
            btnAdd.Click += (_, _) => AddItem(statusKey);
            bottomPanel.Controls.Add(btnAdd);
            x += 100;
        }
        var btnEdit = new Button { Text = statusKey == "Limbo" ? "Repair order" : "Edit Item", Location = new Point(x, 8), Size = new Size(90, 28) };
        var btnDelete = new Button { Text = "Delete Item", Location = new Point(x + 100, 8), Size = new Size(90, 28), Visible = CanShowAction(RestrictedInventoryAction.DeleteItem) };
        btnEdit.Click += (_, _) => EditSelectedItem(statusKey);
        btnDelete.Click += (_, _) => DeleteSelectedItems(statusKey);
        bottomPanel.Controls.Add(btnEdit);
        bottomPanel.Controls.Add(btnDelete);
        _restrictedViewControls.Add((btnDelete,RestrictedInventoryAction.DeleteItem));
        x += 200;

        var lblMoveTo = new Label { Text = "Move to:", Location = new Point(x, 13), Size = new Size(55, 20) };
        bottomPanel.Controls.Add(lblMoveTo);
        x += 58;

        var cmbMoveTarget = new ComboBox { Location = new Point(x, 10), Size = new Size(160, 20), DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (var target in moveTargets.Where(t => t.StatusKey != "Servers" || CanShowAction(RestrictedInventoryAction.MarkServer)))
        {
            cmbMoveTarget.Items.Add(target.Label);
        }
        if (cmbMoveTarget.Items.Count > 0)
        {
            cmbMoveTarget.SelectedIndex = 0;
        }
        bottomPanel.Controls.Add(cmbMoveTarget);
        _viewMoveLists.Add((cmbMoveTarget,moveTargets));
        x += 165;

        var btnMove = new Button { Text = "Move", Location = new Point(x, 7), Size = new Size(70, 28) };
        btnMove.Click += (_, _) =>
        {
            if (cmbMoveTarget.SelectedIndex < 0)
            {
                MessageBox.Show(this, "Choose a destination tab first.", "Move", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var targetLabel = (string)cmbMoveTarget.SelectedItem!;
            var target = moveTargets.First(t => t.Label == targetLabel);
            if (target.IsDomainMove)
            {
                SetDeviceDomain(statusKey, target.DomainValue!, target.Label);
            }
            else
            {
                MoveSelectedItems(statusKey, target.StatusKey!);
            }
        };
        bottomPanel.Controls.Add(btnMove);
        x += 80;

        if (!hideCreateButtons)
        {
            var btnImport = new Button { Text = "Import CSV", Location = new Point(x, 8), Size = new Size(90, 28) };
            btnImport.Click += (_, _) => ImportItemsCsv(statusKey);
            bottomPanel.Controls.Add(btnImport);
            x += 100;
        }

        var btnExport = new Button { Text = "Export CSV", Location = new Point(x, 8), Size = new Size(90, 28) };
        btnExport.Click += (_, _) => ExportItemsCsv(statusKey);
        bottomPanel.Controls.Add(btnExport);
        x += 100;

        var lblLegend = new Label
        {
            Text = "Pink=NoSerial  Orange=AcctDisabled  Red=UserNotInAD  Purple=CompNotInAD  Grey=CompOff",
            Location = new Point(x, 14),
            AutoSize = true,
            ForeColor = Color.Gray,
        };
        bottomPanel.Controls.Add(lblLegend);

        if(statusKey=="Limbo")
        {
            bottomPanel.Controls.Clear();
            btnEdit.Text="Edit Item";
            btnEdit.Location=new Point(10,8);
            var returnLoaner=new Button{Text="Return Loaner / Restore Original",Location=new Point(110,8),AutoSize=true};
            returnLoaner.Click+=(_,_)=>{if(GetSelectedItem(statusKey) is {} device)ReturnLoanerDevice(device);};
            grid.SelectionChanged+=(_,_)=>returnLoaner.Enabled=GetSelectedItem(statusKey) is {} device && LoanerAssignment.Get(device) is not null && !_loanerChangeRunning;
            returnLoaner.Enabled=false;
            var completeRepair=new Button{Text="Mark repaired",Location=new Point(360,8),AutoSize=true};
            completeRepair.Click+=async(_,_)=>{if(GetSelectedItem(statusKey) is {} device)await CompleteStandaloneDeviceRepairAsync(device);};
            grid.SelectionChanged+=(_,_)=>completeRepair.Enabled=GetSelectedItem(statusKey) is {} device&&DeviceRepairs.Current(device) is {Standalone:true,ClosedAt:null};
            completeRepair.Enabled=false;
            bottomPanel.Controls.AddRange([btnEdit,returnLoaner,completeRepair]);
        }
        else if(statusKey=="DisabledDevices")
        {
            bottomPanel.Controls.Clear();
            btnEdit.Location=new Point(10,8);
            var enableTransfer=new Button{Text="Enable & Transfer Device",Location=new Point(110,8),AutoSize=true};
            enableTransfer.Click+=(_,_)=>TransferDevice(statusKey);
            grid.SelectionChanged+=(_,_)=>enableTransfer.Enabled=GetSelectedItem(statusKey) is {} device && !device.IsSharedGeneric && LoanerAssignment.Get(device) is null && !_deviceTransferRunning;
            enableTransfer.Enabled=false;
            var restoreDevice = new Button { Text = "Enable && Move to Device Inventory", AutoSize = true,
                Location = new Point(enableTransfer.Left + enableTransfer.GetPreferredSize(Size.Empty).Width + 10, 8) };
            restoreDevice.Click += (_, _) => RestoreDisabledDevices();
            btnDelete.Location = new Point(restoreDevice.Left + restoreDevice.GetPreferredSize(Size.Empty).Width + 10, 8);
            bottomPanel.Controls.AddRange([btnEdit, enableTransfer, restoreDevice, btnDelete]);
        }

        tabPage.Controls.Add(grid);
        tabPage.Controls.Add(bottomPanel);
        tabPage.Controls.Add(topPanel);
        return tabPage;
    }

    private void LoadAndRefreshAll()
    {
        _store.Load();
        _lastKnownFileWriteTimeUtc = File.Exists(_store.DataFilePath) ? File.GetLastWriteTimeUtc(_store.DataFilePath) : DateTime.MinValue;
        RefreshAllTabs();
    }

    /// <summary>Every column sort, selection, and scroll position a grid had right before its
    /// DataSource gets torn down and rebuilt from scratch - see RefreshAllTabs. Keyed on the
    /// inventory Id, never a row index or DataGridViewRow reference, since neither survives a
    /// rebuild (sorting/filtering can freely change which index a given record lands on, and the
    /// old DataTable/DataView/rows are discarded entirely).</summary>
    private sealed record GridViewState(string? SortColumnKey, SortOrder SortOrder, HashSet<int> SelectedIds, int? FirstVisibleId);

    private static GridViewState CaptureGridState(DataGridView grid)
    {
        var selectedIds = grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(r => (int)((DataRowView)r.DataBoundItem!).Row["Id"])
            .ToHashSet();
        int? firstVisibleId = null;
        if (grid.Rows.Count > 0 && grid.FirstDisplayedScrollingRowIndex is >= 0 and var visibleIndex
            && grid.Rows[visibleIndex].DataBoundItem is DataRowView visibleRow)
        {
            firstVisibleId = (int)visibleRow.Row["Id"];
        }
        return new GridViewState(grid.SortedColumn?.Name, grid.SortOrder, selectedIds, firstVisibleId);
    }

    /// <summary>Best-effort and non-blocking, same treatment as every other cosmetic/automatic
    /// side-effect in this class - restoring the view is never allowed to throw and break the real
    /// refresh it's piggybacking on, so every step here is wrapped defensively.</summary>
    private static void RestoreGridState(DataGridView grid, GridViewState state)
    {
        try
        {
            if (state.SortColumnKey is not null && state.SortOrder != SortOrder.None && grid.Columns[state.SortColumnKey] is { } column)
            {
                grid.Sort(column, state.SortOrder == SortOrder.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending);
            }
        }
        catch { /* cosmetic only - a failed re-sort must never break the underlying refresh */ }

        try
        {
            // Find every row that matches a previously-selected Id, plus an "anchor" row to scroll
            // back into view - the first previously-selected row if there was one, otherwise
            // whatever row was merely scrolled into view before (nothing was selected, but the
            // operator's place in a long list should still not jump back to the top).
            var matchingRows = new List<DataGridViewRow>();
            DataGridViewRow? anchorRow = null;
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.DataBoundItem is not DataRowView drv)
                {
                    continue;
                }
                var rowId = (int)drv.Row["Id"];
                if (state.SelectedIds.Contains(rowId))
                {
                    matchingRows.Add(row);
                    anchorRow ??= row;
                }
                else if (anchorRow is null && state.SelectedIds.Count == 0 && rowId == state.FirstVisibleId)
                {
                    anchorRow = row;
                }
            }

            // Assigning a brand-new DataSource leaves WinForms free to pick its own default
            // current cell/selection (typically row 0, asserted right after this call returns) -
            // set CurrentCell to the real anchor FIRST so it wins that race (this is also what
            // actually scrolls the row into view), THEN re-assert every previously-selected row's
            // .Selected afterward, since moving CurrentCell alone can clear a multi-row selection.
            if (anchorRow is not null)
            {
                grid.CurrentCell = anchorRow.Cells[0];
            }
            else
            {
                grid.ClearSelection();
            }
            foreach (var row in matchingRows)
            {
                row.Selected = true;
            }
            if (matchingRows.Count == 0 && anchorRow is not null)
            {
                grid.ClearSelection();
            }
        }
        catch { /* cosmetic only - a failed selection/scroll restore must never break the refresh */ }
    }

    /// <summary>Rebuilds every tab's grid from the current in-memory item list - called after
    /// every save, so this runs constantly (every Edit, every Move, every AD Sync, even just
    /// opening a record for editing acquires its lock via a save). Maintainer, 2026-09-17: "after
    /// any little thing the screen refreshes and messes up what I'm doing" - the DataTable/DataView
    /// backing every grid is thrown away and rebuilt from scratch each time (needed, since the
    /// underlying data can have genuinely changed - a row added/deleted/moved by this session or
    /// another one), which used to silently reset column sort, selection, and scroll position back
    /// to nothing on every single refresh. Now captures each grid's view state immediately before
    /// tearing it down and restores it immediately after, so a routine background refresh (or even
    /// just opening a record - see TryAcquireEditLock) no longer feels like starting over.</summary>
    private void RefreshAllTabs()
    {
        var priorStates = _baseFilters.Keys.ToDictionary(k => k, k => CaptureGridState(_grids[k]));
        var table = InventoryGridBuilder.BuildTable(_store.Items, _expandedGroups);
        foreach (var statusKey in _baseFilters.Keys)
        {
            var view = new DataView(table) { RowFilter = _baseFilters[statusKey] };
            _grids[statusKey].DataSource = view;
            ApplyFilter(statusKey);
            RestoreGridState(_grids[statusKey], priorStates[statusKey]);
        }
        RefreshPeopleTab();
    }

    private void ApplyFilter(string statusKey)
    {
        UpdateTabStatusLabel(statusKey);
        if (_grids[statusKey].DataSource is not DataView view)
        {
            return;
        }
        var term = _searchBoxes[statusKey].Text.Trim();
        var baseFilter = _baseFilters[statusKey];
        if (string.IsNullOrWhiteSpace(term))
        {
            // Collapsed duplicate-group members stay hidden until expanded - but a search should
            // always be able to surface them, since "why can't I find John's laptop" would be a
            // confusing result for a feature meant to reduce clutter, not hide data.
            view.RowFilter = $"{baseFilter} AND [GroupCollapsed] <> 'Yes'";
            return;
        }
        var escaped = InventoryGridBuilder.EscapeForRowFilter(term);
        var fieldClauses = InventorySchema.VisibleFieldDefs.Select(f => $"[{f.Key}] LIKE '%{escaped}%'");
        view.RowFilter = $"{baseFilter} AND (" + string.Join(" OR ", fieldClauses) + ")";
    }

    /// <summary>Port of Update-TabStatusLabel: a fixed summary of the tab's own base filter
    /// (never affected by whatever's currently typed into that tab's search box).</summary>
    private void UpdateTabStatusLabel(string statusKey)
    {
        var rows = statusKey == OffDomainTabKey
            ? _store.Items.Where(i => i["Domain"].Trim() == "Off-Domain" && i.Status != "Servers" && i.Status != InventorySchema.PeopleOnlyStatus)
            : statusKey == "Servers"
                ? _store.Items.Where(i => i.Status == "Servers")
                : _store.Items.Where(i => i.Status == statusKey && i["Domain"].Trim() != "Off-Domain"
                    && (statusKey != "Current" || !InventorySchema.IsNoDevice(i.DeviceName)));
        _statusLabels[statusKey].Text = TabStatusSummaryCalculator.Compute(rows).ToString();
    }

    /// <summary>Port of Set-DeviceDomain: sets the Domain field directly (Off Domain Laptops / back On
    /// Domain) rather than moving Status - a device can be both "Device Inventory" and
    /// Off-Domain at the same time, so this is independent of Move-SelectedItems entirely.</summary>
    private void SetDeviceDomain(string statusKey, string domainValue, string domainLabel)
    {
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select an item to move.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var promptText = items.Count == 1
            ? $"Move '{items[0].DeviceName}' to {domainLabel}?"
            : $"Move {items.Count} selected items to {domainLabel}?";
        var confirm = MessageBox.Show(this, promptText, "Confirm Move", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
        {
            return;
        }
        foreach (var item in items)
        {
            item["Domain"] = domainValue;
        }
        SaveAndRefresh();
    }

    private bool _readingInventory;
    private bool _checkingBackup;

    private async Task RefreshInventoryInBackgroundAsync()
    {
        if (_readingInventory || OwnedForms.Any(form => form.Modal)) return;
        _readingInventory = true;
        var baseline = _lastKnownFileWriteTimeUtc;
        var items = _store.Items;
        var path = _store.DataFilePath;
        try
        {
            var (stamp, snapshot) = await Task.Run(() =>
            {
                var writeTime = File.GetLastWriteTimeUtc(path);
                if (writeTime <= baseline) return (writeTime, (InventoryStore?)null);
                var loaded = new InventoryStore(path);
                loaded.Load();
                return (writeTime, loaded);
            });
            if (snapshot is null || IsDisposed || _lastKnownFileWriteTimeUtc != baseline
                || !ReferenceEquals(items, _store.Items) || OwnedForms.Any(form => form.Modal)) return;
            _lastKnownFileWriteTimeUtc = stamp;
            if (!_store.ApplyLoadedSnapshot(snapshot)) return;
            RefreshAllTabs();
            Log("Inventory refreshed automatically - picked up changes saved by another session.");
        }
        catch (Exception ex)
        {
            if (!IsDisposed) Log($"Could not refresh shared inventory: {ex.Message}", AppLogLevel.Warning);
        }
        finally { _readingInventory = false; }
    }

    private async Task CheckPeriodicBackupAsync()
    {
        if (_checkingBackup) return;
        _checkingBackup = true;
        try
        {
            var path = _store.DataFilePath;
            var error = await Task.Run(() => _backupManager.RunPeriodicCheck(path));
            if (!IsDisposed && error is not null)
                MessageBox.Show(this, $"Warning: automatic backup check failed: {error}", "Backup Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _checkingBackup = false; }
    }

    private void RefreshFromDiskIfChanged()
    {
        // Modal editors retain a record reference until they save/cancel. Refresh on the next tick after closing.
        if(OwnedForms.Any(form=>form.Modal))return;
        if (!File.Exists(_store.DataFilePath))
        {
            return;
        }
        var writeTime = File.GetLastWriteTimeUtc(_store.DataFilePath);
        if (writeTime > _lastKnownFileWriteTimeUtc)
        {
            LoadAndRefreshAll();
            Log("Inventory refreshed automatically - picked up changes saved by another session.");
        }
    }

    private InventoryItem? GetSelectedItem(string statusKey)
    {
        var grid = _grids[statusKey];
        if (grid.SelectedRows.Count != 1)
        {
            return null;
        }
        var id = (int)((DataRowView)grid.SelectedRows[0].DataBoundItem).Row["Id"];
        return _store.Items.FirstOrDefault(i => i.Id == id);
    }

    /// <summary>Multi-select counterpart of GetSelectedItem, in on-screen row order (matches the
    /// PS build's own `Sort-Object Index` before acting on a multi-row selection).</summary>
    private List<InventoryItem> GetSelectedItems(string statusKey)
    {
        var grid = _grids[statusKey];
        var ids = grid.SelectedRows.Cast<DataGridViewRow>()
            .OrderBy(r => r.Index)
            .Select(r => (int)((DataRowView)r.DataBoundItem!).Row["Id"])
            .ToList();
        return ids.Select(id => _store.Items.FirstOrDefault(i => i.Id == id)).OfType<InventoryItem>().ToList();
    }

    private bool _deviceImportRunning;
    private async void AddItem(string statusKey)
    {
        if(_deviceImportRunning)return;
        using var importScope=InventoryManager.Core.Tickets.TicketRequirement.BeginDeviceImport();
        using var dialog = new ItemEditDialog("Add Item", null, _store.Items, _adService, readLaps: device => new LapsPasswordService(_adService,_audit,_suUsername).ReadAsync(device));
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Result is null)
        {
            return;
        }
        var item = new InventoryItem { Id = InventorySchema.GetNextId(_store.Items), Status = statusKey };
        foreach (var (key, value) in dialog.Result)
        {
            item[key] = value;
        }
        _deviceImportRunning=true;
        try
        {
            await PrepareDeviceImportAsync(item);
            _store.Load();item.Id=InventorySchema.GetNextId(_store.Items);
            _store.Items.Add(item);SaveAndRefresh();
            Log($"Added new item '{item.DeviceName}'.");
        }
        catch(Exception ex){_store.Load();RefreshAllTabs();Log("Device import failed: "+ex.Message,AppLogLevel.Error);MessageBox.Show(this,ex.Message,"Device import",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{_deviceImportRunning=false;}
    }

    private async Task PrepareDeviceImportAsync(InventoryItem item)
    {
        if(item.Status!="DisabledDevices"||InventorySchema.IsNoDevice(item.DeviceName))return;
        try
        {
            await Task.Run(()=>InventoryManager.Core.Ad.DeviceImportPreparation.Prepare(_adService,item));
            _inventoryAudit.Record(SecurityEventType.InventoryFieldChanged,SecuritySeverity.Info,_suUsername,item.DeviceName,"Disabled-device import: AD computer disabled state verified. No OU move requested.");
        }
        catch
        {
            _inventoryAudit.Record(SecurityEventType.InventoryFieldChanged,SecuritySeverity.Warning,_suUsername,item.DeviceName,"Disabled-device import failed/unconfirmed. An AD disable may already have applied; inventory row not imported.");
            throw;
        }
    }

    private void EditSelectedItem(string statusKey)
    {
        var selected = GetSelectedItem(statusKey);
        if (selected is null)
        {
            MessageBox.Show(this, "Select exactly one item to edit.", "Edit Item", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (statusKey == "Limbo") OpenRepairOrder(selected);
        else EditInventoryRecord(selected.Id);
    }

    private bool _openingInventoryEditor;

    private async void EditInventoryRecord(int itemId)
    {
        if (_openingInventoryEditor) return;
        _openingInventoryEditor = true;
        var editorStore = new InventoryStore(_store.DataFilePath);
        InventoryItem? item = null;
        var lease = "";
        var saved = false;
        try
        {
            var error = await Task.Run(() => editorStore.AcquireRecordEdit(itemId, _suUsername));
            if (error is not null)
            {
                if (!IsDisposed) MessageBox.Show(this, error, "Edit Item", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            item = editorStore.Items.FirstOrDefault(row => row.Id == itemId);
            if (item is null || !string.Equals(item.EditLockedBy, _suUsername, StringComparison.OrdinalIgnoreCase)) return;
            lease = item.EditLockedAtUtc;
            if (IsDisposed) return;

            Log($"Opened '{item.DeviceName}' for editing.");
            var currentValues = InventorySchema.FieldDefs.ToDictionary(f => f.Key, f => item[f.Key]);
            using var dialog = new ItemEditDialog("Edit Item", currentValues, editorStore.Items, _adService,
                readLaps: device => new LapsPasswordService(_adService, _audit, _suUsername).ReadAsync(device));
            while (dialog.ShowDialog(this) == DialogResult.OK && dialog.Result is not null)
            {
                foreach (var (key, value) in dialog.Result) item[key] = value;
                if (item.Status == InventorySchema.PeopleOnlyStatus && !InventorySchema.IsNoDevice(item.DeviceName))
                    item.Status = "Current";
                if (item.IsSharedGeneric)
                {
                    item.Username = "";
                    item.ADFlagReason = "";
                }
                RecordEditLock.Release(item, _suUsername);
                var result = await Task.Run(() => editorStore.SaveRecordEdit(itemId, _suUsername, lease));
                if (result == InventorySaveResult.LockTimedOut)
                {
                    if (IsDisposed) return;
                    MessageBox.Show(this, "The shared inventory is busy. Select OK in Edit Item to try saving again.",
                        "Save Locked", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    continue;
                }
                saved = true;
                if (IsDisposed) return;
                var changes = editorStore.LastSaveFieldChanges;
                RecordFieldChangeAudits(changes);
                Log(changes.Count > 0 ? $"Saved '{item.DeviceName}' - {changes.Count} field(s) changed."
                                      : $"Saved '{item.DeviceName}' - no fields actually changed.");
                break;
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, ex.Message, "Edit Item", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (!saved && lease.Length > 0)
            {
                try { await Task.Run(() => editorStore.ReleaseRecordEdit(itemId, _suUsername, lease)); }
                catch (Exception ex)
                {
                    if (!IsDisposed) Log($"Could not release the record edit lock: {ex.Message}", AppLogLevel.Warning);
                }
            }
            _openingInventoryEditor = false;
            if (!IsDisposed) await RefreshInventoryInBackgroundAsync();
        }
    }

    private void DeleteSelectedItems(string statusKey)
    {
        if (!RequireInventoryAction(RestrictedInventoryAction.DeleteItem)) return;
        var grid = _grids[statusKey];
        if (grid.SelectedRows.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items to delete.", "Delete Item", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var ids = grid.SelectedRows.Cast<DataGridViewRow>()
            .Select(r => (int)((DataRowView)r.DataBoundItem!).Row["Id"])
            .ToList();
        var confirm = MessageBox.Show(this, $"Delete {ids.Count} selected item(s)? This cannot be undone.", "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
        {
            return;
        }
        var deletedNames = _store.Items.Where(i => ids.Contains(i.Id)).Select(i => i.DeviceName).ToList();
        if (RefuseActiveLoaner(_store.Items.Where(i => ids.Contains(i.Id)))) return;
        using var ticketScope = TicketRequirement.Begin();
        _store.Items.RemoveAll(i => ids.Contains(i.Id));
        SaveAndRefresh();
        Log($"Deleted {deletedNames.Count} item(s): {string.Join(", ", deletedNames)}.");
    }

    /// <summary>Statuses that represent a device NOT currently issued to anyone. Maintainer asked
    /// (2026-09-16) for two things whenever a device moves from one of these SPECIFICALLY to
    /// Device Inventory (i.e. the device is being handed to someone - NOT just leaving one of
    /// these statuses for anywhere at all, see the 2026-09-17 correction below): (1) check AD
    /// directly for whether the underlying computer object is actually disabled - never just trust
    /// InventoryItem.ADComputerDisabled, which can be stale if AD Sync hasn't run recently - and
    /// re-enable it if so, using whichever AD identity this session is authenticated as; (2) also
    /// prompt with the full Edit Item form as part of the same action so the admin fills in the new
    /// user's info instead of moving it with old/blank data and having to remember a separate edit
    /// afterward - see MoveSingleItemToCurrentWithEditPrompt. The edit prompt is deliberately
    /// single-item-only (editing several records inline isn't a pattern this app has anywhere
    /// else); a multi-select move still gets the AD re-enable check, just without the prompt.
    /// **2026-09-17 correction**: MoveSelectedItems used to gate the re-enable check on `fromStatus`
    /// alone, so it wrongly fired on ANY move away from one of these statuses regardless of
    /// destination (e.g. IT Stock -&gt; a since-removed status would have incorrectly re-enabled the
    /// computer even though the device isn't returning to service at all). Re-enabling now also
    /// requires `toStatus == "Current"` - see MoveSelectedItems and
    /// DisableComputerAndMoveToDisabledOuIfNeeded for the corresponding "every other destination
    /// pushes toward disabled instead" rule. **2026-09-23**: Terminated and Unknown removed from
    /// this set along with their tabs - ITStock and DisabledDevices are the only two "not currently
    /// issued to anyone" statuses left.</summary>
    private static readonly HashSet<string> DeviceReturnToServiceSources =
        new(StringComparer.OrdinalIgnoreCase) { "ITStock", "DisabledDevices" };

    /// <summary>Port of Move-SelectedItems: clears whichever AD flag drove the FROM tab's own
    /// auto-classification, since manually moving a row away is the human's explicit override -
    /// otherwise the next AD Sync/Check AD pass would just immediately flag it right back.</summary>
    private void MoveSelectedItems(string fromStatus, string toStatus)
    {
        if (toStatus == "Limbo") { foreach(var selected in GetSelectedItems(fromStatus).ToArray())SendDeviceForRepair(selected); return; }
        if (RefuseActiveLoaner(GetSelectedItems(fromStatus))) return;
        if (toStatus == "Servers" && !RequireInventoryAction(RestrictedInventoryAction.MarkServer)) return;
        var grid = _grids[fromStatus];
        if (grid.SelectedRows.Count == 0)
        {
            MessageBox.Show(this, "Select an item to move.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var ids = grid.SelectedRows.Cast<DataGridViewRow>()
            .OrderBy(r => r.Index)
            .Select(r => (int)((DataRowView)r.DataBoundItem!).Row["Id"])
            .ToList();

        if (ids.Count == 1 && toStatus == "Current" && DeviceReturnToServiceSources.Contains(fromStatus))
        {
            MoveSingleItemToCurrentWithEditPrompt(fromStatus, ids[0]);
            return;
        }

        var toLabel = InventorySchema.Statuses.First(s => s.Key == toStatus).Label;
        var promptText = ids.Count == 1
            ? $"Move '{_store.Items.First(i => i.Id == ids[0]).DeviceName}' to {toLabel}?"
            : $"Move {ids.Count} selected items to {toLabel}?";
        var confirm = MessageBox.Show(this, promptText, "Confirm Move", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
        {
            return;
        }
        using var ticketScope = TicketRequirement.Begin();
        // Re-enabling only ever happens when the destination is specifically Device Inventory
        // (Maintainer, 2026-09-17: "the only time a computer should be re-enabled, is when it's
        // moving from anywhere else TO the Device Inventory tab") - fixed a real bug here where
        // this used to fire on ANY move away from one of DeviceReturnToServiceSources, regardless
        // of where it was actually headed (e.g. IT Stock -> Unknown would have wrongly re-enabled
        // the computer even though the device isn't returning to service at all).
        var returningToService = toStatus == "Current" && DeviceReturnToServiceSources.Contains(fromStatus);
        var leavingDisabledOuForCurrent = fromStatus == "DisabledDevices" && toStatus == "Current";
        // Every move that does NOT land on Device Inventory pushes the computer toward disabled
        // instead - two different strengths, per Maintainer's own wording:
        //  - leaving Device Inventory specifically (regardless of destination): unconditional,
        //    no "already disabled" shortcut - a device stepping out of active service must always
        //    end up disabled and in the Disabled Computers OU.
        //  - any other move where neither end is Device Inventory (e.g. IT Stock -> Unknown):
        //    lazy - only act if AD actually shows it enabled right now; already-disabled is left
        //    completely alone.
        // **2026-09-24**: Servers is exempt from BOTH strengths, on either end of the move -
        // Maintainer: "the items are not in Device Inventory... they should not be affected." A
        // server's AD enabled state/OU placement isn't tied to a person's device lifecycle the way
        // a laptop's is, so filing something into (or out of) Servers must never touch AD at all.
        var movingAwayFromCurrent = fromStatus == "Current" && toStatus != "Current" && toStatus != "Servers";
        var movingBetweenNonCurrentTabs = fromStatus != "Current" && toStatus != "Current"
            && fromStatus != "Servers" && toStatus != "Servers";
        var movedNames = new List<string>();
        foreach (var item in _store.Items.Where(i => ids.Contains(i.Id)))
        {
            item.Status = toStatus;
            ClearAutoFlagsOnMove(item, fromStatus, toStatus);
            if (returningToService)
            {
                ReenableComputerInAdIfNeeded(item.DeviceName);
            }
            if (leavingDisabledOuForCurrent)
            {
                MoveComputerOutOfDisabledOuIfNeeded(item.DeviceName);
            }
            if (movingAwayFromCurrent)
            {
                DisableComputerAndMoveToDisabledOuIfNeeded(item.DeviceName, checkFirst: false);
            }
            else if (movingBetweenNonCurrentTabs)
            {
                DisableComputerAndMoveToDisabledOuIfNeeded(item.DeviceName, checkFirst: true);
            }
            movedNames.Add(item.DeviceName);
        }
        SaveAndRefresh();
        Log($"Moved {movedNames.Count} item(s) from {fromStatus} to {toLabel}: {string.Join(", ", movedNames)}.");
    }

    /// <summary>Edit-then-move for a single item promoted to Device Inventory from one of
    /// DeviceReturnToServiceSources. Opens the same Edit Item dialog EditSelectedItem uses,
    /// pre-filled with the record's current values, so the admin fills in the new user's info as
    /// part of the same action; clicking OK applies the edited fields, the status move, AND the AD
    /// re-enable/OU-relocate together as one action - the OK click itself serves as the move's
    /// confirmation, no separate Yes/No prompt needed. <b>2026-09-23 fix</b>: the AD re-enable/OU
    /// move used to run BEFORE the dialog was even shown, so it happened regardless of whether the
    /// admin went on to click OK or Cancel - Maintainer: "nothing should happen until the OK button
    /// is clicked and if anything was queued to happen once the CANCEL button is clicked, all
    /// changes are null and void." Both AD calls now happen only after a real OK - cancelling the
    /// dialog now truly leaves everything (local AND AD) exactly where it was, no exceptions.</summary>
    private void MoveSingleItemToCurrentWithEditPrompt(string fromStatus, int itemId)
    {
        using var ticketScope = TicketRequirement.Begin();
        var item = TryAcquireEditLock(itemId, "moved");
        if (item is null)
        {
            return;
        }
        var deviceName = item.DeviceName;
        Log($"Opened '{deviceName}' for editing (moving from {fromStatus} to Device Inventory).");
        var saved = false;
        try
        {
            var currentValues = InventorySchema.FieldDefs.ToDictionary(f => f.Key, f => item[f.Key]);
            using var dialog = new ItemEditDialog($"Move '{item.DeviceName}' to Device Inventory", currentValues, _store.Items, _adService, readLaps: device => new LapsPasswordService(_adService,_audit,_suUsername).ReadAsync(device));
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Result is not null)
            {
                foreach (var (key, value) in dialog.Result)
                {
                    item[key] = value;
                }
                item.Status = "Current";
                ClearAutoFlagsOnMove(item, fromStatus, "Current");
                ReenableComputerInAdIfNeeded(item.DeviceName);
                if (fromStatus == "DisabledDevices")
                {
                    MoveComputerOutOfDisabledOuIfNeeded(item.DeviceName);
                }
                saved = true;
            }
            else
            {
                Log($"Closed '{deviceName}' - move cancelled, item stays in {fromStatus}.");
            }
        }
        finally
        {
            RecordEditLock.ReleaseCurrent(_store.Items, item, _suUsername);
            SaveAndRefresh();
            if (saved)
            {
                Log($"Moved '{deviceName}' from {fromStatus} to Device Inventory - {_store.LastSaveFieldChanges.Count} field(s) changed.");
            }
        }
    }

    /// <summary>Queries AD directly for the computer's real enabled state - never trusts the
    /// possibly-stale local ADComputerDisabled flag, which only reflects whatever the last AD Sync
    /// pass happened to see - and enables it if AD currently shows it disabled. Best-effort: a
    /// computer not found in AD, or any AD failure, is logged and otherwise ignored rather than
    /// blocking the move that triggered this check.</summary>
    private void ReenableComputerInAdIfNeeded(string deviceName)
    {
        deviceName = deviceName.Trim();
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return;
        }
        try
        {
            var computer = _adService.GetComputer(deviceName);
            if (computer is null || computer.Enabled)
            {
                return;
            }
            _adService.SetComputerEnabled(deviceName, true);
            Log($"'{deviceName}' was disabled in Active Directory - automatically re-enabled it as part of returning this device to service.", AppLogLevel.Info);
        }
        catch (Exception ex)
        {
            Log($"Could not check/enable '{deviceName}' in Active Directory: {ex.Message}", AppLogLevel.Warning);
        }
    }

    /// <summary>Moves the AD computer object out of Disabled Computers and into the Laptop OU
    /// when a device is promoted from Disabled Devices back to Device Inventory - Maintainer,
    /// 2026-09-16. Only moves it if AD actually shows it sitting in Disabled Computers right now
    /// (checked by DN suffix, same pattern AdUserMatchCheckService already uses to classify a row
    /// onto the Disabled Devices tab in the first place) - a device already elsewhere (e.g. never
    /// actually relocated when it was disabled) is left alone rather than force-moved. Best-effort
    /// and non-blocking, same treatment as every other automatic AD sync in this class.</summary>
    private void MoveComputerOutOfDisabledOuIfNeeded(string deviceName)
    {
        deviceName = deviceName.Trim();
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return;
        }
        try
        {
            var computer = _adService.GetComputer(deviceName);
            if (computer is null)
            {
                return;
            }
            var disabledOuSuffix = ("," + DisabledComputersOuDn).ToLowerInvariant();
            if (!computer.DistinguishedName.ToLowerInvariant().EndsWith(disabledOuSuffix))
            {
                return;
            }
            _adService.MoveComputer(deviceName, LaptopOuDn);
            Log($"'{deviceName}' was in the Disabled Computers OU - moved it to the Laptop OU as part of returning this device to service.", AppLogLevel.Info);
        }
        catch (Exception ex)
        {
            Log($"Could not move '{deviceName}' out of Disabled Computers in Active Directory: {ex.Message}", AppLogLevel.Warning);
        }
    }

    /// <summary>Moves the AD computer object into the Disabled Computers OU as part of offboarding
    /// - the mirror of <see cref="MoveComputerOutOfDisabledOuIfNeeded"/>, which moves a computer
    /// back out when it returns to service - Maintainer, 2026-09-16. Deliberately NOT its own
    /// try/catch: it runs inside OnOffboardingToolClosed's own try/catch alongside
    /// SetComputerEnabled/SetComputerDescription, so a failure here surfaces through that single
    /// "computer object could NOT be updated in AD" warning instead of a separate silent-log
    /// best-effort path - unlike the return-to-service helpers, this step is part of the one
    /// offboarding action the operator just confirmed, not an incidental side-effect of an
    /// unrelated move.</summary>
    private void MoveComputerIntoDisabledOuIfNeeded(string deviceName, IAdService? adService = null)
    {
        deviceName = deviceName.Trim();
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return;
        }
        var ad = adService ?? _adService;
        var computer = ad.GetComputer(deviceName);
        if (computer is null)
        {
            return;
        }
        var disabledOuSuffix = ("," + DisabledComputersOuDn).ToLowerInvariant();
        if (computer.DistinguishedName.ToLowerInvariant().EndsWith(disabledOuSuffix))
        {
            return;
        }
        ad.MoveComputer(deviceName, DisabledComputersOuDn);
        Log($"'{deviceName}' moved into the Disabled Computers OU.", AppLogLevel.Info);
    }

    /// <summary>The generic "Move to" action's disable-on-exit-from-active-service rule (Maintainer,
    /// 2026-09-17). Re-enabling a computer only ever happens when a device moves TO Current
    /// Inventory (see ReenableComputerInAdIfNeeded) - every other tab-to-tab move must instead push
    /// the computer toward a disabled state, at one of two strengths the caller selects via
    /// checkFirst:
    ///  - checkFirst: true - lazy. Only acts if AD actually shows the computer enabled right now;
    ///    an already-disabled computer is left completely alone (no redundant AD write, no forced
    ///    re-move if it happens to already be sitting somewhere else). Used for a move where
    ///    NEITHER end is Device Inventory (e.g. IT Stock -&gt; Unknown).
    ///  - checkFirst: false - unconditional, no "already disabled" shortcut. Used specifically when
    ///    a device is leaving Device Inventory (to ANY other tab) - it must always end up disabled
    ///    and in the Disabled Computers OU, mirroring the same unconditional behavior Offboard User
    ///    already applies (see OnOffboardingToolClosed/MoveComputerIntoDisabledOuIfNeeded above).
    /// Best-effort and non-blocking, own try/catch, same treatment as every other automatic AD sync
    /// in this class - a computer not found in AD, or any AD failure, is logged and otherwise
    /// ignored rather than blocking the inventory move that triggered this check.</summary>
    private void DisableComputerAndMoveToDisabledOuIfNeeded(string deviceName, bool checkFirst)
    {
        deviceName = deviceName.Trim();
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return;
        }
        try
        {
            var computer = _adService.GetComputer(deviceName);
            if (computer is null)
            {
                return;
            }
            if (checkFirst && !computer.Enabled)
            {
                return;
            }
            _adService.SetComputerEnabled(deviceName, false);
            var disabledOuSuffix = ("," + DisabledComputersOuDn).ToLowerInvariant();
            if (!computer.DistinguishedName.ToLowerInvariant().EndsWith(disabledOuSuffix))
            {
                _adService.MoveComputer(deviceName, DisabledComputersOuDn);
            }
            Log($"'{deviceName}' disabled in Active Directory and moved into the Disabled Computers OU.", AppLogLevel.Info);
        }
        catch (Exception ex)
        {
            Log($"Could not disable/relocate '{deviceName}' in Active Directory: {ex.Message}", AppLogLevel.Warning);
        }
    }

    private static void ClearAutoFlagsOnMove(InventoryItem item, string fromStatus, string toStatus)
    {
        if (fromStatus == "DisabledDevices" && toStatus != "DisabledDevices")
        {
            item.ADComputerDisabled = "";
        }
    }

    private void SetIgnoreHighlight(string statusKey, bool ignore)
    {
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        foreach (var item in items)
        {
            item.IgnoreHighlight = ignore ? "Yes" : "";
        }
        SaveAndRefresh();
        var names = string.Join(", ", items.Select(i => i.DeviceName));
        Log(ignore
            ? $"Ignore Highlight Color turned ON for {items.Count} item(s): {names}."
            : $"Ignore Highlight Color turned OFF for {items.Count} item(s): {names}.");
    }

    private void InvokeToggleHighlight(string statusKey)
    {
        if(!OwnerToolsVisible)return;
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var currentlyIgnored = items[0].IgnoreHighlight == "Yes";
        SetIgnoreHighlight(statusKey, !currentlyIgnored);
    }

    private void SetIgnoreAdSync(string statusKey, bool exclude)
    {
        if (!RequireInventoryAction(RestrictedInventoryAction.AdSyncExclusion)) return;
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        foreach (var item in items)
        {
            item.IgnoreAdSync = exclude ? "Yes" : "";
        }
        SaveAndRefresh();
        var names = string.Join(", ", items.Select(i => i.DeviceName));
        Log(exclude
            ? $"Excluded {items.Count} item(s) from AD Sync: {names}."
            : $"Re-included {items.Count} item(s) in AD Sync: {names}.");
    }

    private void InvokeToggleAdSync(string statusKey)
    {
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var currentlyExcluded = items[0].IgnoreAdSync == "Yes";
        SetIgnoreAdSync(statusKey, !currentlyExcluded);
    }

    /// <summary>Maintainer, 2026-09-24: "give me a special command where I can mark the item as a
    /// server so it's ignored" - a one-click convenience that both files the record under the new
    /// Servers tab and excludes it from AD Sync (the existing IgnoreAdSync flag, same one "Exclude
    /// from AD Sync" toggles), since a server isn't meant to be classified the same way as a
    /// person's device. Deliberately one-directional, unlike the Highlight/AD-Sync toggles above -
    /// there's no reliable "previous tab" to restore a record to, same as every other Move to
    /// action in this app; reverse it manually via Move to (a different tab) plus Include in AD
    /// Sync if needed.</summary>
    private void MarkSelectedAsServer(string statusKey)
    {
        if (!RequireInventoryAction(RestrictedInventoryAction.MarkServer)) return;
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var ticketScope = TicketRequirement.Begin();
        foreach (var item in items)
        {
            item.Status = "Servers";
            item.IgnoreAdSync = "Yes";
        }
        SaveAndRefresh();
        var names = string.Join(", ", items.Select(i => i.DeviceName));
        Log($"Marked {items.Count} item(s) as Server (moved to Servers, excluded from AD Sync): {names}.");
    }

    /// <summary>Direct manual AD enable/disable for the selected device(s) (Maintainer, 2026-09-18)
    /// - just flips userAccountControl, nothing else (no OU move, no inventory status/tab change,
    /// unlike the tab-driven auto-enable/disable flows elsewhere in this class). For ad-hoc
    /// troubleshooting - e.g. AD shows a computer disabled for a reason that's already been
    /// resolved, or an admin wants to disable one without moving/offboarding it.</summary>
    private void SetComputerEnabledForSelected(string statusKey, bool enable)
    {
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        SetComputerEnabledFor(items, enable);
    }

    private void SetComputerEnabledFor(IReadOnlyList<InventoryItem> items, bool enable)
    {
        using var ticketScope = TicketRequirement.Begin();
        var succeeded = new List<string>();
        var failed = new List<string>();
        foreach (var item in items)
        {
            var deviceName = item.DeviceName.Trim();
            if (string.IsNullOrWhiteSpace(deviceName))
            {
                continue;
            }
            try
            {
                _adService.SetComputerEnabled(deviceName, enable);
                item.ADComputerDisabled = enable ? "" : "Computer object disabled in AD";
                succeeded.Add(deviceName);
            }
            catch (Exception ex)
            {
                failed.Add($"{deviceName}: {ex.Message}");
            }
        }
        SaveAndRefresh();
        if (succeeded.Count > 0)
        {
            ReportTicketAction(enable?"AD computer enable":"AD computer disable",string.Join(", ",succeeded),$"AD accepted {(enable?"enable":"disable")} requests for: {string.Join(", ",succeeded)}. This action did not separately verify physical equipment receipt. Failed requests in this batch: {failed.Count}.");
            Log(enable
                ? $"Enabled {succeeded.Count} computer object(s) in AD: {string.Join(", ", succeeded)}."
                : $"Disabled {succeeded.Count} computer object(s) in AD: {string.Join(", ", succeeded)}.");
        }
        if (failed.Count > 0)
        {
            Log($"Could not {(enable ? "enable" : "disable")} {failed.Count} computer object(s) in AD: {string.Join("; ", failed)}", AppLogLevel.Error);
            MessageBox.Show(this, $"Could not {(enable ? "enable" : "disable")} the following in Active Directory:\r\n\r\n{string.Join("\r\n", failed)}", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void InvokeToggleComputerEnabled(string statusKey)
    {
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var currentlyDisabled = !string.IsNullOrWhiteSpace(items[0].ADComputerDisabled);
        if (currentlyDisabled)
        {
            SetComputerEnabledForSelected(statusKey, enable: true);
            return;
        }
        DisableDevices(statusKey, items);
    }

    /// <summary>When a computer is retired, moves it into the ESET "Retired Devices" group (see
    /// <see cref="EsetConnectClient"/> for why that's a move and not a delete). Best-effort and
    /// never blocks the retirement: returns null when there's nothing to do (no real computer, or
    /// ESET isn't set up on this PC - logged once per call), otherwise the result, which is also
    /// written to the Activity Log (a Warning when it didn't work, so a failure is never silent).</summary>
    private EsetMoveResult? MoveRetiredComputerInEset(string deviceName)
    {
        deviceName = deviceName.Trim();
        if (InventorySchema.IsNoDevice(deviceName))
        {
            return null;
        }
        if (!_esetSettings.IsConfigured())
        {
            Log($"ESET: not set up on this PC (File → ESET Connection...), so '{deviceName}' was not moved in ESET.");
            return null;
        }

        var settings = _esetSettings.Load();
        var client = new EsetConnectClient(_esetHttp, settings.Region, settings.Username, _esetSettings.LoadPassword()!, settings.RetiredGroupName);
        EsetMoveResult result;
        var previous = Cursor;
        Cursor = Cursors.WaitCursor;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            result = Task.Run(() => client.MoveToRetiredGroupAsync(deviceName, cts.Token)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            result = new EsetMoveResult(EsetMoveOutcome.Failed, $"Unexpected error talking to ESET: {ex.Message}");
        }
        finally
        {
            Cursor = previous;
        }
        Log($"ESET: {result.Message}", result.IsSuccess || result.Outcome == EsetMoveOutcome.DeviceNotFound ? AppLogLevel.Info : AppLogLevel.Warning);
        return result;
    }

    private void ClearAssignmentForSelected(string statusKey)
    {

        if (!RequireInventoryAction(RestrictedInventoryAction.ClearAssignment)) return;
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more items first.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ClearAssignmentFor(items);
    }

    /// <summary>Signed-in operator unassignment. Keeps former people in All Staff and preserves each device's
    /// status and hardware. Uses record locks and the normal per-field history/AD Notes pipeline;
    /// no enable/disable, OU move or offboarding path is invoked.</summary>
    private void ClearAssignmentFor(IReadOnlyList<InventoryItem> items)
    {

        if (RefuseActiveLoaner(items)) return;
        if (!RequireInventoryAction(RestrictedInventoryAction.ClearAssignment)) return;
        const string title = "Clear Assignment";
        var ids = items.Select(i => i.Id).Distinct().ToHashSet();
        _store.Load();
        var targets = _store.Items.Where(i => ids.Contains(i.Id) && !InventorySchema.IsNoDevice(i.DeviceName)
            && (UserNoDevice.HasAssignmentData(i) || !string.IsNullOrEmpty(i.ADFlagReason))).ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Nothing to clear - the selected device(s) have no user, phone or description assigned.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Preserve existing no-device person rows too: the split may fill their phone/staff details.
        var relatedPeople = _store.Items.Where(p => InventorySchema.IsNoDevice(p.DeviceName) && targets.Any(d =>
            !string.IsNullOrWhiteSpace(d.Username) && !string.IsNullOrWhiteSpace(p.Username)
                ? string.Equals(p.Username.Trim(), d.Username.Trim(), StringComparison.OrdinalIgnoreCase)
                : !string.IsNullOrWhiteSpace(d.LastName) && string.Equals(p.LastName.Trim(), d.LastName.Trim(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.FirstName.Trim(), d.FirstName.Trim(), StringComparison.OrdinalIgnoreCase))).ToList();
        var lockIds = targets.Concat(relatedPeople).Select(i => i.Id).Distinct().ToHashSet();
        var locked = _store.Items.FirstOrDefault(i => lockIds.Contains(i.Id) && RecordEditLock.IsLockedByOther(i, _suUsername, DateTime.UtcNow));
        if (locked is not null)
        {
            MessageBox.Show(this, $"'{locked.DeviceName}' is being edited by {locked.EditLockedBy}. Try again after they finish.", "Record Locked", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var lines = targets.Take(6).Select(i =>
        {
            var who = PersonDisplay(i);
            return who.Length == 0 ? $" - {i.DeviceName}" : $" - {i.DeviceName} ({who})";
        }).ToList();
        if (targets.Count > 6)
        {
            lines.Add($" - ...and {targets.Count - 6} more");
        }
        using var ticketScope = TicketRequirement.Begin();
        foreach (var row in _store.Items.Where(i => lockIds.Contains(i.Id))) RecordEditLock.Acquire(row, _suUsername, DateTime.UtcNow);
        try
        {
            if (_store.Save() != InventorySaveResult.Success) throw new IOException("Could not reserve the records for clearing. Try again in a moment.");
            targets = _store.Items.Where(i => targets.Any(t => t.Id == i.Id)).ToList();
            var confirmedAssignments = targets.Select(i => i.Clone()).ToList();
            var answer = MessageBox.Show(this,
                $"Clear the assignment on {targets.Count} device(s)?\r\n\r\n{string.Join("\r\n", lines)}\r\n\r\n" +
                "The assigned name, username, staff type, cellphone and assignee description will be cleared from the device. " +
                "The former person's details are kept in All Staff. Shared-use labels do not create a person record.\r\n\r\n" +
                "The device stays in its current tab with its hardware details and AD enabled state unchanged. Descriptions beginning with \"Disabled per\" are kept.",
                title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
            {
                Log("Clear assignment cancelled before changing any assignment.");
                return;
            }

            // Confirmation can run the background refresh timer, replacing every row object.
            // Re-read and validate the reserved assignment before making any changes.
            _store.Load();
            targets = AssignmentClearSelection.Resolve(_store.Items, confirmedAssignments, _suUsername, DateTime.UtcNow);
            var cleared = new List<string>();
            foreach (var item in targets)
                _audit.Record(SecurityEventType.DeviceAssignmentClearRequested, SecuritySeverity.Warning, _suUsername, item.DeviceName,
                    $"Confirmed assignment clear for inventory record {item.Id}; previous username '{item.Username}'. Device status '{item.Status}' is preserved.");
            foreach (var item in targets.ToList())
            {
                var who = PersonDisplay(item);
                var label = who.Length == 0 ? item.DeviceName : $"{item.DeviceName} ({who})";
                var done = DeviceAssignment.Clear(_suUsername, _store.Items, item);
                if (done)
                {
                    cleared.Add(label);
                }
            }
            if (_store.Save() != InventorySaveResult.Success)
            {
                _store.Load();
                throw new IOException("The assignment changes were not saved because the shared inventory was busy. Try again.");
            }
            AssignmentClearSelection.VerifySaved(_store.Items, targets);
            RecordFieldChangeAudits(_store.LastSaveFieldChanges,false);
            foreach (var item in targets)
                _audit.Record(SecurityEventType.DeviceAssignmentCleared, SecuritySeverity.Info, _suUsername, item.DeviceName,
                    $"Cleared assignment on inventory record {item.Id}. Device status '{item.Status}' preserved; former person retained in All Staff.");
            Log($"Cleared assignments on {cleared.Count} device(s): {string.Join(", ", cleared)}. Device status and AD enabled state were preserved.");
        }
        catch (Exception ex)
        {
            _store.Load();
            _audit.Record(SecurityEventType.DeviceAssignmentClearFailed, SecuritySeverity.Warning, _suUsername, string.Join(", ", targets.Select(i => i.DeviceName)),
                "Clear assignment failed or confirmation was incomplete: " + ex.Message);
            Log("Clear assignment failed or was not fully confirmed: " + ex.Message, AppLogLevel.Error);
            MessageBox.Show(this, ex.Message + "\r\nCheck the record and change history before retrying.", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            foreach (var row in _store.Items.Where(i => lockIds.Contains(i.Id))) RecordEditLock.ReleaseCurrent(_store.Items, row, _suUsername);
            SaveAndRefresh();
        }
    }

    /// <summary>True when the row's person has an ENABLED AD account (username match). Uses the All Staff tab's
    /// AD list when it's loaded, else asks AD directly as the SU account. Anything unknown counts as not employed.</summary>
    private bool IsStillEmployed(InventoryItem item)
    {
        var username = item.Username.Trim();
        if (username.Length == 0)
        {
            return false;
        }
        if (_adPeople is not null)
        {
            return _adPeople.Any(p => p.Enabled && string.Equals(p.SamAccountName, username, StringComparison.OrdinalIgnoreCase));
        }
        try { return _adService.GetUser(username)?.Enabled == true; }
        catch { return false; }
    }

    private static string PersonDisplay(InventoryItem item)
    {
        var name = $"{item.FirstName.Trim()} {item.LastName.Trim()}".Trim();
        var username = item.Username.Trim();
        if (name.Length == 0)
        {
            return username;
        }
        return username.Length == 0 ? name : $"{name} ({username})";
    }

    /// <summary>Disable Device. A device with nobody attached is just disabled, as before. A device
    /// with a person attached asks what should happen to the PERSON (Maintainer, 2026-10-14: disabling a
    /// device should disable the device, not the user): get a new device now (Transfer User) or be
    /// left alone with No Device. The person's AD account is never touched either way. Cancel aborts the
    /// rest of the command; nothing not yet applied is disabled.</summary>
    private void DisableDevices(string statusKey, IReadOnlyList<InventoryItem> items)
    {
        using var ticketScope = TicketRequirement.Begin();
        var withNoUser = new List<InventoryItem>();
        var anyComputer = false;
        foreach (var item in items)
        {
            var deviceName = item.DeviceName.Trim();
            if (InventorySchema.IsNoDevice(deviceName))
            {
                continue;   // a "no device" row has no computer to disable
            }
            anyComputer = true;
            if (!UserNoDevice.HasAssignedUser(item))
            {
                withNoUser.Add(item);
                continue;
            }

            using var dialog = new DisableDeviceDialog(deviceName, PersonDisplay(item), allowTransfer: items.Count == 1);
            dialog.ShowDialog(this);
            if (dialog.Choice == DisableDeviceChoice.Cancel)
            {
                Log($"Disable Device cancelled for '{deviceName}' - nothing changed.");
                return;
            }
            if (dialog.Choice == DisableDeviceChoice.LeaveAlone)
            {
                DisableDeviceAndLeaveUserWithNoDevice(item);
                continue;
            }

            // Transfer: disable the computer first (that's what was asked for), then hand over to the
            // normal Transfer User flow with this row still selected.
            var itemId = item.Id;
            var person = PersonDisplay(item);
            SetComputerEnabledFor([item], enable: false);
            InvokeTransferUser(statusKey);
            var after = _store.Items.FirstOrDefault(i => i.Id == itemId);
            if (after is not null && UserNoDevice.HasAssignedUser(after))
            {
                MessageBox.Show(this,
                    $"'{deviceName}' is disabled, but {person} is still attached to it (the transfer wasn't completed).\r\n\r\nUse Transfer User to give them a new device, or Disable Device again to leave them with No Device.",
                    "Disable Device", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        if (withNoUser.Count > 0)
        {
            SetComputerEnabledFor(withNoUser, enable: false);
        }
        else if (!anyComputer)
        {
            MessageBox.Show(this, "The selected row(s) have no computer to disable (Device Name is blank or \"No PC\").", "Disable Device", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    /// <summary>The "leave the user alone" outcome: disable the computer (and park it in the Disabled
    /// Computers OU, tab Disabled Devices - the same treatment as any device leaving active service),
    /// and split the person off into a "No PC" row in Device Inventory so they still exist in the
    /// inventory (<see cref="UserNoDevice"/>). Nothing about the person's AD account changes. If AD can't
    /// disable the computer, nothing is changed at all - the person stays attached.</summary>
    private void DisableDeviceAndLeaveUserWithNoDevice(InventoryItem item)
    {
        var deviceName = item.DeviceName.Trim();
        var person = PersonDisplay(item);
        try
        {
            _adService.SetComputerEnabled(deviceName, false);
        }
        catch (Exception ex)
        {
            Log($"Could not disable '{deviceName}' in AD: {ex.Message} - '{person}' was left attached, nothing changed.", AppLogLevel.Error);
            MessageBox.Show(this, $"Could not disable '{deviceName}' in Active Directory:\r\n\r\n{ex.Message}\r\n\r\nNothing was changed - {person} is still attached to it.", "Active Directory Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try { MoveComputerIntoDisabledOuIfNeeded(deviceName); }
        catch (Exception ex) { Log($"'{deviceName}' is disabled but could not be moved to the Disabled Computers OU: {ex.Message}", AppLogLevel.Warning); }
        try { _adService.SetComputerDescription(deviceName, null); }
        catch (Exception ex) { Log($"Could not clear the AD Description on '{deviceName}': {ex.Message}", AppLogLevel.Warning); }

        item.ADComputerDisabled = "Computer object disabled in AD";
        item.Status = "DisabledDevices";
        var result = UserNoDevice.MoveUserToNoDevice(_store.Items, item);
        SaveAndRefresh();
        Log($"Disabled '{deviceName}' and left {person} with No Device ({(result.Created ? "new" : "existing")} \"No PC\" record on the All Staff tab); the user's AD account was not touched.", AppLogLevel.Warning);
        var eset = MoveRetiredComputerInEset(deviceName);
        var esetLine = eset is null ? "" : $"\r\n\r\nESET: {eset.Message}" + (eset.IsSuccess || eset.Outcome == EsetMoveOutcome.DeviceNotFound ? "" : "\r\nMove it in the ESET console yourself.");
        MessageBox.Show(this,
            $"'{deviceName}' is disabled and now on the Disabled Devices tab.\r\n\r\n{person} now has No Device - a \"No PC\" record on the All Staff tab. Their AD account was not changed.{esetLine}",
            "Disable Device", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Port of Toggle-DeviceGroup: purely in-memory expand/collapse state, reset on
    /// relaunch, never saved to inventory.json.</summary>
    private void ToggleDeviceGroup(string deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey))
        {
            return;
        }
        if (!_expandedGroups.Remove(deviceKey))
        {
            _expandedGroups.Add(deviceKey);
        }
        RefreshAllTabs();
    }

    /// <summary>Port of Invoke-AdCheckForSelected: a scoped, on-demand classification of just the
    /// selected device(s) using the same priority rules as the full AD Sync pass, without pulling
    /// every AD user/computer to check the whole inventory.</summary>
    private void InvokeAdCheckForSelected(string statusKey)
    {
        if (!RequireInventoryAction(RestrictedInventoryAction.CheckAd)) return;
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more devices to check.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var reconciliation = TicketRequirement.BeginAdReconciliation();
        var checkedCount = 0;
        var movedCount = 0;
        var errorCount = 0;

        foreach (var item in items)
        {
            var deviceName = item.DeviceName.Trim();
            var username = item.Username.Trim();
            var lastName = item.LastName.Trim();
            var firstName = item.FirstName.Trim();

            try
            {
                AdUserInfo? adUser = null;
                var userChecked = false;
                if (!item.IsSharedGeneric && !string.IsNullOrWhiteSpace(username))
                {
                    userChecked = true;
                    adUser = _adService.GetUser(username);
                }
                else if (!item.IsSharedGeneric && !string.IsNullOrWhiteSpace(lastName))
                {
                    userChecked = true;
                    var candidates = _adService.SearchUsersByExactSurname(lastName);
                    var resolved = AdUserNameResolver.Resolve(candidates, firstName);
                    if (resolved.Outcome == NameMatchOutcome.SingleMatch)
                    {
                        adUser = _adService.GetUser(resolved.Match!.SamAccountName);
                    }
                    else if (resolved.Outcome == NameMatchOutcome.Ambiguous)
                    {
                        using var picker = new AdUserPickerDialog(resolved.Candidates, deviceName);
                        if (picker.ShowDialog(this) == DialogResult.OK && picker.Result is { } picked)
                        {
                            adUser = _adService.GetUser(picked.SamAccountName);
                        }
                    }
                }

                if (userChecked)
                {
                    if (adUser is not null)
                    {
                        item.FirstName = adUser.GivenName;
                        item.LastName = adUser.Surname;
                        item.ADFlagReason = adUser.Enabled ? "" : "AD account disabled";
                    }
                    else
                    {
                        item.ADFlagReason = "No matching AD user found";
                    }
                }
                else
                {
                    item.ADFlagReason = "";
                }

                var noDevice = InventorySchema.IsNoDevice(deviceName);
                var adComputer = noDevice ? null : _adService.GetComputer(deviceName);
                var computerExists = noDevice || adComputer is not null;
                item.ADComputerNotFound = computerExists ? "" : "No matching AD computer object found";

                var disabledOuSuffix = ("," + DisabledComputersOuDn).ToLowerInvariant();
                var computerDisabled = adComputer is not null &&
                    (!adComputer.Enabled || adComputer.DistinguishedName.ToLowerInvariant().EndsWith(disabledOuSuffix, StringComparison.Ordinal));

                if (computerDisabled)
                {
                    item.ADComputerDisabled = "Computer object disabled in AD";
                    if (item.Status != "DisabledDevices")
                    {
                        item.Status = "DisabledDevices";
                        movedCount++;
                    }
                }
                else
                {
                    item.ADComputerDisabled = "";
                }

                var userSummary = !userChecked ? "n/a" : adUser is not null ? "matched" : "not found";
                var compSummary = computerExists ? "found" : "not found";
                Log($"Check AD - '{deviceName}': user {userSummary}, computer {compSummary}, now in '{item.Status}'.");
                checkedCount++;
            }
            catch (Exception ex)
            {
                Log($"Check AD - '{deviceName}': AD lookup failed: {ex.Message}", AppLogLevel.Error);
                errorCount++;
            }
        }

        SaveAndRefresh();
        MessageBox.Show(this,
            $"Checked {checkedCount} device(s) against AD.\r\n{movedCount} moved to a different tab based on the result, {errorCount} errored.\r\n\r\nSee the Activity Log for details.",
            "Check AD Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Port of Invoke-MatchUserToAd: for each selected device, anchors (or refreshes) its
    /// Username by resolving against AD - already-anchored rows just refresh First/Last Name,
    /// unanchored rows search by exact Last Name with the same ambiguity handling as Check AD.</summary>
    private void InvokeMatchUserToAd(string statusKey)
    {
        var items = GetSelectedItems(statusKey);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Select one or more devices to match.", "No Selection", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var ticketScope = TicketRequirement.Begin();
        var matchedCount = 0;
        var ambiguousCount = 0;
        var notFoundCount = 0;
        var errorCount = 0;

        foreach (var item in items)
        {
            var deviceName = item.DeviceName.Trim();
            var lastName = item.LastName.Trim();
            var firstName = item.FirstName.Trim();
            AdUserInfo? adUser = null;
            if (item.IsSharedGeneric)
            {
                Log($"Match User - '{deviceName}': skipped (shared / generic device).");
                continue;
            }

            // Always re-search AD by Last Name, even when this device already has a Username -
            // Maintainer, 2026-09-16: an already-linked device used to just silently re-confirm its
            // existing username (a direct GetUser call, no search at all), which meant Match User
            // did nothing visible for the single most common case people click it for: "did this
            // person's AD account change?" A genuinely correct match to the SAME account it already
            // had is still a real match (matchedCount++, logged) - it simply won't produce a save
            // diff or audit entry if nothing about the linked account's Name actually changed,
            // since InventoryStore only records/mirrors a field that's genuinely different.
            try
            {
                if (string.IsNullOrWhiteSpace(lastName))
                {
                    Log($"Match User - '{deviceName}': no Last Name on record to search AD by.", AppLogLevel.Warning);
                    notFoundCount++;
                    continue;
                }
                var candidates = _adService.SearchUsersByExactSurname(lastName);
                if (candidates.Count == 0)
                {
                    Log($"Match User - '{deviceName}': no AD user found with Last Name '{lastName}'.", AppLogLevel.Warning);
                    notFoundCount++;
                    continue;
                }
                var resolved = AdUserNameResolver.Resolve(candidates, firstName);
                if (resolved.Outcome == NameMatchOutcome.SingleMatch)
                {
                    adUser = _adService.GetUser(resolved.Match!.SamAccountName);
                }
                else
                {
                    using var picker = new AdUserPickerDialog(resolved.Candidates, deviceName);
                    if (picker.ShowDialog(this) == DialogResult.OK && picker.Result is { } picked)
                    {
                        adUser = _adService.GetUser(picked.SamAccountName);
                    }
                    if (adUser is null)
                    {
                        Log($"Match User - '{deviceName}': {candidates.Count} AD users named '{lastName}' found, none selected.", AppLogLevel.Warning);
                        ambiguousCount++;
                        continue;
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Match User - '{deviceName}': AD lookup failed: {ex.Message}", AppLogLevel.Error);
                errorCount++;
                continue;
            }

            if (adUser is null)
            {
                notFoundCount++;
                continue;
            }

            item.Username = adUser.SamAccountName;
            item.FirstName = adUser.GivenName;
            item.LastName = adUser.Surname;
            Log($"Match User - '{deviceName}': matched to {adUser.GivenName} {adUser.Surname} ({adUser.SamAccountName}).");
            matchedCount++;
        }

        SaveAndRefresh();
        MessageBox.Show(this,
            $"Matched {matchedCount} device(s) to AD.\r\n{ambiguousCount} needed manual selection and were skipped, {notFoundCount} had no AD match, {errorCount} errored.\r\n\r\nSee the Activity Log for details.",
            "Match User Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void Log(string message, AppLogLevel level = AppLogLevel.Info)
    {
        _appLog.Write(message, level, _suUsername);
        _logListBox.Items.Add(AppLogFormatter.FormatDisplayLine(DateTime.Now, level, message, _suUsername));
        _logListBox.SelectedIndex = _logListBox.Items.Count - 1;
        _logListBox.ClearSelected();
    }

    private string CurrentAppLogFilePath => Path.Combine(_appLog.LogDirectory, $"InventoryManager_{DateTime.Now:yyyy-MM-dd}.log");

    private void InitializeAppLogTailBaseline()
    {
        _appLogTailDate = DateTime.Now.Date;
        try
        {
            _appLogTailLength = File.Exists(CurrentAppLogFilePath) ? new FileInfo(CurrentAppLogFilePath).Length : 0;
        }
        catch
        {
            _appLogTailLength = 0;
        }
    }

    private bool _readingAppLog;

    private async Task TailSharedActivityLogAsync()
    {
        if (_readingAppLog) return;
        _readingAppLog = true;
        var today = DateTime.Now.Date;
        var offset = today == _appLogTailDate ? _appLogTailLength : 0;
        var path = CurrentAppLogFilePath;
        try
        {
            var (nextOffset, lines) = await Task.Run(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var position = stream.Length < offset ? 0 : offset;
                stream.Seek(position, SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                var text = reader.ReadToEnd();
                return (stream.Position, text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => AppLogFormatter.TryParseFileLine(line, out var ts, out var level, out var who, out var message)
                        && !string.Equals(who, _suUsername, StringComparison.OrdinalIgnoreCase)
                        ? AppLogFormatter.FormatDisplayLine(ts, level, message, who) : null)
                    .OfType<string>().ToArray());
            });
            if (IsDisposed) return;
            _appLogTailDate = today;
            _appLogTailLength = nextOffset;
            if (lines.Length == 0) return;
            _logListBox.Items.AddRange(lines);
            _logListBox.SelectedIndex = _logListBox.Items.Count - 1;
            _logListBox.ClearSelected();
        }
        catch (IOException)
        {
            // Catch up on the next poll if the shared log is temporarily unavailable.
        }
        catch (UnauthorizedAccessException)
        {
            // The log can be unavailable while the share reconnects.
        }
        finally { _readingAppLog = false; }
    }

    private Panel BuildLogPanel()
    {
        var logPanel = new Panel { Dock = DockStyle.Right, Width = LogExpandedWidth };

        var btnClearLog = new Button { Text = "Clear Log", Dock = DockStyle.Bottom, Height = 28 };
        btnClearLog.Click += (_, _) => _logListBox.Items.Clear();

        var btnOpenLogFolder = new Button { Text = "Open Logs Folder", Dock = DockStyle.Bottom, Height = 28 };
        btnOpenLogFolder.Click += (_, _) => OpenLogsFolder();

        var logHeaderPanel = new Panel { Dock = DockStyle.Top, Height = 26 };
        var lblLogHeader = new Label
        {
            Text = "Activity Log",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(6, 0, 0, 0),
            Font = new Font(Font, FontStyle.Bold),
        };
        var btnToggleLog = new Button { Text = "▶", Dock = DockStyle.Right, Width = 26, FlatStyle = FlatStyle.Flat };
        // Inner Fill (label) added before the inner Right (button) - same docking-order rule as
        // everywhere else in this form.
        logHeaderPanel.Controls.Add(lblLogHeader);
        logHeaderPanel.Controls.Add(btnToggleLog);

        // Inner Fill (the list) before the inner Bottom buttons, before the inner Top header -
        // same rule, applied one level down.
        logPanel.Controls.Add(_logListBox);
        logPanel.Controls.Add(btnClearLog);
        logPanel.Controls.Add(btnOpenLogFolder);
        logPanel.Controls.Add(logHeaderPanel);

        btnToggleLog.Click += (_, _) =>
        {
            _logCollapsed = !_logCollapsed;
            logPanel.Width = _logCollapsed ? 26 : LogExpandedWidth;
            lblLogHeader.Visible = !_logCollapsed;
            _logListBox.Visible = !_logCollapsed;
            btnClearLog.Visible = !_logCollapsed;
            btnOpenLogFolder.Visible = !_logCollapsed;
            btnToggleLog.Text = _logCollapsed ? "◀" : "▶";
        };

        return logPanel;
    }

    private void OpenLogsFolder()
    {
        var logDir = Path.Combine(Path.GetDirectoryName(_store.DataFilePath) ?? ".", "Logs");
        try
        {
            Directory.CreateDirectory(logDir);
            OperatorShell.ShowFolder(this, logDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the logs folder: {ex.Message}", "Open Logs Folder", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ImportItemsCsv(string statusKey)
    {
        if(_deviceImportRunning)return;
        using var importScope=InventoryManager.Core.Tickets.TicketRequirement.BeginDeviceImport();
        using var ofd = new OpenFileDialog { Filter = "CSV Files (*.csv)|*.csv|All Files (*.*)|*.*" };
        if (ofd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        _deviceImportRunning=true;
        try
        {
            var content = File.ReadAllText(ofd.FileName);
            // The imported rows aren't in _store.Items until AddRange below, so GetNextId(_store.Items)
            // returned the SAME Id for every row and only one row of a multi-row import survived
            // the save. Hand out consecutive Ids instead (Save renumbers any that collide on disk).
            var nextImportId = InventorySchema.GetNextId(_store.Items);
            var result = InventoryCsvImporter.Import(content, statusKey, () => nextImportId++);
            var ready=new List<InventoryItem>();var failures=new List<string>();
            foreach(var row in result.Added)
            {
                try{await PrepareDeviceImportAsync(row);ready.Add(row);}
                catch(Exception ex){failures.Add(row.DeviceName+": "+ex.Message);Log("Import skipped "+row.DeviceName+": "+ex.Message,AppLogLevel.Warning);}
            }
            _store.Load();var nextId=InventorySchema.GetNextId(_store.Items);
            foreach(var row in ready)row.Id=nextId++;
            _store.Items.AddRange(ready);
            if (ready.Count > 0)
            {
                SaveAndRefresh();
            }
            var msg = $"Imported {ready.Count} item(s).";
            if(failures.Count>0)msg+=$"\r\n{failures.Count} device(s) were not imported because AD disabling could not be verified. See the log for each device.";
            if (result.Skipped > 0)
            {
                msg += $"\r\nSkipped {result.Skipped} completely empty row(s).";
            }
            MessageBox.Show(this, msg, "Import Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Log($"Imported {ready.Count} item(s) into {statusKey} from '{Path.GetFileName(ofd.FileName)}' ({result.Skipped} empty row(s) skipped; {failures.Count} AD failure(s)).");
        }
        catch (Exception ex)
        {
            _store.Load();RefreshAllTabs();
            MessageBox.Show(this, $"Import failed: {ex.Message}", "Import Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Log($"CSV import from '{Path.GetFileName(ofd.FileName)}' failed: {ex.Message}", AppLogLevel.Error);
        }
        finally{_deviceImportRunning=false;}
    }

    private void ExportItemsCsv(string statusKey)
    {
        using var ticketScope = TicketRequirement.Begin();
        using var sfd = new SaveFileDialog { Filter = "CSV Files (*.csv)|*.csv", FileName = "inventory_export.csv" };
        if (sfd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        try
        {
            var items = _store.Items.Where(i => i.Status == statusKey).ToList();
            File.WriteAllText(sfd.FileName, InventoryCsvExporter.Export(items));
            ReportTicketAction("Inventory CSV exported",statusKey,$"Exported {items.Count} inventory record(s) from {statusKey} to CSV.");
            MessageBox.Show(this, $"Exported {items.Count} item(s).", "Export Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Log($"Exported {items.Count} item(s) from {statusKey} to '{Path.GetFileName(sfd.FileName)}'.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Export failed: {ex.Message}", "Export Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Log($"CSV export to '{Path.GetFileName(sfd.FileName)}' failed: {ex.Message}", AppLogLevel.Error);
        }
    }

    /// <summary>Reloads fresh from disk first (so a lock another session acquired since our last
    /// periodic refresh is never missed), then tries to claim this session's own edit lock on the
    /// given item - see RecordEditLock. Returns the freshly-loaded InventoryItem instance to edit
    /// on success; shows why and returns null if the record is gone or someone else holds it.</summary>
    private InventoryItem? TryAcquireEditLock(int itemId, string actionVerb)
    {
        _store.Load();
        if (RefuseActiveLoaner(_store.Items.Where(i => i.Id == itemId))) return null;
        var item = _store.Items.FirstOrDefault(i => i.Id == itemId);
        if (item is null)
        {
            MessageBox.Show(this, "This record no longer exists - it may have been deleted by another session.", "Not Found", MessageBoxButtons.OK, MessageBoxIcon.Information);
            RefreshAllTabs();
            return null;
        }
        var utcNow = DateTime.UtcNow;
        if (RecordEditLock.IsLockedByOther(item, _suUsername, utcNow))
        {
            var lockedSince = DateTime.TryParse(item.EditLockedAtUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var lockedAtUtc)
                ? lockedAtUtc.ToLocalTime().ToString("t")
                : "an unknown time";
            MessageBox.Show(this, $"'{item.DeviceName}' is currently being {actionVerb} by '{item.EditLockedBy}' (since {lockedSince}). Try again shortly; record locks expire after 30 seconds.", "Record Locked", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshAllTabs();
            return null;
        }
        RecordEditLock.Acquire(item, _suUsername, utcNow);
        SaveAndRefresh();
        return _store.Items.FirstOrDefault(i => i.Id == itemId);
    }

    private void SaveAndRefresh() => SaveAndRefresh(reportTicket: true);

    private void SaveAndRefresh(bool reportTicket)
    {
        InventorySaveResult result;
        try { result = _store.Save(); }
        catch(InventoryManager.Core.Tickets.TicketRequiredException)
        {
            _store.Load();RefreshAllTabs();throw;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("active loaner assignment", StringComparison.OrdinalIgnoreCase))
        {
            _store.Load(); RefreshAllTabs();
            Log(ex.Message, AppLogLevel.Warning);
            MessageBox.Show(this, ex.Message, "Active loaner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (result == InventorySaveResult.LockTimedOut)
        {
            if(InventoryManager.Core.Tickets.TicketRequirement.IsDeviceImport)
                throw new IOException("Inventory import could not be saved because the shared file is busy. Any verified AD disables remain applied; retry the import.");
            MessageBox.Show(this, "Could not save - the inventory file has been locked by another user for too long. Your changes are still here; try again in a moment.", "Save Locked", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        RecordFieldChangeAudits(_store.LastSaveFieldChanges, reportTicket);
        var createdDevices=_store.LastSaveCreatedDevices.Where(n=>!InventorySchema.IsNoDevice(n)).ToArray();
        if(reportTicket&&createdDevices.Length>0)ReportTicketAction("Inventory records created",string.Join(", ",createdDevices),$"Created {createdDevices.Length} inventory record(s): {string.Join(", ",createdDevices)}.");
        if(reportTicket&&_store.LastSaveDeletedDevices.Count>0)ReportTicketAction("Inventory records deleted",string.Join(", ",_store.LastSaveDeletedDevices),$"Deleted {_store.LastSaveDeletedDevices.Count} inventory record(s): {string.Join(", ",_store.LastSaveDeletedDevices)}. This does not confirm deletion or disabling of AD accounts/computers.");
        _lastKnownFileWriteTimeUtc = File.GetLastWriteTimeUtc(_store.DataFilePath);
        RefreshAllTabs();
    }

    /// <summary>The admin accounts this app must not touch - see ProtectedAccountPolicy. Cached for
    /// a few minutes so a bulk save (one check per changed field) costs one AD round-trip, not one
    /// per row. An AD failure is never cached and fails closed: every account counts as protected
    /// until the list can actually be loaded.</summary>
    private ProtectedAccountPolicy GetProtectedAccountPolicy()
    {
        if (_protectedAccounts is not null && DateTime.UtcNow - _protectedAccountsLoadedUtc < ProtectedAccountCacheLifetime)
        {
            return _protectedAccounts;
        }
        try
        {
            _protectedAccounts = ProtectedAccountPolicy.Load(_adService, _adService.GetDomainSid());
            _protectedAccountsLoadedUtc = DateTime.UtcNow;
            return _protectedAccounts;
        }
        catch (Exception ex)
        {
            Log($"Could not load the protected (admin) account list from AD - treating every account as protected until it can: {ex.Message}", AppLogLevel.Warning);
            return ProtectedAccountPolicy.FailClosed("could not confirm with AD that it isn't an admin account");
        }
    }

    /// <summary>Entry gate for the actions that deliberately write to a user account (Transfer,
    /// Offboard, Copy Permissions target). Returns true - after telling the operator, logging and
    /// auditing - when the account is protected and the action must not run.</summary>
    private bool RefuseIfProtectedAccount(string username, string actionTitle)
    {
        var reason = GetProtectedAccountPolicy().GetProtectionReason(username);
        if (reason is null)
        {
            return false;
        }
        _audit.Record(SecurityEventType.ProtectedAccountRefused, SecuritySeverity.Warning, _suUsername, username,
            $"{actionTitle} refused for protected account '{username}' ({reason}). Nothing changed.");
        Log($"{actionTitle} refused for '{username}' - protected admin account ({reason}).", AppLogLevel.Warning);
        MessageBox.Show(this,
            $"'{username}' is a protected administrative account ({reason}).\r\n\r\nInventory Manager doesn't make changes to admin accounts - manage it directly in Active Directory Users and Computers. Nothing was changed.",
            actionTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return true;
    }

    /// <summary>Appends an AD Notes line as a side effect of an inventory change, unless the account
    /// is protected - in which case only the local ledger (already written by the caller) keeps
    /// the record. Best-effort like every Notes mirror: a failure is logged, never thrown.</summary>
    private void AppendSideEffectNote(string username, string noteText, string context)
    {
        if (GetProtectedAccountPolicy().GetProtectionReason(username) is { } reason)
        {
            Log($"Skipped AD Notes for '{username}' ({context}) - protected admin account ({reason}).");
            return;
        }
        try
        {
            AdNoteAppender.Append(_adService, username, noteText);
        }
        catch (Exception ex)
        {
            // Best-effort mirror only - an AD write failure (offline DC, no rights to this one
            // account, stale/renamed AD identity, etc.) must never block or roll back a save that
            // already succeeded locally, and the local ledger already has the real record. But it
            // must not be SILENT either - Maintainer, 2026-09-23: "I just made a change to a user's
            // record but the phone's notes section is not being updated" was completely invisible
            // before failures here were logged.
            Log($"Could not update AD Notes for '{username}' ({context}): {ex.Message}", AppLogLevel.Warning);
        }
    }

    /// <summary>Meticulous per-field audit trail, requested 2026-09-15: every SaveAndRefresh runs
    /// through here regardless of which action triggered it (Edit Item, Move to, Clear Username,
    /// Check AD, Match User, CSV import, Ignore Highlight, ...), so nothing that changes a real
    /// field can skip being logged - one entry per changed field, never one combined entry per
    /// save, matching exactly what Maintainer asked to see. Two destinations per change: an
    /// unbounded, tamper-evident local ledger (the actual "when I get audited" source of truth -
    /// nothing here ever gets dropped), and a short mirror into the linked AD user's own Notes
    /// field (capped at 1000 chars, so oldest entries eventually roll off - at-a-glance only, not
    /// the record of record). A device with no linked Username still gets the local entry; there's
    /// simply no AD account to also write the second copy to.</summary>
    private void RecordFieldChangeAudits(IReadOnlyList<InventoryFieldChange> changes,bool reportTicket=true)
    {
        var operational=changes.Where(c=>c.FieldKey is not ("EditLockedBy" or "EditLockedAtUtc" or "EditLockedAt" or "AssetDetails")).ToArray();
        var routineOnly=operational.All(c=>c.FieldKey is not ("FirstName" or "LastName" or "Username" or "DeviceUse" or "Status"));
        using var routineAudit=routineOnly?InventoryManager.Core.Tickets.TicketRequirement.BeginRoutineInventoryAudit():null;
        if(reportTicket&&!routineOnly&&operational.Length>0)
        {
            static string SafeValue(string value)=>string.IsNullOrWhiteSpace(value)?"Not set":value.Replace('\r',' ').Replace('\n',' ');
            static string DisplayValue(string field,string value)=>field=="Status"?value switch { "Current"=>"Device Inventory", "DisabledDevices"=>"Disabled Devices", _=>SafeValue(value) }:SafeValue(value);
            var summary=string.Join("\r\n\r\n",operational.GroupBy(c=>c.DeviceName).Select(g=>"Device: "+g.Key+"\r\nInventory changes:\r\n"+string.Join("\r\n",g.Select(c=>
                c.FieldKey is "Username" or "FirstName" or "LastName" or "Status" or "DeviceName" or "Model" or "SerialNumber" or "StaffType"
                    ?$"- {c.FieldLabel}: {DisplayValue(c.FieldKey,c.OldValue)} → {DisplayValue(c.FieldKey,c.NewValue)}":"- "+c.FieldLabel+" updated"))));
            var ticket=InventoryManager.Core.Tickets.TicketRequirement.IsBypass(InventoryManager.Core.Tickets.TicketRequirement.Current)
                ? InventoryManager.Core.Tickets.TicketRequirement.Current : operational.Where(c=>c.FieldKey=="Description").Select(c=>InventoryManager.Core.Tickets.TicketUpdateEvidence.ExtractTicket(c.NewValue)).FirstOrDefault(t=>t.Length>0);
            ReportTicketAction("Inventory records updated",string.Join(", ",operational.Select(c=>c.DeviceName).Distinct()),summary,ticket);
        }
        foreach (var change in changes)
        {
            var subject = !string.IsNullOrWhiteSpace(change.Username) ? change.Username : change.DeviceName;
            var actionText = $"{subject}'s inventory record was modified/updated. {change.FieldLabel} was changed by {_suUsername}";
            var timestamp = DateTime.Now.ToString("M/d/yyyy h:mm tt");

            // Target is the DEVICE, not "subject" (which drifts between the linked Username and the
            // device name depending on assignment state at the time of each change) - Maintainer asked
            // (2026-09-16) to be able to "pull the log" for one specific record on demand, unbounded
            // by AD Notes' ~1000-char cap. DeviceName is the one thing that never changes across a
            // device's whole history (reassignments change Username, not DeviceName), so keying every
            // entry on it here is what makes ShowDeviceChangeHistory's filter reliable regardless of
            // how many times this device has changed hands.
            _inventoryAudit.Record(SecurityEventType.InventoryFieldChanged, SecuritySeverity.Info, _suUsername, change.DeviceName,
                $"[{timestamp}] {actionText} (from '{change.OldValue}' to '{change.NewValue}').");

            if (change.FieldKey == "Username")
            {
                // A device changing hands is the one field change where the generic "Username was
                // changed by SU" mirror is actively confusing to read in ADUC - Maintainer asked
                // (2026-09-16) for each affected person's OWN account to get a note in their own
                // terms instead: the person losing the device is told it was removed, the person
                // gaining it is told it was added. Fires for every path that changes Username, not
                // just the IT Stock/Disabled Devices -> Current promotion flow - Transfer, Match
                // User, and Clear Username all go through this same save pipeline.
                RecordDeviceReassignmentNotes(change);
            }
            else if (!string.IsNullOrWhiteSpace(change.Username))
            {
                AppendSideEffectNote(change.Username, actionText, $"{change.FieldLabel} change");
            }

            // Maintainer, 2026-09-16: editing Description here never used to reach the AD computer
            // object at all - InventorySchema's Description field has carried a SyncToAd flag
            // since Phase 0/1 that nothing ever actually acted on until now. Push it automatically
            // on every save that changes it, same best-effort/non-blocking treatment as the AD
            // Notes mirror above. (The manual Pull/Push Description commands were removed
            // 2026-10-14; a failed push is logged as a warning below, and re-saving the
            // Description retries it.)
            if (change.FieldKey == "Description" && !InventorySchema.IsNoDevice(change.DeviceName))
            {
                try
                {
                    _adService.SetComputerDescription(change.DeviceName, change.NewValue);
                }
                catch (Exception ex)
                {
                    Log($"Could not push Description to AD for '{change.DeviceName}': {ex.Message}", AppLogLevel.Warning);
                }
            }
        }
    }

    /// <summary>Writes each affected person's own AD Notes a plain-language line about this one
    /// device changing hands - the person losing it (change.OldValue, when non-blank) is told it
    /// was removed, the person gaining it (change.NewValue, when non-blank) is told it was added.
    /// Either side can be blank (Clear Username only has an old side; Match User on a
    /// previously-unlinked device only has a new side) - each note is independent and best-effort,
    /// matching every other AD-Notes write in this method.</summary>
    private void RecordDeviceReassignmentNotes(InventoryFieldChange change)
    {
        if (!string.IsNullOrWhiteSpace(change.OldValue))
        {
            AppendSideEffectNote(change.OldValue, $"{change.DeviceName} was removed from your assigned inventory by {_suUsername}", "device removed");
        }
        if (!string.IsNullOrWhiteSpace(change.NewValue))
        {
            AppendSideEffectNote(change.NewValue, $"{change.DeviceName} was added to your assigned inventory by {_suUsername}", "device added");
        }
    }
}







