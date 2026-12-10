using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Onboarding;

/// <summary>
/// AD portion of queued onboarding. Applies creation boundaries, resumes an existing SID-pinned
/// account, resolves group identities and verifies memberships. The workflow runner owns durable
/// checkpoints, inventory and cloud completion; a failed group is never treated as completed.
/// </summary>
public sealed class OnboardingService(
    IAdService adService,
    IReadOnlyCollection<string>? allowedPrivilegedGroupGranters = null,
    ISecurityAudit? audit = null,
    IReadOnlyCollection<string>? honeytokenGroups = null,
    IReadOnlyCollection<string>? honeytokenUsers = null,
    Action<string, string, string>? logStep = null, Action<string, string>? groupResolved = null, Func<bool>? cancellationRequested = null, bool manageComputer = true,
    Func<string, string, AdCredentialContext?>? askForGroupAdmin = null)
{
    private readonly ISecurityAudit _audit = audit ?? NullSecurityAudit.Instance;
    private readonly IReadOnlyCollection<string> _honeytokenGroups = honeytokenGroups ?? HoneytokenPolicy.Groups;
    private readonly IReadOnlyCollection<string> _honeytokenUsers = honeytokenUsers ?? HoneytokenPolicy.Usernames;

    public OnboardingResult CreateUser(OnboardingRequest request, string? expectedSid = null, IReadOnlySet<string>? previouslySkippedGroups = null)
    {
        request = request with { TicketNumber = Tickets.TicketReference.Normalize(request.TicketNumber) };
        using var ticketScope=Tickets.TicketRequirement.Begin(request.TicketNumber);
        if (!OnboardingRequest.StaffTypes.Contains(request.StaffType))
            throw new OnboardingBlockedException("Select Regular Staff, Consultant, or Intern.");
        // Hard stop, independent of the OU picker's own filtering - the account is never created
        // outside the allowed OU subtree, no matter how the request got built.
        if (!OuPolicy.IsAllowedForNewUsers(request.OrganizationalUnitDn))
        {
            _audit.Record(SecurityEventType.OuPolicyBlocked, SecuritySeverity.Warning, request.SuUsername,
                request.OrganizationalUnitDn,
                $"Onboarding of '{request.SamAccountName}' blocked: OU '{request.OrganizationalUnitDn}' is outside the allowed subtree.");
            throw new OnboardingBlockedException(
                $"The selected Organizational Unit is not allowed for new users. Users may only be created in a sub-OU of '{OuPolicy.AllowedUserOuBaseDn}' - never in that OU directly. Nothing was changed.");
        }
        // Same kind of hard stop as the OU check above - Manager is required by the wizard's own
        // step validation already, but this is the last line of defense before the AD write.
        if (string.IsNullOrWhiteSpace(request.ManagerDistinguishedName))
        {
            throw new OnboardingBlockedException("No Manager was selected. Nothing was changed.");
        }

        // Honeytoken: a brand-new account named like a monitored decoy is a strong tamper signal.
        if (HoneytokenPolicy.IsHoneytokenUser(request.SamAccountName, _honeytokenUsers))
        {
            _audit.Record(SecurityEventType.HoneytokenTripped, SecuritySeverity.Critical, request.SuUsername,
                request.SamAccountName,
                $"Onboarding attempted to create honeytoken account '{request.SamAccountName}'. Refused.");
            throw new OnboardingBlockedException("This account name is a monitored decoy (honeytoken) and cannot be created here. This attempt has been logged and alerted.");
        }

        var fullName = AdUserNaming.FormatName(request.LastName, request.FirstName);   // "Last, First" - used for the computer Description too
        AdUserInfo createdUser;
        if (expectedSid is not null)
        {
            createdUser = adService.GetUser(request.SamAccountName) ?? throw new InvalidOperationException("Queued AD account no longer exists. No replacement account was created.");
            if (!createdUser.Enabled) throw new InvalidOperationException("The queued AD account is disabled. Review its status; retry will not re-enable a previously verified account automatically.");
            if (string.IsNullOrWhiteSpace(expectedSid) || adService.GetUserSid(request.SamAccountName) != expectedSid
                || !createdUser.Enabled || !string.Equals(createdUser.UserPrincipalName, $"{request.SamAccountName}@{request.UpnSuffix}", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(createdUser.GivenName, request.FirstName, StringComparison.OrdinalIgnoreCase) || !string.Equals(createdUser.Surname, request.LastName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(createdUser.ManagerDistinguishedName, request.ManagerDistinguishedName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Queued AD account identity or profile changed. Review this job before retrying; no account was recreated or password reset.");
            logStep?.Invoke("CreateADUser", "Succeeded", "Existing queued AD account verified by SID and profile; creation skipped.");
        }
        else
        {
        AdPasswordPolicy policy;
        try { policy = adService.GetNewUserPasswordPolicy(); }
        catch { throw new OnboardingBlockedException("Could not read AD password requirements. No account was created; reconnect to AD and try again."); }
        var passwordErrors = policy.Validate(request.Password, request.SamAccountName, fullName);
        if (passwordErrors.Count > 0)
            throw new OnboardingBlockedException("Temporary password does not meet AD requirements:\r\n" + string.Join("\r\n", passwordErrors));
        var upn = $"{request.SamAccountName}@{request.UpnSuffix}";

        // Who created this account, and why - stamped into the AD "info" attribute so a manager
        // who opens the profile later can see when it was created, under what ticket, and by
        // whom, without needing to go dig through this app's own logs.
        var creatorDisplay = AdActorNameResolver.GetDisplayName(adService, request.SuUsername);
        var infoNote = AdNoteFormatter.FormatEntry($"Onboarded by {creatorDisplay} - Ticket # {request.TicketNumber}");

        var newUserRequest = new NewAdUserRequest(
            GivenName: request.FirstName,
            Surname: request.LastName,
            SamAccountName: request.SamAccountName,
            UserPrincipalName: upn,
            Password: request.Password,
            OrganizationalUnitDn: request.OrganizationalUnitDn,
            ManagerDistinguishedName: request.ManagerDistinguishedName,
            Description: request.Description,
            Office: request.Office,
            JobTitle: request.JobTitle,
            Department: request.Department,
            Company: request.Company,
            LogonScript: OnboardingRequest.DefaultLogonScript,
            InfoNote: infoNote,
            MustChangePasswordAtLogon: true, // Mandatory for every onboarding path, independent of UI input.
            ProvenanceMarkerAttribute: OnboardingMarker.Attribute,
            ProvenanceMarkerValue: request.ProvenanceMarkerValue) { EmployeeType = request.StaffType };

        logStep?.Invoke("CreateADUser", "Started", $"Creating {request.SamAccountName} in {request.OrganizationalUnitDn}; password change at next logon required.");
        try { createdUser = adService.CreateUser(newUserRequest); }
        catch (Exception ex)
        {
            var safe = OnboardingRunLog.SafeError(ex);
            logStep?.Invoke("CreateADUser", "FailedOrUncertain", safe + "; verify AD before retrying.");
            throw new InvalidOperationException("AD account creation did not finish: " + safe + ". Check whether the account exists before retrying.");
        }
        logStep?.Invoke("CreateADUser", "Succeeded", $"Created {createdUser.SamAccountName}; manager, profile and required password-change setting supplied.");

        }

        var domainSid = adService.GetDomainSid();
        var userSid = expectedSid ?? adService.GetUserSid(request.SamAccountName);
        var groupOutcomes = new List<OnboardingGroupOutcome>();
        foreach (var groupName in OnboardingGroupDefaults.IncludeDefaults(request.OrganizationalUnitDn, request.GroupNames))
        {
            if (cancellationRequested?.Invoke() == true) break;
            if (previouslySkippedGroups?.Contains(groupName) == true) continue;
            try
            {
                var expectedDn = OnboardingGroupDefaults.ExpectedGroupDn(request.OrganizationalUnitDn, groupName);
                var dn = expectedDn;
                if (dn is null)
                {
                    var candidates = adService.SearchGroupsByName(groupName).Where(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (candidates.Length != 1) throw new InvalidOperationException("The selected group name did not resolve uniquely. Review the queued group.");
                    dn = candidates[0].DistinguishedName;
                }
                var group=adService.GetGroupByDistinguishedName(dn) ?? throw new InvalidOperationException("Group identity could not be read.");
                if (expectedDn is not null && (!group.IsSecurityGroup || !string.Equals(group.DistinguishedName, expectedDn, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("AD did not return the expected onboarding security group.");
                if(string.IsNullOrWhiteSpace(group.Sid))throw new InvalidOperationException("Group SID could not be verified.");
                bool domainUsers = groupName.Equals(OnboardingGroupDefaults.DomainUsers, StringComparison.OrdinalIgnoreCase);
                if (domainUsers && (string.IsNullOrWhiteSpace(domainSid) || group.Sid != domainSid + "-513"))
                    throw new InvalidOperationException("The Domain Users group SID does not match the onboarding domain.");
                groupResolved?.Invoke(groupName,group.Sid);
                bool IsMember() => (domainUsers && adService.GetUserPrimaryGroupId(request.SamAccountName) == 513)
                    || adService.HasOnboardingMembership(createdUser,group);
                if(!IsMember())
                {
                    var decision=GroupGrantGuard.Evaluate(adService,group.SamAccountName,domainSid,request.SuUsername,request.SamAccountName,
                        $"Onboarding of '{request.SamAccountName}'",allowedPrivilegedGroupGranters,_honeytokenGroups,_audit);
                    if(!decision.Allowed)throw new InvalidOperationException(decision.RefusalReason);
                    logStep?.Invoke("AddSecurityGroup","Started",groupName);
                    try { adService.AddOnboardingMembership(createdUser,userSid,group,null); }
                    catch (Exception denied) when (IsMembershipWriteDenied(denied))
                    {
                        // A concurrent grant can satisfy the request even when our write was denied.
                        if (!IsMember())
                        {
                            using var alternate = askForGroupAdmin?.Invoke(request.SamAccountName,groupName);
                            if (alternate is null)
                            {
                                var reason = $"AD denied the membership change for {request.SuUsername}. Skipped without a delegated retry.";
                                logStep?.Invoke("AddSecurityGroup", "Skipped", groupName + ": " + reason);
                                groupOutcomes.Add(new(groupName, false, reason) { Skipped = true });
                                continue;
                            }
                            if (cancellationRequested?.Invoke() == true) break;
                            logStep?.Invoke("AddSecurityGroup","Started",groupName + ": Retrying this membership as " + alternate.Username);
                            adService.AddOnboardingMembership(createdUser,userSid,group,alternate);
                        }
                    }
                }
                if(!IsMember())throw new InvalidOperationException("AD accepted the change, but the group on the same domain controller does not yet list this user. Retry to check membership again.");
                logStep?.Invoke("AddSecurityGroup","Succeeded",groupName);
                groupOutcomes.Add(new(groupName,true,"Membership verified."));
            }
            catch(Exception ex)
            {
                var reason=OnboardingRunLog.Sanitize(ex.Message);
                logStep?.Invoke("AddSecurityGroup","FailedOrUncertain",groupName+": "+reason);
                groupOutcomes.Add(new(groupName,false,reason));
            }
        }
        var computerSynced = false;
        if (manageComputer && !request.NoLaptopRequired && request.ComputerFoundInAd && cancellationRequested?.Invoke() != true)
        {
            try
            {
                logStep?.Invoke("ComputerDescription", "Started", request.ComputerName);
                var wanted=$"{fullName}***";
                if(adService.GetComputer(request.ComputerName)?.Description!=wanted) adService.SetComputerDescription(request.ComputerName,wanted);
                if(adService.GetComputer(request.ComputerName)?.Description!=wanted) throw new InvalidOperationException("Computer description was not confirmed by readback.");
                computerSynced = true;
                logStep?.Invoke("ComputerDescription", "Succeeded", request.ComputerName);
            }
            catch
            {
                logStep?.Invoke("ComputerDescription", "FailedOrUncertain", request.ComputerName + "; AD description was not confirmed.");
                // Saved locally regardless (the caller still records the inventory row) - AD
                // sync failures never block the primary local change, same rule the PowerShell
                // build applies everywhere it syncs a computer Description.
            }
        }

        return new OnboardingResult(createdUser, fullName, groupOutcomes, computerSynced);
    }

    private static bool IsMembershipWriteDenied(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is UnauthorizedAccessException || cause.HResult is unchecked((int)0x80070005) or unchecked((int)0x80072098) ||
                cause is System.DirectoryServices.DirectoryServicesCOMException { ExtendedError: 8344 })
                return true;
        }
        return false;
    }
}
