using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Security;
using InventoryManager.Core.Offboarding;
using InventoryManager.Core.Onboarding;

namespace InventoryManager.Core.Tickets;

public sealed record TicketUpdate(string Id,string Actor,string Target,string Action,string Summary,string Ticket,DateTimeOffset At,
    string State="WaitingForTicket",bool CreateNew=false,string Detail="",string DraftId="",string SubmittedAs="",string Machine="",
    string EpisodeKey="",string EpisodeStartedUtc="",bool AllowMissingTicketCreation=true,bool VerifiedForClosure=false,string ApprovalFingerprint="",bool OperatorApproved=false,
    string RequesterName="",string RequesterEmail="",string RequestSubject="",string RequestReference="",string MergedIntoId="",bool CloseRequested=false,bool CreateViaHappyFox=false,
    HappyFoxCreateOptions? HappyFoxOptions=null,bool HappyFoxStatusPending=false,string ScreenshotIds="",bool HappyFoxPrivateNote=false,string HappyFoxClosureFieldsJson="",bool RepairCommentPosted=false);
public sealed record TicketActionPayload(string Action,string Summary,string Ticket,string ApprovalFingerprint="");
public sealed record NameChangeTicketDraft(string Id,string Ticket,string Summary);

public static class TicketUpdateEvidence
{
    public static TicketActionPayload? Offboarding(OffboardingSessionRecord? session,string username,string expectedSid,IReadOnlyList<InventoryManager.Core.Models.InventoryItem>? devices=null)
    {
        var outcome=OffboardingOutcomeEvaluator.Evaluate(session,username,expectedSid);
        if(outcome.Kind!=OffboardingOutcomeKind.Succeeded)return null;
        var text=outcome.Kind==OffboardingOutcomeKind.Succeeded
            ?$"Offboarding for {username} has been successfully completed."
            :$"Offboarding for {username} is not yet complete.";
        if(outcome.Kind==OffboardingOutcomeKind.Succeeded && session is not null)
        {
            var runs=session.Runs.Where(r=>!r.TestMode && r.SamAccountName.Equals(username,StringComparison.OrdinalIgnoreCase) && r.UserSid==expectedSid).ToArray();
            var info=runs.LastOrDefault()?.AccountInformation;
            var lines=new List<string>{text,"","Account Information","Username: "+username};
            if(!string.IsNullOrWhiteSpace(info?.DisplayName))lines.Add("Name: "+info.DisplayName);
            if(!string.IsNullOrWhiteSpace(info?.Email))lines.Add("Email: "+info.Email);
            var latest=runs.SelectMany(r=>r.Steps).GroupBy(s=>s.Id,StringComparer.OrdinalIgnoreCase).ToDictionary(g=>g.Key,g=>g.Last(),StringComparer.OrdinalIgnoreCase);
            bool Verified(string id)=>latest.TryGetValue(id,out var step)&&step.Result=="Verified";
            if(Verified("DisableAD"))lines.Add("AD account: Disabled");
            if(devices is not null)
            {
                lines.Add("");lines.Add("Device Information");
                var actual=devices.Where(d=>d.Username.Equals(username,StringComparison.OrdinalIgnoreCase)&&!InventorySchema.IsNoDevice(d.DeviceName)).DistinctBy(d=>d.Id).ToArray();
                if(actual.Length==0)lines.Add("No laptop is listed for this account.");
                foreach(var device in actual)
                    lines.Add("Device on record: "+device.DeviceName+" | Model: "+(device["Model"].Length>0?device["Model"]:"Not recorded")+" | Serial: "+(device["SerialNumber"].Length>0?device["SerialNumber"]:"Not recorded"));
                foreach(var phone in devices.Where(d=>d.Username.Equals(username,StringComparison.OrdinalIgnoreCase)&&!string.IsNullOrWhiteSpace(d["CellPhone"]))
                    .DistinctBy(d=>string.Concat(d["CellPhone"].Where(char.IsDigit))))
                    lines.Add("Cellphone on record: "+(phone["DeviceModel"].Length>0?phone["DeviceModel"]:"Model not recorded")+" | Number: "+phone["CellPhone"]);
            }
            lines.Add("");lines.Add("Mailbox Information");
            if(info?.MailboxVerified==true)
            {
                lines.Add("Shared mailbox: "+(info.MailboxType=="SharedMailbox"?"Yes":info.MailboxType=="UserMailbox"?"No — user mailbox":info.MailboxType??"Not verified"));
                lines.Add("Mail forwarding: "+(info.ForwardingEnabled==true?"Enabled"+(string.IsNullOrWhiteSpace(info.ForwardingTo)?"":" to "+info.ForwardingTo):info.ForwardingEnabled==false?"Disabled":"Not verified"));
                if(info.ForwardingEnabled==true&&info.DeliverToMailboxAndForward is {} deliver)lines.Add("Keep a copy in this mailbox: "+(deliver?"Yes":"No"));
            }
            else
            {
                lines.Add("Shared mailbox: "+(Verified("ConvertShared")?"Verified":"Not verified in this run"));
                lines.Add("Mail forwarding: Not verified in this run");
            }
            var completed=new[]{("RevokeSessions","Microsoft 365 sign-in sessions revoked"),("RemoveGroups","AD group removal completed"),
                ("RemoveDistributionLists","Distribution-list removal completed"),("RemoveLicenses","License removal completed"),("MoveOU","Account moved to Disabled Users")}
                .Where(s=>Verified(s.Item1)).Select(s=>s.Item2).ToArray();
            if(completed.Length>0){lines.Add("");lines.Add("Completed Actions");lines.AddRange(completed.Select(s=>"• "+s));}
            text=string.Join("\r\n",lines);
        }
        return new("Account offboarding",text,outcome.Ticket??"");
    }
    private static string StepLabel(string id)=>id switch {
        "DisableAD"=>"Disable AD account", "RandomPassword"=>"Randomize account password", "RevokeSessions"=>"Revoke sign-in sessions",
        "StampDescription"=>"Update offboarding description", "HideGAL_AD"=>"Hide from address list", "ConvertShared"=>"Convert to shared mailbox",
        "ForwardMail"=>"Configure mail forwarding", "AutoReply"=>"Configure automatic reply", "GrantMbxAccess"=>"Grant manager mailbox access",
        "DisableProtocols"=>"Disable mailbox protocols", "RemoveGroups"=>"Remove AD group memberships", "RemoveDistributionLists"=>"Remove distribution-list memberships",
        "MoveOU"=>"Move account to Disabled Users", "DeltaSync"=>"Start directory delta sync", "RemoveLicenses"=>"Remove licenses",
        "ExportGroups"=>"Export AD group memberships", "ExportMbxPerms"=>"Export mailbox permissions", "EnableCloudManagement"=>"Enable cloud Exchange attribute management",
        _=>Regex.Replace(id,@"(?<=[a-z])(?=[A-Z])"," ")
    };
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) {
        "PasswordResetCompleted","PasswordResetFailed","AccountUnlockCompleted","AccountUnlockFailed",
        "UserReactivationCompleted","UserReactivationFailed",
        "ReturnToWorkCompleted","ReturnToWorkFailed",
        "GroupMembershipAdded","GroupMembershipRemoved","GroupMembershipAdditionFailed","GroupMembershipRemovalFailed",
        "DistributionMembershipCompleted","DistributionMembershipFailed","LicenseRemovalCompleted","LicenseRemovalFailed",
        "LicenseAssignmentCompleted","LicenseAssignmentFailed","MailboxConversionCompleted","MailboxConversionFailed",
        "OnboardingCompleted","OnboardingFailed","PermissionsCopied","OffboardingUndone","DeviceAssignmentCleared",
        "DeviceAssignmentClearFailed","DeviceTransferred","DeviceTransferFailed","DeltaSyncStarted","DeltaSyncAlreadyRunning","DeltaSyncFailed",
        "TerminationScheduled","TerminationScheduleChanged","TerminationScheduleCancelled",
        "InventoryReportCompleted","InventoryReportFailed","InventoryRecordCreated","InventoryRecordDeleted","AccessoryChanged",
        "InventoryOperationCompleted","TicketActionReported",
        "InventoryTicketLinked","OffboardingQueueAdded","OffboardingQueueRequeued","OffboardingQueueCancelled","OffboardingQueueCleared"
    };
    public static string Id(SecurityEvent e)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e))));
    public static string ExtractTicket(string detail)
    {
        var m=Regex.Match(detail,@"\bticket(?:/reason)?\s*(?:number)?\s*[:#]?\s*(#?(?:IT[0-9]+|[0-9]+|[A-Za-z][A-Za-z&/-]*[0-9][A-Za-z0-9&/#-]*))(?=[\s.,;)]|$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        return m.Success?TicketReference.Normalize(m.Groups[1].Value):"";
    }
    public static TicketUpdate? From(SecurityEvent e,IReadOnlyList<SecurityEvent> history)
    {
        var name=e.Type.ToString();if(!Allowed.Contains(name))return null;
        if(name=="OnboardingCompleted"&&e.Detail.Contains("[Completion outbox:",StringComparison.Ordinal))return null;
        if(name.StartsWith("DeltaSync",StringComparison.Ordinal)&&e.Detail.Contains("[Onboarding job:",StringComparison.Ordinal))return null;
        if(name!="OnboardingFailed"&&Regex.IsMatch(e.Detail,@"\bBYPASS-[A-Fa-f0-9]{32}\b"))
        {
            if(!TicketRequirement.IsBypassOwner(e.Actor))throw new InvalidDataException("An unauthorized ticket-bypass reference was found in an action record.");
            return null;
        }
        if(name is "PasswordResetCompleted" or "PasswordResetFailed" or "UserReactivationCompleted" or "UserReactivationFailed")
        {
            var boundary=history.Where(r=>r.Actor.Equals(e.Actor,StringComparison.OrdinalIgnoreCase)&&r.Machine.Equals(e.Machine,StringComparison.OrdinalIgnoreCase)&&
                r.Target.Equals(e.Target,StringComparison.OrdinalIgnoreCase)&&string.CompareOrdinal(r.TimestampUtc,e.TimestampUtc)<=0&&
                r.Type is SecurityEventType.ReturnToWorkRequested or SecurityEventType.ReturnToWorkCompleted or SecurityEventType.ReturnToWorkFailed)
                .OrderBy(r=>r.TimestampUtc,StringComparer.Ordinal).LastOrDefault();
            if(boundary?.Type==SecurityEventType.ReturnToWorkRequested)return null; // One ticket outcome for the whole reviewed workflow.
        }
        if(name=="OffboardingUndone"&&e.Severity!=SecuritySeverity.Info)return null;
        if(name=="TicketActionReported")
        {
            var payload=JsonSerializer.Deserialize<TicketActionPayload>(e.Detail)??throw new InvalidDataException("Action update payload is unreadable.");
            if(payload.Action=="Account offboarding"&&!IsCompletedOffboarding(payload.Summary,e.Target))return null;
            var reference=TicketReference.Normalize(payload.Ticket);
            var create=TicketRequirement.IsCreate(reference);var requestReference=create?reference:"";if(create)reference="";
            var state=payload.Action=="User name changed"?"WaitingForTicket":create||reference.Length>0?"Pending":"WaitingForTicket";
            return new(Id(e),e.Actor,e.Target,payload.Action,payload.Summary,reference,DateTimeOffset.Parse(e.TimestampUtc),state,create,
                Detail:payload.Action=="User name changed"?"Name change successful. Awaiting operator approval to push the ticket update.":"",Machine:e.Machine,ApprovalFingerprint:payload.ApprovalFingerprint,RequestReference:requestReference);
        }
        var failed=name.EndsWith("Failed",StringComparison.Ordinal);
        var action=Regex.Replace(name,@"(?<=[a-z])(?=[A-Z])"," ");
        var summary=$"{action} for {e.Target}.";
        if(name=="PasswordResetCompleted")
            summary=$"Password reset confirmed for {e.Target}.\r\nAccount unlock confirmed: {Flag(e.Detail,"Unlock confirmed")}.\r\nMust change password at next sign-in applied: {Flag(e.Detail,"Change at next sign-in applied")}.";
        else if(name=="AccountUnlockCompleted")summary=$"Account unlock was sent and confirmed for {e.Target}. The password was not changed by this unlock action.";
        else if(name=="UserReactivationCompleted")summary=$"The AD account for {e.Target} was re-enabled successfully. All selected AD reactivation actions were verified. Microsoft 365 services, licenses, group memberships and device assignments require separate review.";
        else if(name=="ReturnToWorkCompleted")summary=$"Return to work has been successfully completed for {e.Target}. All selected account, mailbox and access restoration tasks were verified.";
        else if(name=="OnboardingCompleted")summary=$"Onboarding completed for {e.Target}. All required onboarding steps were verified.";
        else if(name=="OnboardingFailed")summary=$"Onboarding for {e.Target} is incomplete. Successful steps may already have applied. Review the onboarding queue before retrying.";
        else if(name=="InventoryFieldChanged")summary=$"The inventory record for {e.Target} was updated. The field-level change history is recorded in Inventory Manager. Physical receipt or return of equipment is not inferred from an inventory edit.";
        else if(name=="DeviceTransferred")
        {
            var recipient=Regex.Match(e.Detail,@"; new ([A-Za-z0-9_.@-]+);").Groups[1].Value;
            summary=e.Detail.Contains("Assignment only.",StringComparison.Ordinal)
                ?$"Laptop {e.Target} was assigned"+(recipient.Length>0?" to "+recipient:"")+". The recipient's other devices were retained."
                :$"Device {e.Target} was reassigned"+(recipient.Length>0?" to "+recipient:"")+". The previous person remains in All Staff; the new recipient's other devices were retained.";
        }
        else if(name=="DeviceAssignmentCleared")summary=$"The assignment on {e.Target} was cleared. This action does not itself confirm physical equipment return or disable the computer in AD.";
        else if(name=="DeltaSyncStarted")summary="A delta synchronization was started. Completion of directory synchronization has not been verified by this action.";
        else if(name is "GroupMembershipAdded" or "GroupMembershipRemoved")
        {
            var group=Regex.Match(e.Detail,@"(?:addition:|removal from|Already a direct member:)\s*(.+?)(?:\s+\(CN=|$)",RegexOptions.IgnoreCase).Groups[1].Value.Trim();
            summary=$"AD accepted a security-group membership {(name=="GroupMembershipAdded"?"addition":"removal")} for {e.Target}."+(group.Length>0?"\r\nGroup: "+group:"");
        }
        else if(name=="DistributionMembershipCompleted")
        {
            var m=Regex.Match(e.Detail,@"\b(Add|Remove) distribution membership ([^\s]+)",RegexOptions.IgnoreCase);
            summary=$"Distribution-list update for {e.Target} was reported completed."+(m.Success?$"\r\nAction: {m.Groups[1].Value}\r\nList: {m.Groups[2].Value}":"")
                +(e.Detail.Contains("await",StringComparison.OrdinalIgnoreCase)?"\r\nAD accepted the change; Exchange visibility is awaiting directory synchronization.":"");
        }
        else if(name is "LicenseRemovalCompleted" or "LicenseAssignmentCompleted")
        {
            var license=Regex.Match(e.Detail,@"\b(Add|Remove) license ([^\s]+) \(([^\r\n]*)\) for ",RegexOptions.IgnoreCase);
            summary=$"License {(name=="LicenseAssignmentCompleted"?"assignment":"removal")} was verified for {e.Target}."+(license.Success?"\r\nLicense: "+license.Groups[3].Value+" ("+license.Groups[2].Value+")":"");
        }
        else if(name=="MailboxConversionCompleted")summary=$"Mailbox conversion to SharedMailbox was verified for {e.Target}.";
        else if(name=="OffboardingUndone")
        {
            var counts=Regex.Match(e.Detail,@"([0-9]+) restored, ([0-9]+) failed, ([0-9]+) can't be undone");
            summary=counts.Success?$"Offboarding undo result for {e.Target}: {counts.Groups[1].Value} restored, {counts.Groups[2].Value} failed, {counts.Groups[3].Value} cannot be undone. Review Inventory Manager for individual results.":$"Offboarding undo for {e.Target} did not report a confirmed result. Review Inventory Manager before retrying.";
        }
        else if(name=="InventoryTicketLinked")summary=$"Inventory record {e.Target} was linked to the referenced ticket. Active loaners use their linked ticket for future return updates.";
        else if(name.StartsWith("OffboardingQueue",StringComparison.Ordinal))summary=$"Offboarding queue change for {e.Target}: {action}. This queue-management action did not itself disable or offboard the account.";
        else if(name is "TerminationScheduled" or "TerminationScheduleChanged")
        {
            var due=Regex.Match(e.Detail,@"(?:scheduled for|changed to) ([0-9/]+ [0-9:]+ [AP]M)",RegexOptions.IgnoreCase).Groups[1].Value;
            summary=$"Offboarding schedule {(name=="TerminationScheduled"?"created":"changed")} for {e.Target}."+(due.Length>0?"\r\nScheduled local date/time as recorded: "+due:"")+"\r\nThe schedule was saved; the offboarding actions have not been performed by this scheduling step.";
        }
        else if(name=="TerminationScheduleCancelled")summary=$"The offboarding schedule for {e.Target} was cancelled. This cancellation did not change the account or reverse earlier actions.";
        else if(failed)summary=$"{action} for {e.Target}. The action was not fully confirmed. Some changes may have applied; review Inventory Manager logs before retrying.";
        // Do not copy raw audit detail: it may contain attribute values or service error payloads.
        var ticket=ExtractTicket(e.Detail);
        if(ticket.Length==0)
        {
            var family=Family(name);
            var request=history.LastOrDefault(r=>r.Actor.Equals(e.Actor,StringComparison.OrdinalIgnoreCase)&&r.Machine.Equals(e.Machine,StringComparison.OrdinalIgnoreCase)
                &&r.Target.Equals(e.Target,StringComparison.OrdinalIgnoreCase)&&Family(r.Type.ToString())==family
                &&r.Type.ToString().EndsWith("Requested",StringComparison.Ordinal)
                &&DateTimeOffset.TryParse(r.TimestampUtc,out var time)&&DateTimeOffset.TryParse(e.TimestampUtc,out var end)&&time<=end&&end-time<TimeSpan.FromHours(2));
            if(request is not null)ticket=ExtractTicket(request.Detail);
        }
        var at=DateTimeOffset.Parse(e.TimestampUtc);
        var createTicket=TicketRequirement.IsCreate(ticket);var requestReferenceForAction=createTicket?ticket:"";if(createTicket)ticket="";
        var episode="";var episodeStart="";
        if(name is "OnboardingCompleted" or "OnboardingFailed" or "ReturnToWorkCompleted" or "ReturnToWorkFailed")
        {
            var returning=name.StartsWith("ReturnToWork",StringComparison.Ordinal);
            var starts=history.Where(r=>r.Type==(returning?SecurityEventType.ReturnToWorkRequested:SecurityEventType.OnboardingStarted) && r.Actor.Equals(e.Actor,StringComparison.OrdinalIgnoreCase)
                &&r.Target.Equals(e.Target,StringComparison.OrdinalIgnoreCase)&&r.Machine.Equals(e.Machine,StringComparison.OrdinalIgnoreCase)
                &&DateTimeOffset.TryParse(r.TimestampUtc,out var time)&&time<=at).OrderBy(r=>r.TimestampUtc,StringComparer.Ordinal).ToArray();
            static string JobId(string detail)=>Regex.Match(detail,@"(?:onboarding attempt|queued job|return-to-work job)\s+([a-fA-F0-9]{32})",RegexOptions.IgnoreCase).Groups[1].Value.ToLowerInvariant();
            var id=JobId(e.Detail);if(id.Length==0 && starts.Length>0)id=JobId(starts[^1].Detail);
            if(id.Length>0){episode=(returning?"return-to-work:":"onboarding:")+id;episodeStart=starts.FirstOrDefault(r=>JobId(r.Detail)==id)?.TimestampUtc??e.TimestampUtc;}
        }
        // A reset can complete while its unlock/readback fails. Only fresh, fully
        // confirmed outcomes may request closure; legacy queue entries default false.
        var verifiedForClosure=e.Severity==SecuritySeverity.Info &&
            (name=="AccountUnlockCompleted" || (name=="PasswordResetCompleted" && Flag(e.Detail,"Unlock confirmed")=="Yes" &&
                Flag(e.Detail,"Change at next sign-in applied") is "Yes" or "No"));
        if(name=="OnboardingFailed")
            return new(Id(e),e.Actor,e.Target,OnboardingMailPolicy.FailureAction,OnboardingRunLog.Sanitize(e.Detail),TicketRequirement.IsBypass(ticket)?"":ticket,at,"Pending",false,Machine:e.Machine,
                EpisodeKey:"onboarding-failure:"+(episode.Length>0?episode:e.Target.ToLowerInvariant()+":"+at.UtcDateTime.ToString("yyyy-MM-dd")),EpisodeStartedUtc:episodeStart);
        return new(Id(e),e.Actor,e.Target,action,summary,ticket,at,createTicket||ticket.Length>0?"Pending":"WaitingForTicket",createTicket,Machine:e.Machine,EpisodeKey:episode,EpisodeStartedUtc:episodeStart,VerifiedForClosure:verifiedForClosure,RequestReference:requestReferenceForAction);
    }
    private static string Family(string name)=>Regex.Replace(name,@"(Requested|Completed|Failed|Added|Removed)$","");
    private static string Flag(string detail,string label)
    {
        var m=Regex.Match(detail,Regex.Escape(label)+@":\s*(True|False)\b",RegexOptions.IgnoreCase);
        return m.Success?(m.Groups[1].Value.Equals("True",StringComparison.OrdinalIgnoreCase)?"Yes":"No"):"Not confirmed";
    }
    public static bool IsCompletedOffboarding(string summary,string target) =>
        summary.StartsWith($"Offboarding for {target} has been successfully completed.",StringComparison.OrdinalIgnoreCase)
        ||summary.StartsWith($"Account offboarding completed successfully for {target}.",StringComparison.OrdinalIgnoreCase);
    public static string Body(TicketUpdate job)
    {
        if(OnBehalfTicket.IsRequest(job))return job.CreateViaHappyFox ? job.Summary : OnBehalfTicket.Body(job);
        if(job.Action==AssetTicketComment.Action)
        {
            if (job.Summary.TrimStart().StartsWith("@@set", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Start the reply with your message. HappyFox treats @@set at the start as a ticket command.");
            return job.Summary;
        }
        if(job.Action=="Account offboarding")
        {
            if(!IsCompletedOffboarding(job.Summary,job.Target))throw new InvalidOperationException("Incomplete offboarding cannot send a ticket email. Complete the account actions or explicitly force complete first.");
            var completedAt=TimeZoneInfo.ConvertTime(job.At,TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
            return $"Offboarding has been completed for user {job.Target} by IT administrator {job.Actor} on {completedAt.ToString("MM/dd/yyyy h:mm:ss tt",System.Globalization.CultureInfo.InvariantCulture)}.";
        }
        return $"{job.Summary}\r\n\r\nReference ticket: {(job.Ticket.Length>0?job.Ticket:"New ticket requested")}\r\nCompleted/reported by: {job.Actor}\r\nDate and time: {TimeZoneInfo.ConvertTime(job.At,TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time")):yyyy-MM-dd h:mm:ss tt zzz}";
    }
}

