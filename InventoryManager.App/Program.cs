using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using InventoryManager.Core.Tickets;
using InventoryManager.App.Login;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Logging;

namespace InventoryManager.App;

static class Program
{
    private const string AdDomainFqdn = "contoso.local";
    private const string InventoryGateAccountSam = "app-gate";
    private const string SuGroupName = "InventoryManager";
    private const int MaxLoginAttempts = 3;

    private static void SyncHappyFoxHrTickets()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InventoryManager");
        try
        {
            var owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("suexampleowner")));
            var key = new HappyFoxApiCredentialStore(Path.Combine(local, "LoanerTicketEmail", owner + ".happyfox-api.dpapi"));
            var credentials = key.Load() ?? throw new InvalidOperationException("Connect the owner's HappyFox API before starting HR ticket sync.");
            const string inventoryPath = @"\\fileserver.example.test\IT-Apps\InventoryAppData\inventory.json";
            var result = new HappyFoxHrTicketStore(inventoryPath).SyncAsync(credentials).GetAwaiter().GetResult();
            var posted = HappyFoxOnboardingReplies.ProcessAsync(credentials, inventoryPath, result).GetAwaiter().GetResult();
            var accounts = HappyFoxAccountReplies.ProcessAsync(credentials, inventoryPath).GetAwaiter().GetResult();
            var repairs = HappyFoxTicketApi.PostRepairRepliesAsync(credentials, inventoryPath).GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(local, "happyfox-hr-sync.log"),
                $"{DateTimeOffset.UtcNow:O} Imported {result.Tickets.Count} PAF and TERM tickets. Posted {posted} onboarding, {accounts} account-action, and {repairs} repair replies.");
        }
        catch (Exception ex)
        {
            Directory.CreateDirectory(local);
            File.WriteAllText(Path.Combine(local, "happyfox-hr-sync.log"), $"{DateTimeOffset.UtcNow:O} {ex.Message}");
            Environment.ExitCode = 1;
        }
    }

    /// <summary>
    /// Maintainer, 2026-09-22: after several rounds of remote troubleshooting of the
    /// INVMGR_DATA_DIR/INVMGR_SECURITY_LOG_DIR rollout (screenshots of PowerShell checks back and
    /// forth), asked for a way to diagnose this without needing anyone to manually copy/paste log
    /// data. Deliberately a FIXED, hardcoded path (not configurable, not derived from either env
    /// var this is meant to diagnose) - a diagnostic breadcrumb trail has to reach a location that
    /// works independently of the very configuration it's investigating, or it would silently fail
    /// exactly when it's most needed. Every launch appends one line here, success or failure,
    /// including what the raw env vars actually looked like to THIS process specifically (Process
    /// scope - what the app itself sees) versus a live Machine-scope registry read, so the "Explorer
    /// hasn't refreshed its own environment yet" class of bug is visible directly, without needing
    /// anyone to run a diagnostic command and report back manually.
    /// </summary>
    private const string StartupDiagnosticsPath = @"\\fileserver.example.test\IT-Apps\InventoryAppData\startup-diagnostics.jsonl";

    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--sync-happyfox-hr", StringComparer.Ordinal))
        {
            SyncHappyFoxHrTickets();
            return;
        }
        if(args.Contains("--monthly-inventory-export",StringComparer.Ordinal))
        {
            // Intentionally read-only: Windows share permissions govern access; no SU credential or AD connection.
            try
            {
                string Argument(string key){var i=Array.IndexOf(args,key);return i>=0&&i+1<args.Length?args[i+1]:throw new ArgumentException("Missing "+key);}
                InventoryManager.Core.Reporting.MonthlyInventoryReport.Run(Argument("--inventory-file"),args.Contains("--scheduled"),args.Contains("--scheduled")?Argument("--first-month"):null);
            }
            catch(Exception ex)
            {
                var folder=InventoryManager.Core.Reporting.MonthlyInventoryReport.LocalFolder;Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder,"export-errors.log"),DateTimeOffset.Now.ToString("o")+" "+ex.Message+Environment.NewLine);
                Environment.ExitCode=1;
            }
            return;
        }
        // To customize application configuration such as set high DPI settings or default font,
        // see https://aka.ms/applicationconfiguration.
        ApplicationConfiguration.Initialize();
        var suLogin = RunWindowsSessionLogin();
        if (suLogin is null) return;
        var authenticatedAd = new AdService(AdDomainFqdn, suLogin.Credentials);
        var suSid = authenticatedAd.GetUserSid(suLogin.Username);
        if (string.IsNullOrWhiteSpace(suSid))
        {
            MessageBox.Show("Could not verify the signed-in SU account. No AD actions were enabled.", "SU login required");
            return;
        }
        OperatorProcessIdentity.Configure(OperatorProcessIdentity.GetProcessSid(Environment.ProcessId));
        OperatorProcessIdentity.BindAdCredentials(suLogin.Credentials, suSid);

        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InventoryManagerNet");
        Directory.CreateDirectory(appDataDir);

        // Maintainer, 2026-09-18: a second admin logging in for the first time saw an empty
        // inventory (nothing in any tab, even after AD Sync) and their own login didn't show up in
        // the Security Log. Root cause found: dataFilePath had NO shared-location override at all
        // (unlike the security log dir below, which already had one) - it was ALWAYS
        // %LocalAppData%\InventoryManagerNet\inventory.json, a per-user, per-machine path. Every
        // admin's install was silently reading/writing its own separate, empty local file - the
        // multi-user concurrent-save engine in InventoryStore has been correct and tested since
        // Phase 1, but two installs pointed at two different files can never see each other's data
        // no matter how good that engine is. Same fix pattern as INVMGR_SECURITY_LOG_DIR below:
        // configurable via a machine env var, falls back to local if unset/unreachable so a
        // misconfigured or down share never blocks the app from launching. Backups and the
        // Activity Log folder are derived from this same directory (see MainForm's constructor),
        // so pointing this at a shared location moves all three together.
        var (dataDir, dataDirWarning) = ResolveSharedDir("INVMGR_DATA_DIR", appDataDir);
        var dataFilePath = Path.Combine(dataDir, "inventory.json");

        // Tamper-evident security ledger + alert sink, created before the login gate so even a
        // failed/again-failed logon is recorded. Deployment note: for real assurance the ledger and
        // alert file should live where operators can append but not rewrite (restrictive ACLs), or
        // be shipped to a SIEM - the hash chain makes edits DETECTABLE, ACLs make them impossible.
        // Where the tamper-evident ledger + alert file live. Configurable via the machine
        // environment variable INVMGR_SECURITY_LOG_DIR (set it by GPO to an append-only share so
        // operators can't rewrite their own audit trail - see the hardening runbook). Falls back
        // to per-user LocalAppData if it's unset, unreachable, or not writable, so a misconfigured
        // or down share never blocks the app from launching or from recording *something*.
        var (securityLogDir, securityLogDirWarning) = ResolveSharedDir("INVMGR_SECURITY_LOG_DIR", appDataDir);
        var securityLog = new SecurityEventLog(
            Path.Combine(securityLogDir, "security-events.jsonl"),
            new FileAlertSink(Path.Combine(securityLogDir, "security-alerts.log")));

        WriteStartupDiagnostics(dataDir, dataDirWarning, securityLogDir, securityLogDirWarning);

        // Maintainer, 2026-09-22: a shared-location misconfiguration on one specific machine ("this
        // isn't working for another IT staff") was invisible until now - ResolveSharedDir silently
        // falls back to local on ANY failure (by design, so a down/misconfigured share never blocks
        // startup), but that meant nobody sitting at the affected machine ever saw WHY it fell back,
        // and neither could I from here. Surface it loudly, once, right at startup - this is the one
        // thing standing between "the app just quietly doesn't share data" and "here's the exact
        // reason, go fix that."
        var sharedDirWarnings = new[] { dataDirWarning, securityLogDirWarning }.Where(w => w is not null).ToList();
        if (sharedDirWarnings.Count > 0)
        {
            MessageBox.Show(
                "This Windows session cannot access a configured shared inventory or log folder. Inventory Manager will close instead of opening a separate local inventory.\r\n\r\n"
                + string.Join("\r\n\r\n", sharedDirWarnings)
                + "\r\n\r\nCommon causes: the share is unreachable from this machine/network, or this account doesn't have write access to it. Contact IT if this persists.",
                "Inventory Manager - Shared Location Unavailable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Separate, unbounded, tamper-evident ledger of every inventory field change (Maintainer,
        // 2026-09-15: "I pretty much want a tracked event log for every user modified and by who").
        // Same directory/hash-chain mechanism as the security ledger above, but its own file - this
        // is routine business activity being logged for audit purposes, not a security signal, so
        // it doesn't share a file with (or alert like) actual security events.
        var inventoryChangeLog = new SecurityEventLog(Path.Combine(securityLogDir, "inventory-changes.jsonl"));

        // Windows owns the UI/files; the separately authenticated SU credential owns AD actions.
        securityLog.RecordRequired(SecurityEventType.OperatorProcessIdentityVerified, SecuritySeverity.Info, suLogin.Username,
            Environment.MachineName, $"App/files Windows identity {System.Security.Principal.WindowsIdentity.GetCurrent().Name}; PID {Environment.ProcessId}; Windows SID {OperatorProcessIdentity.ExpectedSid}. AD identity {suLogin.Credentials.Username}; AD SID {suSid}.");
        OperatorProcessIdentity.ProcessStarted = (name, pid, sid) => securityLog.RecordRequired(SecurityEventType.OperatorHelperIdentityVerified,
            SecuritySeverity.Info, suLogin.Username, name, $"Helper PID {pid}; verified inherited Windows SID {sid}.");

        // From here on, every AD write the app makes runs as the SU's own account, never as
        // whoever happens to be logged into Windows.
        var adService = new AdService(AdDomainFqdn, suLogin.Credentials);

        // Per Windows operator/profile, after authenticated SU login; no elevation or private key.
        // This establishes the intended publisher trust, then normal WinVerifyTrust still checks
        // each script's signature/digest and pinned signer before credentials are handed over.
        var trustLog = new AppLogWriter(Path.Combine(dataDir, "Logs"));
        try
        {
            var added = SigningCertificateTrust.EnsureCurrentUserTrust();
            if (added > 0)
            {
                trustLog.Write($"Configured Contoso script-signing trust in {added} Windows certificate store(s) for this operator.", AppLogLevel.Info, suLogin.Username);
                securityLog.Record(SecurityEventType.SigningCertificateTrustConfigured, SecuritySeverity.Info, suLogin.Username,
                    Environment.MachineName, $"Installed public pinned signing certificate into {added} current-user store(s). No private key. Signature verification remains required.");
            }
        }
        catch (Exception ex)
        {
            trustLog.Write("Could not configure script-signing trust: " + ex.Message + ". IT may need to deploy the pinned certificate through Group Policy.", AppLogLevel.Error, suLogin.Username);
            try { securityLog.Record(SecurityEventType.SigningCertificateTrustFailed, SecuritySeverity.Warning, suLogin.Username,
                Environment.MachineName, ex.Message); } catch { /* Preserve inventory access if shared audit is unavailable. */ }
        }

        var helperPath = Path.Combine(AppContext.BaseDirectory, "OperatorIdentity.ps1");
        using var helperLock = new FileStream(helperPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var helperSignature = ScriptSignatureVerifier.Verify(helperPath, InventoryManager.Core.Offboarding.OffboardingScriptSigning.AllowedSignerThumbprints);
        if (!helperSignature.IsValid) throw new UnauthorizedAccessException("The operator identity helper signature is invalid. Update Inventory Manager.");
        Environment.SetEnvironmentVariable("INVMGR_OPERATOR_HELPER", helperPath);
        var processLogDir = Path.Combine(dataDir, "Logs", "ProcessIdentity"); Directory.CreateDirectory(processLogDir);
        Environment.SetEnvironmentVariable("INVMGR_PROCESS_AUDIT", Path.Combine(processLogDir, $"Session_{DateTime.UtcNow:yyyyMMddTHHmmss}_{Environment.ProcessId}.log"));
        Application.Run(new MainForm(dataFilePath, adService, suLogin.Username, AdDomainFqdn, securityLog, inventoryChangeLog));
    }

    private static LoginGate.SuLoginResult? RunWindowsSessionLogin()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InventoryManagerNet", "Bootstrap");
        Directory.CreateDirectory(local);
        var (auditDir, _) = ResolveSharedDir("INVMGR_SECURITY_LOG_DIR", local);
        var audit = new SecurityEventLog(Path.Combine(auditDir, "security-events.jsonl"));
        var check = new AdService(AdDomainFqdn);
        if (!LoginGate.RunAccessGate(check, AdDomainFqdn, InventoryGateAccountSam, MaxLoginAttempts, audit)) return null;
        return LoginGate.RunSuLogin(check, AdDomainFqdn, SuGroupName, MaxLoginAttempts, audit);
    }

    /// <summary>
    /// Resolves a directory from a machine environment variable when it points at a directory this
    /// process can actually create and write to; otherwise returns <paramref name="fallbackDir"/>
    /// (per-user LocalAppData). Shared by INVMGR_SECURITY_LOG_DIR (set it by GPO to an append-only
    /// share so operators can't rewrite their own audit trail - see the hardening runbook) and
    /// INVMGR_DATA_DIR (set it to a shared network location so every admin's install reads/writes
    /// the same inventory.json - see the comment above dataDir in Main). The write probe matters
    /// because the whole point of a configured location is usually a locked-down share - if it's
    /// unreachable or the ACLs are wrong, we must degrade to local rather than throw on every
    /// write, or blocking startup entirely just because one env var points at a bad path.
    /// Returns a Warning alongside the resolved directory - non-null only when the env var WAS set
    /// but couldn't actually be used (the interesting, "something is misconfigured" case), never
    /// when it's simply unset (the normal case for a machine that hasn't been configured at all).
    /// </summary>
    private static (string Dir, string? Warning) ResolveSharedDir(string envVarName, string fallbackDir)
    {
        var configured = Environment.GetEnvironmentVariable(envVarName);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return (fallbackDir, null);
        }
        try
        {
            Directory.CreateDirectory(configured);
            var probe = Path.Combine(configured, $".writeprobe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return (configured, null);
        }
        catch (Exception ex)
        {
            // Unset-and-reachable is the happy path above; here the share is misconfigured, down,
            // or read-only for this operator. Fall back so the app still runs and still works, but
            // tell the caller exactly why, so it can be surfaced instead of silently swallowed.
            return (fallbackDir, $"{envVarName} is set to '{configured}', but this session could not write to it: {ex.Message}");
        }
    }

    /// <summary>Appends one diagnostic line to StartupDiagnosticsPath for every launch - see that
    /// constant's own comment for why the destination is fixed rather than configurable. Records
    /// both the Process-scope env var value (exactly what THIS app process itself sees, via the
    /// same no-target overload ResolveSharedDir uses) and a live Machine-scope registry read, side
    /// by side - a mismatch between the two is the specific, previously invisible symptom of "the
    /// registry is right but this process's own environment is stale" (e.g. launched from an
    /// Explorer session that hasn't been refreshed since the machine env var was set). Best-effort
    /// and completely silent on failure - a diagnostics write must never affect startup, and an
    /// unreachable share here is itself just another (recorded, where possible) data point, not an
    /// error worth interrupting anyone over.</summary>
    private static void WriteStartupDiagnostics(string dataDir, string? dataDirWarning, string securityLogDir, string? securityLogDirWarning)
    {
        try
        {
            var entry = new
            {
                ts = DateTime.UtcNow.ToString("o"),
                machine = Environment.MachineName,
                domain = Environment.UserDomainName,
                user = Environment.UserName,
                appVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
                dataDir_envProcess = Environment.GetEnvironmentVariable("INVMGR_DATA_DIR"),
                dataDir_envMachine = Environment.GetEnvironmentVariable("INVMGR_DATA_DIR", EnvironmentVariableTarget.Machine),
                dataDir_resolved = dataDir,
                dataDir_warning = dataDirWarning,
                securityLogDir_envProcess = Environment.GetEnvironmentVariable("INVMGR_SECURITY_LOG_DIR"),
                securityLogDir_envMachine = Environment.GetEnvironmentVariable("INVMGR_SECURITY_LOG_DIR", EnvironmentVariableTarget.Machine),
                securityLogDir_resolved = securityLogDir,
                securityLogDir_warning = securityLogDirWarning,
            };
            var dir = Path.GetDirectoryName(StartupDiagnosticsPath);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }
            File.AppendAllText(StartupDiagnosticsPath, JsonSerializer.Serialize(entry) + Environment.NewLine);
        }
        catch
        {
            // Nowhere to report a failure of the diagnostics mechanism itself without becoming the
            // very noise it exists to avoid - if the share is unreachable, this line simply doesn't
            // land, which is itself informative once a launch DOES succeed in writing one.
        }
    }
}
