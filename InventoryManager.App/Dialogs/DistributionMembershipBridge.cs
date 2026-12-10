using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using Microsoft.Win32.SafeHandles;

namespace InventoryManager.App.Dialogs;

/// <summary>Audits/authorizes DL writes from the owned, signed viewer; credentials stay in the app.</summary>
public sealed class DistributionMembershipBridge(IAdService ad, ISecurityAudit audit, string actor, string username, IReadOnlyList<string>? selectedUsers = null, string batchOperation = "Add", ExchangeSessionCache? exchangeSession = null, string batchKind = "Distribution", GraphSessionCache? graphSession = null, SharePointSessionCache? sharePointSession = null) : IDisposable
{
    private sealed record Request(string Kind, string Operation = "", string Upn = "", string UserSid = "", string GroupId = "",
        string Smtp = "", string Name = "", bool Synced = false, string OperationId = "", string AdDn = "", string AdSid = "", string Outcome = "", string Detail = "", string TargetUsername = "",
        string Account = "", string TenantId = "", string Token = "", string TokenExpiresUtc = "", string SessionId = "", string CloudUserId = "", string Scopes = "", string MyToken = "", string AdminUrl = "",string Ticket="");
    private sealed record Pending(Request Request, int ProcessId);
    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private NamedPipeServerStream? _active;
    private int _expectedPid;
    private bool _started;
    public string PipeName { get; } = "InventoryApp-DL-" + Guid.NewGuid().ToString("N");
    private int _batchRunning;
    public bool IsChangingMemberships => !_pending.IsEmpty || Volatile.Read(ref _batchRunning) != 0;
    private string Target(Request request)
    {
        var target = string.IsNullOrWhiteSpace(request.TargetUsername) ? username : request.TargetUsername;
        if (!(selectedUsers ?? [username]).Contains(target, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("This person was not selected for this operation.");
        return target;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    public void Start() { if (_started) return; _started = true; _ = Task.Run(ListenAsync); }
    public void BindProcess(int pid) => Volatile.Write(ref _expectedPid, pid);
    public void ProcessExited(int pid)
    {
        if (pid == Volatile.Read(ref _expectedPid) && Interlocked.Exchange(ref _batchRunning, 0) != 0)
            try { audit.Record(batchKind == "License" ? SecurityEventType.LicenseRemovalFailed : SecurityEventType.DistributionMembershipFailed, SecuritySeverity.Warning, actor,
                string.Join(", ", selectedUsers ?? [username]), "Bulk viewer exited before the batch ended. Check per-person results before retrying."); } catch { }
        foreach (var pair in _pending.Where(p => p.Value.ProcessId == pid).ToArray())
            if (_pending.TryRemove(pair.Key, out var pending))
                try {
                    if (pending.Request.Kind == "LicensePrepare") RecordLicense(pending.Request, pending.Request.Operation == "Add" ? SecurityEventType.LicenseAssignmentFailed : SecurityEventType.LicenseRemovalFailed, "Viewer exited; license outcome is unconfirmed. Reload licenses before retrying.");
                    else if (pending.Request.Kind == "MailboxPrepare") RecordMailbox(pending.Request, SecurityEventType.MailboxConversionFailed, "Viewer exited before conversion was confirmed. Check mailbox type before retrying.");
                    else Record(pending.Request, SecurityEventType.DistributionMembershipFailed, SecuritySeverity.Warning,
                        "Viewer exited before completion was confirmed. Verify membership before retrying.");
                } catch { }
    }
    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                _active = pipe;
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                object response;
                try
                {
                    if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != Volatile.Read(ref _expectedPid) || pid == 0)
                        throw new InvalidOperationException("The request did not come from this record's access viewer.");
                    var json = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    if (json is null || json.Length > 32768) throw new InvalidOperationException("Invalid membership request.");
                    var request = JsonSerializer.Deserialize<Request>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        ?? throw new InvalidOperationException("Invalid membership request.");
                    response = Handle(request, (int)pid);
                }
                catch (Exception ex) { response = new { Allowed = false, Error = OnboardingRunLog.Sanitize(ex.Message) }; }
                await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { if (_stop.IsCancellationRequested) break; }
            catch (IOException) { }
            catch (ObjectDisposedException) { if (_stop.IsCancellationRequested) break; }
            finally { _active = null; }
        }
    }
    private object Handle(Request request, int pid)
    {
        if(request.Kind is "MailboxPrepare" or "LicensePrepare" or "Prepare")
            request=request with{Ticket=InventoryManager.Core.Tickets.TicketRequirement.Require(request.Ticket)};
        if (request.Kind == "MailboxPrepare")
        {
            if (selectedUsers is not null || request.Operation != "ConvertShared" || !Guid.TryParse(request.GroupId, out var mailbox) || mailbox == Guid.Empty
                || !Guid.TryParse(request.CloudUserId, out var cloudUser) || cloudUser == Guid.Empty || string.IsNullOrWhiteSpace(request.Smtp)
                || request.Smtp.Length > 320 || string.IsNullOrWhiteSpace(request.Account) || request.Account.Length > 320
                || exchangeSession is null || !exchangeSession.IsValid(request.SessionId))
                throw new InvalidOperationException("A valid single-person Exchange session is required for mailbox conversion.");
            ValidateTarget(request);
            var id = Guid.NewGuid().ToString("N");
            RecordMailbox(request, SecurityEventType.MailboxConversionRequested, "Confirmed UserMailbox to SharedMailbox conversion; operation " + id);
            _pending[id] = new(request, pid);
            return new { Allowed = true, OperationId = id };
        }
        if (request.Kind == "MailboxComplete")
        {
            if (!_pending.TryGetValue(request.OperationId, out var pending) || pending.ProcessId != pid || pending.Request.Kind != "MailboxPrepare")
                throw new InvalidOperationException("This mailbox conversion is no longer authorized.");
            RecordMailbox(pending.Request, request.Outcome == "Verified" ? SecurityEventType.MailboxConversionCompleted : SecurityEventType.MailboxConversionFailed,
                request.Outcome + ": " + OnboardingRunLog.Sanitize(request.Detail.Length > 1000 ? request.Detail[..1000] : request.Detail));
            _pending.TryRemove(request.OperationId, out _);
            return new { Allowed = true };
        }
        if (request.Kind is "LicenseBatchBegin" or "LicenseBatchEnd" or "LicenseReport")
        {
            if (batchKind != "License" || selectedUsers is null || batchOperation != "Remove") throw new InvalidOperationException("This window is not a bulk license removal.");
            if (request.Kind == "LicenseReport")
            {
                RecordLicense(request, request.Outcome == "Skipped" ? SecurityEventType.LicenseRemovalSkipped : SecurityEventType.LicenseRemovalFailed,
                    request.Outcome + ": " + OnboardingRunLog.Sanitize(request.Detail.Length > 1000 ? request.Detail[..1000] : request.Detail));
            }
            else
            {
                if (audit is not SecurityEventLog ledger) throw new InvalidOperationException("Shared batch auditing is required.");
                var begin = request.Kind == "LicenseBatchBegin";
                ledger.RecordRequired(begin ? SecurityEventType.LicenseRemovalBatchStarted : SecurityEventType.LicenseRemovalBatchCompleted,
                    SecuritySeverity.Warning, actor, string.Join(", ", selectedUsers), "Bulk license removal " + (begin ? "started after confirmation." : "ended; see per-person results."));
                Interlocked.Exchange(ref _batchRunning, begin ? 1 : 0);
            }
            return new { Allowed = true };
        }
        if (request.Kind == "LicensePrepare")
        {
            if ((selectedUsers is not null && (batchKind != "License" || request.Operation != "Remove" || batchOperation != "Remove" || Volatile.Read(ref _batchRunning) == 0))
                || request.Operation is not ("Add" or "Remove") || !Guid.TryParse(request.GroupId, out var sku) || sku == Guid.Empty
                || !Guid.TryParse(request.CloudUserId, out var cloudUser) || cloudUser == Guid.Empty || request.Name.Length > 256
                || string.IsNullOrWhiteSpace(request.Account) || request.Account.Length > 320 || !Guid.TryParse(request.TenantId, out _))
                throw new InvalidOperationException("Invalid single-person license change request.");
            ValidateTarget(request);
            var id = Guid.NewGuid().ToString("N");
            RecordLicense(request, request.Operation == "Add" ? SecurityEventType.LicenseAssignmentRequested : SecurityEventType.LicenseRemovalRequested, "Confirmed single-license change; operation " + id);
            _pending[id] = new(request, pid);
            return new { Allowed = true, OperationId = id };
        }
        if (request.Kind == "LicenseComplete")
        {
            if (!_pending.TryGetValue(request.OperationId, out var pending) || pending.ProcessId != pid || pending.Request.Kind != "LicensePrepare")
                throw new InvalidOperationException("This license operation is no longer authorized.");
            var successType = pending.Request.Operation == "Add" ? SecurityEventType.LicenseAssignmentCompleted : SecurityEventType.LicenseRemovalCompleted;
            var failureType = pending.Request.Operation == "Add" ? SecurityEventType.LicenseAssignmentFailed : SecurityEventType.LicenseRemovalFailed;
            RecordLicense(pending.Request, request.Outcome == "Verified" ? successType : failureType,
                request.Outcome + ": " + OnboardingRunLog.Sanitize(request.Detail.Length > 1000 ? request.Detail[..1000] : request.Detail));
            _pending.TryRemove(request.OperationId, out _);
            return new { Allowed = true };
        }
        if (request.Kind is "ExchangeGet" or "ExchangeStore" or "ExchangeClear" or "ExchangeValidate")
        {
            if (exchangeSession is null) throw new InvalidOperationException("Exchange session reuse is unavailable in this window.");
            if (request.Kind == "ExchangeValidate") return new { Allowed = true, Valid = exchangeSession.IsValid(request.SessionId) };
            if (audit is not SecurityEventLog ledger) throw new InvalidOperationException("Shared session auditing is required.");
            if (request.Kind == "ExchangeClear")
            {
                exchangeSession.Clear();
                ledger.RecordRequired(SecurityEventType.ExchangeSessionCleared, SecuritySeverity.Info, actor, "Exchange", "App-scoped Exchange sign-in cache cleared. No browser cookies or tenant policies changed.");
                return new { Allowed = true };
            }
            if (request.Kind == "ExchangeGet")
            {
                var cached = exchangeSession.Get(request.Account, request.TenantId);
                if (cached is null) return new { Allowed = true, Found = false };
                ledger.RecordRequired(SecurityEventType.ExchangeSessionReused, SecuritySeverity.Info, actor, cached.Account,
                    "Reused Exchange sign-in until " + cached.SessionUntilUtc.ToString("o") + "; no credentials/tokens logged.");
                return new { Allowed = true, Found = true, Session = cached };
            }
            if (!DateTimeOffset.TryParse(request.TokenExpiresUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var expires))
                throw new InvalidOperationException("Invalid Exchange token expiry.");
            ledger.RecordRequired(SecurityEventType.ExchangeSessionStarted, SecuritySeverity.Info, actor, request.Account,
                "Caching an authenticated Exchange session in protected app memory for up to 30 minutes. No refresh token or browser cookie is cached.");
            var saved = exchangeSession.Store(request.Account, request.TenantId, request.Token, expires);
            return new { Allowed = true, Session = saved };
        }
        if (request.Kind is "GraphGet" or "GraphStore" or "GraphClear" or "GraphValidate")
        {
            // The offboarding tool shares one Microsoft Graph sign-in with later offboarding windows: access token
            // only, protected app memory, a fixed 30 minutes (see GraphSessionCache). Same fail-closed audit rule as Exchange.
            if (graphSession is null) throw new InvalidOperationException("Graph session reuse is unavailable in this window.");
            if (request.Kind == "GraphValidate") return new { Allowed = true, Valid = graphSession.IsValid(request.SessionId) };
            if (audit is not SecurityEventLog graphLedger) throw new InvalidOperationException("Shared session auditing is required.");
            if (request.Kind == "GraphClear")
            {
                graphSession.Clear();
                graphLedger.RecordRequired(SecurityEventType.GraphSessionCleared, SecuritySeverity.Info, actor, "Graph", "App-scoped Microsoft Graph sign-in cache cleared. No browser cookies or tenant policies changed.");
                return new { Allowed = true };
            }
            if (request.Kind == "GraphGet")
            {
                var cachedGraph = graphSession.Get(request.Account, request.TenantId);
                if (cachedGraph is null) return new { Allowed = true, Found = false };
                graphLedger.RecordRequired(SecurityEventType.GraphSessionReused, SecuritySeverity.Info, actor, cachedGraph.Account,
                    "Reused Graph sign-in until " + cachedGraph.SessionUntilUtc.ToString("o") + "; no credentials/tokens logged.");
                return new { Allowed = true, Found = true, Session = cachedGraph };
            }
            if (!DateTimeOffset.TryParse(request.TokenExpiresUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var graphExpires))
                throw new InvalidOperationException("Invalid Graph token expiry.");
            graphLedger.RecordRequired(SecurityEventType.GraphSessionStarted, SecuritySeverity.Info, actor, request.Account,
                "Caching an authenticated Microsoft Graph session in protected app memory for up to 30 minutes. No refresh token or browser cookie is cached.");
            var savedGraph = graphSession.Store(request.Account, request.TenantId, request.Token, request.Scopes, graphExpires);
            return new { Allowed = true, Session = savedGraph with { AccessToken = "" } };
        }
        if (request.Kind is "SharePointGet" or "SharePointStore" or "SharePointClear" or "SharePointValidate")
        {
            // SharePoint twin of the Graph block above: two audience-specific access tokens (admin site + OneDrive host), same
            // memory-only, fixed 30-minute, fail-closed-audit rules. The script falls back to its own sign-in if any of this fails.
            if (sharePointSession is null) throw new InvalidOperationException("SharePoint session reuse is unavailable in this window.");
            if (request.Kind == "SharePointValidate") return new { Allowed = true, Valid = sharePointSession.IsValid(request.SessionId) };
            if (audit is not SecurityEventLog spLedger) throw new InvalidOperationException("Shared session auditing is required.");
            if (request.Kind == "SharePointClear")
            {
                sharePointSession.Clear();
                spLedger.RecordRequired(SecurityEventType.SharePointSessionCleared, SecuritySeverity.Info, actor, "SharePoint", "App-scoped SharePoint sign-in cache cleared. No browser cookies or tenant policies changed.");
                return new { Allowed = true };
            }
            if (request.Kind == "SharePointGet")
            {
                var cachedSp = sharePointSession.Get(request.Account, request.TenantId);
                if (cachedSp is null) return new { Allowed = true, Found = false };
                spLedger.RecordRequired(SecurityEventType.SharePointSessionReused, SecuritySeverity.Info, actor, cachedSp.Account,
                    "Reused SharePoint sign-in until " + cachedSp.SessionUntilUtc.ToString("o") + "; no credentials/tokens logged.");
                return new { Allowed = true, Found = true, Session = cachedSp };
            }
            if (!DateTimeOffset.TryParse(request.TokenExpiresUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var spExpires))
                throw new InvalidOperationException("Invalid SharePoint token expiry.");
            spLedger.RecordRequired(SecurityEventType.SharePointSessionStarted, SecuritySeverity.Info, actor, request.Account,
                "Caching an authenticated SharePoint session in protected app memory for up to 30 minutes. No refresh token or browser cookie is cached.");
            var savedSp = sharePointSession.Store(request.Account, request.TenantId, request.AdminUrl, request.Token, request.MyToken, spExpires);
            return new { Allowed = true, Session = savedSp with { AdminToken = "", MyToken = "" } };
        }
        if (request.Kind is "ReportFailure" or "ReportSkipped")
        {
            Record(request, request.Kind == "ReportSkipped" ? SecurityEventType.DistributionMembershipCancelled : SecurityEventType.DistributionMembershipFailed, SecuritySeverity.Warning,
                "Bulk recipient outcome before write: " + OnboardingRunLog.Sanitize(request.Detail));
            return new { Allowed = true };
        }
        if (request.Kind is "BeginBatch" or "EndBatch")
        {
            if (selectedUsers is null) throw new InvalidOperationException("This viewer is not a bulk membership action.");
            if (audit is not SecurityEventLog ledger) throw new InvalidOperationException("A shared audit log is required.");
            ledger.RecordRequired(SecurityEventType.DistributionMembershipRequested, SecuritySeverity.Info, actor,
                string.Join(", ", selectedUsers), request.Kind + ": " + (selectedUsers.Count == 1 ? "single-person" : "multiple-person") + " distribution-list " + batchOperation + " action.");
            Interlocked.Exchange(ref _batchRunning, request.Kind == "BeginBatch" ? 1 : 0);
            return new { Allowed = true };
        }
        if (request.Kind == "View")
        {
            audit.Record(SecurityEventType.DistributionMembershipsViewed, SecuritySeverity.Info, actor, username, "Requested mailbox distribution-list memberships.");
            return new { Allowed = true };
        }
        if (request.Kind == "Cancel")
        {
            audit.Record(SecurityEventType.DistributionMembershipCancelled, SecuritySeverity.Info, actor, username, "Distribution-list change cancelled before a write.");
            return new { Allowed = true };
        }
        if (request.Kind == "Prepare")
        {
            if (batchKind == "License") throw new InvalidOperationException("A bulk license window cannot change distribution memberships.");
            if (selectedUsers is not null && request.Operation != batchOperation)
                throw new InvalidOperationException("This operation does not match the reviewed bulk action.");
            if (request.Operation is not ("Add" or "Remove") || !Guid.TryParse(request.GroupId, out _)
                || request.Smtp.Length > 320 || !System.Text.RegularExpressions.Regex.IsMatch(request.Smtp, @"^[^\s@]+@[^\s@]+$")
                || request.Name.Length > 1024) throw new InvalidOperationException("Invalid distribution-list identity.");
            var id = Guid.NewGuid().ToString("N");
            Record(request, SecurityEventType.DistributionMembershipRequested, SecuritySeverity.Warning, "Confirmed request; operation " + id);
            try { ValidateTarget(request); }
            catch (Exception ex)
            {
                Record(request, SecurityEventType.DistributionMembershipFailed, SecuritySeverity.Warning, "Refused before write: " + OnboardingRunLog.Sanitize(ex.Message));
                throw;
            }
            _pending[id] = new(request, pid);
            return new { Allowed = true, OperationId = id };
        }
        if (!_pending.TryGetValue(request.OperationId, out var operation) || operation.ProcessId != pid)
            throw new InvalidOperationException("This membership operation is no longer authorized. Refresh before retrying.");
        var plan = operation.Request;
        using var requiredTicket=InventoryManager.Core.Tickets.TicketRequirement.Begin(plan.Ticket);
        if (plan.Kind is "LicensePrepare" or "MailboxPrepare") throw new InvalidOperationException("This operation cannot be used for a membership change.");
        if (request.Kind == "ApplySynced")
        {
            var target = Target(plan);
            if (!plan.Synced) throw new InvalidOperationException("This is not an AD-synchronized distribution list.");
            var domainSid = ValidateTarget(plan);
            var group = ad.GetGroupByDistinguishedName(request.AdDn)
                ?? throw new InvalidOperationException("Could not verify the AD distribution group.");
            if (group.IsSecurityGroup || string.IsNullOrWhiteSpace(group.Sid) || group.Sid != request.AdSid
                || !string.Equals(group.Mail, plan.Smtp, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The AD distribution group identity or type changed; no membership was written.");
            if (HoneytokenPolicy.IsHoneytokenGroup(group.SamAccountName)) throw new InvalidOperationException("This group is protected.");
            if (plan.Operation == "Add")
            {
                var decision = GroupGrantGuard.Evaluate(ad, group.SamAccountName, domainSid, actor, target,
                    "Distribution-list membership addition", null, HoneytokenPolicy.Groups, audit);
                if (!decision.Allowed) throw new InvalidOperationException(decision.RefusalReason);
            }
            var exists = ad.GetUserGroupDistinguishedNames(target).Contains(group.DistinguishedName, StringComparer.OrdinalIgnoreCase);
            if (plan.Operation == "Add" && !exists) ad.AddUserToGroupByDistinguishedName(target, group.DistinguishedName);
            if (plan.Operation == "Remove" && exists) ad.RemoveUserFromGroup(target, group.DistinguishedName);
            Record(plan, SecurityEventType.DistributionMembershipCompleted, SecuritySeverity.Info, "AD accepted the update; Exchange visibility awaits directory synchronization.");
            _pending.TryRemove(request.OperationId, out _);
            return new { Allowed = true, Detail = exists == (plan.Operation == "Add") ? "NoChange: AD membership already matches the request." : "AD updated; Exchange visibility awaits directory synchronization." };
        }
        if (request.Kind == "Complete")
        {
            if (plan.Synced && request.Outcome == "Succeeded") throw new InvalidOperationException("A synchronized group must be updated through AD.");
            var success = request.Outcome is "Succeeded" or "NoChange";
            Record(plan, success ? SecurityEventType.DistributionMembershipCompleted : SecurityEventType.DistributionMembershipFailed,
                success ? SecuritySeverity.Info : SecuritySeverity.Warning,
                request.Outcome + ": " + OnboardingRunLog.Sanitize(request.Detail.Length > 3000 ? request.Detail[..3000] : request.Detail));
            _pending.TryRemove(request.OperationId, out _);
            return new { Allowed = true };
        }
        throw new InvalidOperationException("Unsupported membership request.");
    }
    private string ValidateTarget(Request request)
    {
        var target = Target(request);
        if (ad.Credentials is null) throw new InvalidOperationException("SU credentials are required for membership changes.");
        if (HoneytokenPolicy.IsHoneytokenUser(target)) throw new InvalidOperationException("This account is protected.");
        var domainSid = ad.GetDomainSid();
        if (string.IsNullOrWhiteSpace(domainSid)) throw new InvalidOperationException("Could not verify the AD domain identity.");
        var protection = ProtectedAccountPolicy.Load(ad, domainSid).GetProtectionReason(target);
        if (protection is not null) throw new InvalidOperationException("This is a protected account; manage it directly in AD/Exchange.");
        var user = ad.GetUser(target) ?? throw new InvalidOperationException("The AD account no longer exists.");
        if (request.Operation == "Add" && !user.Enabled) throw new InvalidOperationException("The user is disabled; no memberships were added.");
        if (string.IsNullOrWhiteSpace(request.UserSid) || ad.GetUserSid(target) != request.UserSid
            || (!string.Equals(user.UserPrincipalName, request.Upn, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(user.EmailAddress, request.Upn, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The selected person's identity changed. Reload the record.");
        return domainSid;
    }
    private void RecordMailbox(Request request, SecurityEventType type, string detail)
    {
        using var ticketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin(request.Ticket);
        if (audit is not SecurityEventLog ledger) throw new InvalidOperationException("Shared auditing is required for mailbox conversion.");
        ledger.RecordRequired(type, type == SecurityEventType.MailboxConversionCompleted ? SecuritySeverity.Info : SecuritySeverity.Warning,
            actor, Target(request), $"Convert mailbox {request.Smtp} ({request.GroupId}) to SharedMailbox for {request.Upn}; cloud user {request.CloudUserId}; Exchange operator {request.Account}. {detail} Ticket: {request.Ticket}.");
    }
    private void RecordLicense(Request request, SecurityEventType type, string detail)
    {
        using var ticketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin(request.Ticket);
        if (audit is not SecurityEventLog ledger) throw new InvalidOperationException("Shared auditing is required for license changes.");
        ledger.RecordRequired(type, type is SecurityEventType.LicenseRemovalCompleted or SecurityEventType.LicenseAssignmentCompleted ? SecuritySeverity.Info : SecuritySeverity.Warning,
            actor, Target(request), $"{request.Operation} license {request.GroupId} ({request.Name}) for {request.Upn}; cloud user {request.CloudUserId}; cloud operator {request.Account}; tenant {request.TenantId}. {detail} Ticket: {request.Ticket}.");
    }
    private void Record(Request request, SecurityEventType type, SecuritySeverity level, string detail)
    {
        using var ticketScope=InventoryManager.Core.Tickets.TicketRequirement.Begin(request.Ticket);
        var message = $"{request.Operation} distribution membership {request.Smtp} ({request.GroupId}), source {(request.Synced ? "AD synchronized" : "Exchange cloud")}. {detail} Ticket: {request.Ticket}.";
        if (audit is not SecurityEventLog ledger) throw new InvalidOperationException("A shared security audit log is required for distribution-list changes.");
        ledger.RecordRequired(type, level, actor, Target(request), message);
    }
    public void Dispose()
    {
        ProcessExited(Volatile.Read(ref _expectedPid));
        _stop.Cancel(); _active?.Dispose();
    }
}