public sealed class TicketUpdateStore(string path)
{
    public DateTime LastWriteUtc => File.GetLastWriteTimeUtc(path);
    public IReadOnlyList<TicketUpdate> Load()
    {
        var rows = File.Exists(path)
            ? JsonSerializer.Deserialize<List<TicketUpdate>>(File.ReadAllText(path)) ?? throw new InvalidDataException("Ticket update queue is unreadable.")
            : [];
        if(rows.Any(r=>r is null||string.IsNullOrWhiteSpace(r.Id)||r.State is not ("WaitingForTicket" or "Pending" or "NeedsAttention" or "Sending" or "Submitted" or "Unknown" or "Cancelled"))||rows.Select(r=>r.Id).Distinct().Count()!=rows.Count)
            throw new InvalidDataException("Ticket update queue is invalid. It was preserved for review.");
        return rows;
    }
    private void Change(Func<List<TicketUpdate>, bool> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var gate = new InventoryLock(path + ".lock");
        var handle = gate.Acquire() ?? throw new IOException("Ticket update queue is busy.");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var rows = Load().ToList();
            if (!change(rows)) return;
            File.WriteAllText(temp, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
            // Windows can temporarily deny replacement while another session reads the current snapshot.
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(temp, path, true); break; }
                catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(25 << attempt);
                }
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            finally { gate.Release(handle); }
        }
    }

    public void Add(TicketUpdate job) => Change(rows => AddTo(rows, job));

    public void AddRange(IReadOnlyList<TicketUpdate> jobs)
    {
        if (jobs.Count == 0) return;
        Change(rows =>
        {
            var changed = false;
            foreach (var job in jobs) changed |= AddTo(rows, job);
            return changed;
        });
    }

    private static bool AddTo(List<TicketUpdate> rows, TicketUpdate job)
    {
        var existingIndex=rows.FindIndex(r=>r.Id==job.Id);
        if(existingIndex>=0){
            var existing=rows[existingIndex];
            if (job.Id.StartsWith("repair-", StringComparison.Ordinal) && job.Ticket.Length > 0 && existing.Actor == job.Actor
                && existing.Machine == job.Machine && existing.At == job.At && !existing.RepairCommentPosted
                && (existing.Ticket.Length == 0 || HappyFoxTicketApi.IsRepairReply(job)
                    && !TicketReference.Normalize(existing.Ticket).Equals(TicketReference.Normalize(job.Ticket), StringComparison.OrdinalIgnoreCase))
                && existing.State is "WaitingForTicket" or "NeedsAttention" or "Pending")
            {
                rows[existingIndex]=existing with{Ticket=job.Ticket,State="Pending",CreateNew=false,AllowMissingTicketCreation=false,Detail="Linked repair ticket resolved; queued for reply."};
                return true;
            }
            return false;
        }
        if(OnboardingMailPolicy.IsLegacyFailure(job))return false;
        if(job.CreateNew&&job.RequestReference.Length>0&&job.Action!="User name changed"&&!OnboardingMailPolicy.IsFailureNotice(job))
        {
            var prior=rows.FirstOrDefault(r=>r.RequestReference==job.RequestReference&&r.Actor.Equals(job.Actor,StringComparison.OrdinalIgnoreCase)&&r.Machine.Equals(job.Machine,StringComparison.OrdinalIgnoreCase)&&r.MergedIntoId.Length==0);
            if(prior is not null)
            {
                if(prior.State=="Pending"&&prior.CreateNew&&prior.Action!="User name changed")
                {
                    rows[rows.IndexOf(prior)]=prior with{Summary=prior.Summary+"\r\n\r\n"+job.Action+" — "+job.Target+"\r\n"+job.Summary,VerifiedForClosure=false};
                    rows.Add(job with{State="Cancelled",CreateNew=false,MergedIntoId=prior.Id,Detail="Included in the same action's ticket request."});
                }
                else rows.Add(job with{State="WaitingForTicket",CreateNew=false,Detail="A ticket request for this action already exists. Link its generated HappyFox number before sending this additional update."});
                return true;
            }
        }
        if(OnboardingMailPolicy.IsFailureNotice(job))
        {
            var prior=rows.FirstOrDefault(r=>OnboardingMailPolicy.IsFailureNotice(r)&&r.EpisodeKey==job.EpisodeKey);
            if(prior is not null)
            {
                if(prior.State=="Pending"){var i=rows.IndexOf(prior);rows[i]=prior with{Summary=job.Summary,At=job.At};}
                rows.Add(job with{State="Cancelled",Detail="Duplicate onboarding failure notification suppressed for this job."});return true;
            }
            rows.Add(job);return true;
        }
        if(job.EpisodeKey.Length>0)
        {
            // Adopt older queue records from this exact operator/machine/account and episode.
            if(DateTimeOffset.TryParse(job.EpisodeStartedUtc,out var began))
                for(var i=0;i<rows.Count;i++){
                    var old=rows[i];
                    if(old.EpisodeKey.Length==0 && old.Actor.Equals(job.Actor,StringComparison.OrdinalIgnoreCase)&&old.Machine.Equals(job.Machine,StringComparison.OrdinalIgnoreCase)
                        &&old.Target.Equals(job.Target,StringComparison.OrdinalIgnoreCase)&&old.Action.StartsWith("Onboarding ",StringComparison.OrdinalIgnoreCase)&&old.At>=began&&old.At<=job.At)
                        rows[i]=old with{EpisodeKey=job.EpisodeKey,EpisodeStartedUtc=job.EpisodeStartedUtc};
                }
            var siblings=rows.Where(r=>r.EpisodeKey==job.EpisodeKey).ToArray();
            if(siblings.Length>0)
            {
                var pending=siblings.FirstOrDefault(r=>r.State=="Pending"&&r.AllowMissingTicketCreation&&r.Actor.Equals(job.Actor,StringComparison.OrdinalIgnoreCase)&&r.Machine.Equals(job.Machine,StringComparison.OrdinalIgnoreCase));
                if(pending is not null && !siblings.Any(r=>r.State is "Sending" or "Submitted" or "Unknown"))
                {
                    var index=rows.FindIndex(r=>r.Id==pending.Id);
                    rows[index]=pending with{Action=job.Action,Summary=job.Summary,At=job.At};
                    rows.Add(job with{State="Cancelled",CreateNew=false,AllowMissingTicketCreation=false,Detail="Consolidated into the existing pending onboarding ticket update."});
                    return true;
                }
                var linked=siblings.OrderByDescending(r=>r.At).FirstOrDefault(r=>r.Ticket.Length>0)?.Ticket??"";
                job=job with{Ticket=linked.Length>0?linked:job.Ticket,CreateNew=false,AllowMissingTicketCreation=false};
                job=job with{State=job.Ticket.Length>0?"Pending":"WaitingForTicket",Detail="A ticket request/update already exists for this onboarding. Enter the existing helpdesk ticket number; no additional ticket will be created."};
            }
        }
        rows.Add(job);return true;
    }

    public void CancelOnboardingFailureReplies()
    {
        if(!Load().Any(r=>OnboardingMailPolicy.IsLegacyFailure(r)&&r.State is not ("Submitted" or "Sending" or "Unknown" or "Cancelled")))return;
        Change(rows=>{for(var i=0;i<rows.Count;i++)if(OnboardingMailPolicy.IsLegacyFailure(rows[i])&&rows[i].State is not ("Submitted" or "Sending" or "Unknown" or "Cancelled"))
            rows[i]=rows[i] with{State="Cancelled",CreateNew=false,AllowMissingTicketCreation=false,Detail="Canceled: failed onboarding does not send ticket replies. Failures notify Maintainer separately."};return true;});
    }
    public void CancelOnboardingEntry(string jobId)=>Change(rows=>
    {
        for(var i=0;i<rows.Count;i++)
            if((rows[i].EpisodeKey=="onboarding:"+jobId||rows[i].Id.Contains(jobId,StringComparison.Ordinal)||rows[i].Summary.Contains(jobId,StringComparison.Ordinal))&&
                rows[i].State is "Pending" or "NeedsAttention" or "WaitingForTicket")
                rows[i]=rows[i] with{State="Cancelled",Detail="The onboarding queue entry was deleted; this unsent update was cancelled."};
        return true;
    });
    public void Configure(string id,string actor,string ticket,bool createNew,string? confirmedNote=null)=>Change(rows=>{
        var i=rows.FindIndex(r=>r.Id==id&&r.Actor.Equals(actor,StringComparison.OrdinalIgnoreCase));if(i<0)throw new InvalidOperationException("Ticket update not found for this operator.");
        var current=rows[i];if(current.State is "Sending" or "Submitted" or "Unknown")throw new InvalidOperationException("This update was submitted or has an uncertain outcome. Check the HappyFox conversation or Outlook before sending again.");
        ticket=TicketReference.Normalize(ticket);if(!createNew&&ticket.Length==0)throw new ArgumentException("Enter a ticket or choose Create new helpdesk ticket.");
        if (current.CreateViaHappyFox && (!createNew || ticket.Length > 0))
            throw new InvalidOperationException("This entry can only retry direct HappyFox creation.");
        if (HappyFoxTicketApi.IsRepairReply(current) && (createNew || !ticket.Equals(current.Ticket, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Link the ticket in the repair order before retrying the update.");
        if(current.Action==AssetTicketComment.Action&&(createNew||!ticket.Equals(current.Ticket,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A ticket comment can only be sent to its original linked HappyFox ticket.");
        if(createNew&&ticket.Length==0&&!current.AllowMissingTicketCreation&&!current.CreateViaHappyFox)throw new InvalidOperationException("This onboarding already has a ticket request. Enter its existing helpdesk ticket number instead of creating another ticket.");
        if(ticket.Length>0)ticket=TicketRequirement.Validate(ticket);
        rows[i]=current with{Ticket=ticket,CreateNew=createNew&&ticket.Length==0,State="Pending",Detail="",OperatorApproved=current.Action=="User name changed"||current.OperatorApproved,Summary=confirmedNote is null?current.Summary:current.Summary+"\r\n"+confirmedNote};return true;
    });
    public void MoveAccountUpdateTo(TicketUpdate expected, TicketUpdateStore target) => Change(rows =>
    {
        var i = rows.FindIndex(row => row.Id == expected.Id);
        if (i < 0 || rows[i] != expected || !HappyFoxAccountReplies.Handles(expected)
            || expected.State is "Submitted" or "Sending" or "Unknown" or "Cancelled")
            throw new InvalidOperationException("This account update is unavailable for transfer to HappyFox.");
        target.Add(HappyFoxAccountReplies.Prepare(expected with { State = "WaitingForTicket", CreateNew = false }));
        rows[i] = expected with { State = "Cancelled", Detail = "Moved to File > HappyFox action updates." };
        return true;
    });

    public void ConfigureClosureRetry(TicketUpdate expected, string actor, string fieldsJson) => Change(rows =>
    {
        var index = rows.IndexOf(expected);
        if (index < 0 || expected.State != "NeedsAttention" || !TicketRequirement.IsBypassOwner(actor)
            || !expected.Actor.Equals(actor, StringComparison.OrdinalIgnoreCase)
            || !(HappyFoxTicketRouting.RequestsCommentClosure(expected) || HappyFoxTicketApi.IsRepairReply(expected) && HappyFoxTicketRouting.ShouldClose(expected)))
            throw new InvalidOperationException("This HappyFox closure is unavailable for retry. Refresh the queue first.");
        rows[index] = expected with { State = "Pending", Detail = "", HappyFoxClosureFieldsJson = fieldsJson };
        return true;
    });

    public void ConfigureHappyFoxCreateRetry(TicketUpdate expected, string customFieldsJson) => Change(rows =>
    {
        var i = rows.FindIndex(row => row.Id == expected.Id);
        if (i < 0 || rows[i] != expected || !expected.CreateViaHappyFox || expected.State != "NeedsAttention" ||
            expected.HappyFoxOptions is not { } options || !expected.Actor.Equals("suexampleowner", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This HappyFox request changed or is unavailable for retry. Refresh the queue first.");
        rows[i] = expected with { State = "Pending", Detail = "", HappyFoxOptions = options with { CustomFieldsJson = customFieldsJson } };
        return true;
    });

    public void HoldUnapprovedNameChanges(string actor,string machine)
    {
        bool Match(TicketUpdate row)=>row.Action=="User name changed"&&row.State=="Pending"&&!row.OperatorApproved&&row.Actor.Equals(actor,StringComparison.OrdinalIgnoreCase)&&row.Machine.Equals(machine,StringComparison.OrdinalIgnoreCase);
        if(!Load().Any(Match))return;
        Change(rows=>{for(var i=0;i<rows.Count;i++)if(Match(rows[i]))rows[i]=rows[i] with{State="WaitingForTicket",Detail="Name change successful. Awaiting operator approval to push the ticket update."};return true;});
    }
    public void Begin(TicketUpdate expected,string draftId)=>Change(rows=>{
        TicketEmailPause.ThrowIfPaused(path,expected.Target);
        var i=rows.FindIndex(r=>r.Id==expected.Id);if(i<0||rows[i]!=expected||expected.State!="Pending")throw new InvalidOperationException("This update changed or was already claimed. No send was attempted.");
        rows[i]=expected with{State="Sending",DraftId=draftId,Detail=draftId is HappyFoxTicketApi.ReplyTransport or HappyFoxTicketApi.CreateTransport ?"HappyFox submission is in progress; do not resend.":"Outlook submission is in progress; do not resend."};return true;
    });
    internal void ConfirmRepairComment(string id) => Change(rows =>
    {
        var index = rows.FindIndex(row => row.Id == id && row.State == "Sending" && row.DraftId == HappyFoxTicketApi.ReplyTransport);
        if (index < 0 || !HappyFoxTicketApi.IsRepairReply(rows[index]))
            throw new InvalidOperationException("Repair update state changed after posting the comment.");
        rows[index] = rows[index] with { RepairCommentPosted = true, Detail = "Repair comment posted. Checking ticket closure." };
        return true;
    });

    public void Submitted(string id, string account, bool? closureConfirmed = null) => Change(rows =>
    {
        var i = rows.FindIndex(r => r.Id == id);
        if (i < 0 || rows[i].State != "Sending") throw new InvalidOperationException("Ticket submission state changed.");
        var row = rows[i];
        var detail = row.DraftId == HappyFoxTicketApi.ReplyTransport
            ? closureConfirmed switch
            {
                true => row.RepairCommentPosted ? "Repair comment posted. HappyFox confirmed the ticket is Closed."
                    : "HappyFox confirmed the ticket is Closed.",
                false => "HappyFox accepted the update. Check the ticket to verify closure.",
                null => row.HappyFoxPrivateNote ? "Private note posted in HappyFox." : "Posted directly to the linked HappyFox ticket."
            }
            : row.CloseRequested
                ? "Outlook accepted the closure request. Check HappyFox to verify the ticket is Closed."
                : "Accepted by Outlook; helpdesk delivery/ticket creation is not independently confirmed.";
        rows[i] = row with { State = "Submitted", SubmittedAs = account, Detail = detail };
        return true;
    });
    internal void SubmittedHappyFoxCreation(string id, string ticket, string account, string detail, bool statusPending) => Change(rows =>
    {
        var i = rows.FindIndex(row => row.Id == id && row.State == "Sending" && row.DraftId == HappyFoxTicketApi.CreateTransport);
        if (i < 0) throw new InvalidOperationException("HappyFox creation state changed.");
        rows[i] = rows[i] with { State = "Submitted", Ticket = ticket, CreateNew = false, SubmittedAs = account, Detail = detail, HappyFoxStatusPending = statusPending };
        return true;
    });

    internal void RecordHappyFoxCreateStatus(string id, bool pending, string detail) => Change(rows =>
    {
        var i = rows.FindIndex(row => row.Id == id && row.State == "Submitted" && row.CreateViaHappyFox && row.HappyFoxStatusPending);
        if (i < 0) return false;
        rows[i] = rows[i] with { HappyFoxStatusPending = pending, Detail = detail };
        return true;
    });

    public void Attention(string id, string message, bool rejectedByHappyFox = false, TicketUpdate? expectedPending = null) => Change(rows =>
    {
        var i = rows.FindIndex(r => r.Id == id);
        if (i < 0 || rows[i].State is "Submitted" or "Cancelled") return false;
        var row = rows[i];
        if (expectedPending is not null && row != expectedPending) return false;
        var direct = row.DraftId is HappyFoxTicketApi.ReplyTransport or HappyFoxTicketApi.CreateTransport;
        var unknown = row.State == "Unknown" || (row.State == "Sending" && !(direct && rejectedByHappyFox));
        var detail = unknown && direct
            ? (row.CreateViaHappyFox ? "HappyFox may already have created the ticket. Search HappyFox before submitting again. "
                                     : "HappyFox reply outcome is uncertain. Check the conversation before any retry. ") + message
            : message;
        rows[i] = row with { State = unknown ? "Unknown" : "NeedsAttention", Detail = detail };
        return true;
    });
    public void Cancel(string id,string actor)=>Change(rows=>{
        var i=rows.FindIndex(r=>r.Id==id&&r.Actor.Equals(actor,StringComparison.OrdinalIgnoreCase));if(i<0||rows[i].State is "Sending" or "Submitted" or "Unknown")throw new InvalidOperationException("This update cannot be cancelled.");
        rows[i]=rows[i] with{State="Cancelled",Detail="Operator cancelled the email update; inventory/account changes were retained."};return true;
    });
}

