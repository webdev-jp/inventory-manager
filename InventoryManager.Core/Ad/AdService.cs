using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;
using System.Security.Principal;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Ad;

/// <summary>
/// Real Active Directory implementation of <see cref="IAdService"/>. Uses
/// System.DirectoryServices.AccountManagement only for the login gate (its sweet spot -
/// ValidateCredentials/IsMemberOf) and raw System.DirectoryServices (DirectoryEntry/
/// DirectorySearcher) for everything else, since AccountManagement's UserPrincipal does not
/// expose manager/office/info or let a move-between-OUs happen - the PowerShell build's
/// Get/Set-ADUser etc. reach the same underlying LDAP attributes, just through a different
/// wrapper.
/// </summary>
public sealed partial class AdService : IAdService
{
    private readonly string _domainFqdn;
    private readonly AdCredentialContext? _credentials;
    private readonly Lazy<string> _computerDomainController;

    public AdCredentialContext? Credentials => _credentials;

    public AdService(string domainFqdn, AdCredentialContext? credentials = null)
    {
        if (OperatorProcessIdentity.IsConfigured)
        {
            OperatorProcessIdentity.AssertCurrent();
            OperatorProcessIdentity.AssertAdCredentials(credentials);
        }
        _domainFqdn = domainFqdn;
        _credentials = credentials;
        _computerDomainController = new Lazy<string>(() =>
        {
            using var rootDse = Open($"LDAP://{_domainFqdn}/RootDSE");
            var server = rootDse.Properties["dnsHostName"].Value?.ToString();
            if (string.IsNullOrWhiteSpace(server) || Uri.CheckHostName(server) != UriHostNameType.Dns)
                throw new InvalidOperationException("Could not resolve a domain controller for computer changes and verification.");
            return server;
        });
    }

    private DirectoryEntry OpenRoot() => Open($"LDAP://{_domainFqdn}");

    private DirectoryEntry Open(string ldapPath)
    {
        if (_credentials is null)
        {
            return new DirectoryEntry(ldapPath);
        }
        var netCred = _credentials.ToNetworkCredential();
        return new DirectoryEntry(ldapPath, _credentials.Username, netCred.Password, AuthenticationTypes.Secure);
    }

    // ---- Login gate ----

    /// <summary>
    /// Real credential check for the Access Gate and the SU login. Neither PrincipalContext.ValidateCredentials (Negotiate -
    /// accepted an account's old AND new password, 2026-09-16) nor the ADSI DirectoryEntry("LDAP://domain") + NativeObject
    /// bind that replaced it (accepted ANY password, including for accounts that don't exist - found 2026-11-23) can be
    /// trusted here. <see cref="LdapCredentialValidator"/> binds with LdapConnection (LDAPS simple bind, signed+sealed
    /// Negotiate only if LDAPS is unusable), so the domain controller itself answers for the password and a rejected
    /// credential is final. A blank username or password is refused first: an empty simple bind is an anonymous bind.
    /// </summary>
    public bool ValidateCredentials(string domain, string username, string password) =>
        LdapCredentialValidator.Validate(domain, username, password);

    public bool IsUserInGroupTransitive(string domain, string username, string groupName)
    {
        try
        {
            using var ctx = _credentials is null ? new PrincipalContext(ContextType.Domain, domain)
                : new PrincipalContext(ContextType.Domain, domain, _credentials.Username, _credentials.ToNetworkCredential().Password);
            using var user = UserPrincipal.FindByIdentity(ctx, username);
            if (user is null)
            {
                return false;
            }
            using var group = GroupPrincipal.FindByIdentity(ctx, groupName);
            if (group is null)
            {
                return false;
            }
            return user.IsMemberOf(group);
        }
        catch
        {
            return false;
        }
    }

    public string? GetDomainNetBiosName()
    {
        try
        {
            using var rootDse = Open("LDAP://RootDSE");
            var configNc = rootDse.Properties["configurationNamingContext"].Value?.ToString();
            var defaultNc = rootDse.Properties["defaultNamingContext"].Value?.ToString();
            if (configNc is null || defaultNc is null)
            {
                return null;
            }
            using var partitions = Open($"LDAP://CN=Partitions,{configNc}");
            using var searcher = new DirectorySearcher(partitions) { Filter = $"(ncName={defaultNc})" };
            searcher.PropertiesToLoad.Add("nETBIOSName");
            var result = searcher.FindOne();
            return result?.Properties["nETBIOSName"].Count > 0 ? result.Properties["nETBIOSName"][0]?.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    public string? GetDomainSid()
    {
        try
        {
            using var root = OpenRoot();
            if (root.Properties["objectSid"].Value is not byte[] sidBytes)
            {
                return null;
            }
            return new SecurityIdentifier(sidBytes, 0).Value;
        }
        catch
        {
            return null;
        }
    }

    // ---- Users ----

    public AdUserInfo? GetUser(string identity)
    {
        using var entry = FindEntry(identity, "user");
        return entry is null ? null : MapUser(entry);
    }

    /// <summary>Resolves a DN the caller already knows is genuine and trusted (e.g. a Manager DN
    /// just read back from a real GetUser() call moments earlier) - unlike GetUser(identity),
    /// which never treats its argument as a bind target (see the security note on FindEntry),
    /// this method always does, so it must never be called with a value that merely LOOKS like a
    /// DN but originated from unvalidated data (a CSV import, a hand-edited inventory.json).</summary>
    public AdUserInfo? GetUserByDistinguishedName(string distinguishedName)
    {
        try
        {
            using var entry = Open($"LDAP://{distinguishedName}");
            _ = entry.NativeGuid;
            return MapUser(entry);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<AdUserSummary> SearchUsersByName(string term)
    {
        var safe = EscapeLdapFilterValue(term);
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root)
        {
            Filter = $"(&(objectClass=user)(objectCategory=person)(|(name=*{safe}*)(givenName=*{safe}*)(sn=*{safe}*)(sAMAccountName=*{safe}*)(userPrincipalName=*{safe}*)(mail=*{safe}*)))",
            PageSize = 1000,
        };
        foreach (var prop in new[] { "givenName", "sn", "sAMAccountName", "title", "distinguishedName" })
        {
            searcher.PropertiesToLoad.Add(prop);
        }
        var results = new List<AdUserSummary>();
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            results.Add(new AdUserSummary(
                GetProp(result, "sAMAccountName"),
                GetProp(result, "givenName"),
                GetProp(result, "sn"),
                GetProp(result, "title"),
                GetProp(result, "distinguishedName")));
        }
        return results;
    }

    public IReadOnlyList<AdUserSummary> SearchUsersByExactSurname(string surname)
    {
        var safe = EscapeLdapFilterValue(surname);
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root)
        {
            Filter = $"(&(objectClass=user)(objectCategory=person)(sn={safe}))",
            PageSize = 1000,
        };
        foreach (var prop in new[] { "givenName", "sn", "sAMAccountName", "title", "distinguishedName" })
        {
            searcher.PropertiesToLoad.Add(prop);
        }
        var results = new List<AdUserSummary>();
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            results.Add(new AdUserSummary(
                GetProp(result, "sAMAccountName"),
                GetProp(result, "givenName"),
                GetProp(result, "sn"),
                GetProp(result, "title"),
                GetProp(result, "distinguishedName")));
        }
        return results;
    }

    public AdPasswordPolicy GetNewUserPasswordPolicy()
    {
        using var root = OpenRoot();
        using var search = new DirectorySearcher(root)
        {
            Filter = "(objectClass=domainDNS)", SearchScope = SearchScope.Base,
            ClientTimeout = TimeSpan.FromSeconds(15), ServerTimeLimit = TimeSpan.FromSeconds(15)
        };
        search.PropertiesToLoad.Add("minPwdLength");
        search.PropertiesToLoad.Add("pwdProperties");
        var result = search.FindOne();
        if (result is null || result.Properties["minPwdLength"].Count != 1 || result.Properties["pwdProperties"].Count != 1)
            throw new InvalidOperationException("AD password requirements could not be read. Account creation is blocked.");
        return new(Convert.ToInt32(result.Properties["minPwdLength"][0]), (Convert.ToInt32(result.Properties["pwdProperties"][0]) & 1) != 0);
    }

    public AdUserInfo CreateUser(NewAdUserRequest request)
    {
        var errors = GetNewUserPasswordPolicy().Validate(request.Password, request.SamAccountName, AdUserNaming.FormatName(request.Surname, request.GivenName));
        if (errors.Count > 0) throw new InvalidOperationException("Temporary password does not meet AD requirements: " + string.Join(" ", errors));
        using var ouEntry = Open($"LDAP://{_computerDomainController.Value}/{EscapeAdsiPath(request.OrganizationalUnitDn)}");
        // "Lastname, Firstname" for both the Name/CN (what ADUC lists) and the display name.
        var displayName = AdUserNaming.FormatName(request.Surname, request.GivenName);
        var commonName = displayName;
        using var newUser = (DirectoryEntry)ouEntry.Children.Add($"CN={EscapeDnComponent(commonName)}", "user");

        newUser.Properties["sAMAccountName"].Value = request.SamAccountName;
        newUser.Properties["userPrincipalName"].Value = request.UserPrincipalName;
        newUser.Properties["givenName"].Value = request.GivenName;
        newUser.Properties["sn"].Value = request.Surname;
        newUser.Properties["displayName"].Value = displayName;
        newUser.Properties["mail"].Value = request.UserPrincipalName;
        newUser.Properties["proxyAddresses"].Add($"SMTP:{request.UserPrincipalName}");
        if (!string.IsNullOrWhiteSpace(request.ManagerDistinguishedName))
        {
            newUser.Properties["manager"].Value = request.ManagerDistinguishedName;
        }
        if (!string.IsNullOrWhiteSpace(request.Description))
        {
            newUser.Properties["description"].Value = request.Description;
        }
        if (!string.IsNullOrWhiteSpace(request.Office))
        {
            newUser.Properties["physicalDeliveryOfficeName"].Value = request.Office;
        }
        if (!string.IsNullOrWhiteSpace(request.JobTitle))
        {
            newUser.Properties["title"].Value = request.JobTitle;
        }
        if (!string.IsNullOrWhiteSpace(request.Department))
        {
            newUser.Properties["department"].Value = request.Department;
        }
        if (!string.IsNullOrWhiteSpace(request.Company))
        {
            newUser.Properties["company"].Value = request.Company;
        }
        if (!string.IsNullOrWhiteSpace(request.EmployeeType))
        {
            newUser.Properties["employeeType"].Value = request.EmployeeType;
        }
        if (!string.IsNullOrWhiteSpace(request.LogonScript))
        {
            newUser.Properties["scriptPath"].Value = request.LogonScript;
        }
        if (!string.IsNullOrWhiteSpace(request.InfoNote))
        {
            newUser.Properties["info"].Value = request.InfoNote;
        }
        if (!string.IsNullOrWhiteSpace(request.ProvenanceMarkerAttribute))
        {
            newUser.Properties[request.ProvenanceMarkerAttribute].Value = request.ProvenanceMarkerValue;
        }
        // Leave a partial account disabled without the PasswordNotRequired flag.
        newUser.Properties["userAccountControl"].Value = 0x202;
        var committed = false;
        var phase = "creating the AD object";
        try
        {
            InventoryManager.Core.Tickets.TicketRequirement.Require();
            newUser.CommitChanges();
            committed = true;
            phase = "setting the temporary password";
            InventoryManager.Core.Tickets.TicketRequirement.Require();
            newUser.Invoke("SetPassword", request.Password);
            phase = "enabling the account and requiring a password change";
            var uac = newUser.Properties["userAccountControl"].Value is int existingUac ? existingUac : 0x200;
            uac &= ~0x2; // ADS_UF_ACCOUNTDISABLE - clear it, enabling the account.
            // ADS_UF_PASSWD_NOTREQD - AD sets it on any user created without a password (546 = disabled +
            // not-required), and it lets the account have a blank password regardless of policy. Found
            // 2026-10-01 by the AD assessment tool on every account this app had onboarded.
            uac &= ~0x20;
            newUser.Properties["userAccountControl"].Value = uac;
            // Every account created by Inventory Manager must replace its temporary password.
            newUser.Properties["pwdLastSet"].Value = 0;
            InventoryManager.Core.Tickets.TicketRequirement.Require();
            newUser.CommitChanges();

            phase = "reading back the completed account";
            return GetUser(request.SamAccountName)
                ?? throw new InvalidOperationException($"User '{request.SamAccountName}' was created but could not be re-read.");
        }
        catch (Exception ex)
        {
            var cause = ex.GetBaseException();
            var reason = cause.Message;
            if (cause.HResult is unchecked((int)0x800708C5) or unchecked((int)0x8007052D))
                reason = "AD rejected the password under its password policy or an additional server-side password filter. " + reason;
            else if (cause.HResult == unchecked((int)0x80070005))
                reason = "Access denied: verify the signed-in AD account has permission for this operation in the selected OU. " + reason;
            if (!string.IsNullOrEmpty(request.Password)) reason = reason.Replace(request.Password, "[redacted]", StringComparison.Ordinal);
            var state = committed
                ? $"The AD account '{request.SamAccountName}' was created. Its setup is incomplete or unverified; check it in AD before retrying. Do not create it again."
                : "AD creation did not complete. Check whether the account exists before retrying.";
            throw new AdUserCreationException($"Failed while {phase}: {reason} (0x{cause.HResult:X8}).\r\n\r\n{state}");
        }
    }

    public void CompleteQueuedUserSetup(string identity, string expectedSid, string marker, string temporaryPassword)
    {
        if (_credentials is null || !marker.StartsWith(Onboarding.OnboardingMarker.Value+":", StringComparison.Ordinal))
            throw new InvalidOperationException("Authenticated queued-account recovery is required.");
        var errors=GetNewUserPasswordPolicy().Validate(temporaryPassword,identity,"");
        if(errors.Count>0)throw new InvalidOperationException(string.Join(" ",errors));
        using var entry=RequireEntry(identity,"user");
        var sid=entry.Properties["objectSid"].Value is byte[] bytes?new SecurityIdentifier(bytes,0).Value:null;
        if(string.IsNullOrWhiteSpace(expectedSid) || sid!=expectedSid || entry.Properties["comment"].Value?.ToString()!=marker)
            throw new InvalidOperationException("Queued account identity/provenance did not match; recovery stopped.");
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.Invoke("SetPassword",temporaryPassword);
        var uac=Convert.ToInt32(entry.Properties["userAccountControl"].Value);
        entry.Properties["userAccountControl"].Value=uac & ~0x2 & ~0x20 & ~0x10000;
        entry.Properties["pwdLastSet"].Value=0;
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
        entry.RefreshCache(["userAccountControl","pwdLastSet"]);
        if((Convert.ToInt32(entry.Properties["userAccountControl"].Value)&(0x2|0x20|0x10000))!=0)
            throw new InvalidOperationException("Queued account setup could not be verified.");
        using var read=new DirectorySearcher(entry){Filter="(objectClass=user)",SearchScope=SearchScope.Base};
        read.PropertiesToLoad.Add("pwdLastSet");
        var result=read.FindOne();
        if(result is null || result.Properties["pwdLastSet"].Count!=1 || Convert.ToInt64(result.Properties["pwdLastSet"][0])!=0)
            throw new InvalidOperationException("Required password change could not be verified.");
    }

    public void CompleteQueuedProfile(string identity, string expectedSid, IReadOnlyDictionary<string,string> fields)
    {
        if(_credentials is null)throw new InvalidOperationException("An authenticated AD operator is required.");
        var allowed=new HashSet<string>(["displayName","description","physicalDeliveryOfficeName","title","department","company","employeeType","scriptPath"],StringComparer.OrdinalIgnoreCase);
        if(fields.Count==0 || fields.Any(f=>!allowed.Contains(f.Key)||string.IsNullOrWhiteSpace(f.Value)))
            throw new InvalidOperationException("Required onboarding profile fields are missing or unsupported.");
        using var entry=RequireEntry(identity,"user");
        entry.RefreshCache();
        var sid=entry.Properties["objectSid"].Value is byte[] bytes?new SecurityIdentifier(bytes,0).Value:null;
        if(string.IsNullOrWhiteSpace(expectedSid)||sid!=expectedSid)throw new InvalidOperationException("Queued profile account SID changed.");
        // Fill omissions only; do not overwrite a later administrator's different nonblank value.
        foreach(var field in fields)
        {
            var actual=entry.Properties[field.Key].Value?.ToString()??"";
            if(actual.Length>0 && !actual.Equals(field.Value,StringComparison.Ordinal))
                throw new InvalidOperationException("AD "+field.Key+" differs from the onboarding plan. Review the saved plan and AD before retrying.");
        }
        foreach(var field in fields)
            if(string.IsNullOrWhiteSpace(entry.Properties[field.Key].Value?.ToString()))entry.Properties[field.Key].Value=field.Value;
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
        entry.RefreshCache(fields.Keys.Append("objectSid").ToArray());
        var readSid=entry.Properties["objectSid"].Value is byte[] readBytes?new SecurityIdentifier(readBytes,0).Value:null;
        if(readSid!=expectedSid || fields.Any(f=>entry.Properties[f.Key].Value?.ToString()!=f.Value))
            throw new InvalidOperationException("Required AD profile fields could not be verified after saving.");
    }

    public void SetUserManager(string identity, string managerDistinguishedName)
    {
        using var entry = RequireEntry(identity, "user");
        entry.Properties["manager"].Value = managerDistinguishedName;
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
    }

    public void SetUserDescription(string identity, string? description) =>
        SetOrClearAttribute(identity, "user", "description", description);

    public void SetUserOffice(string identity, string? office) =>
        SetOrClearAttribute(identity, "user", "physicalDeliveryOfficeName", office);

    public void SetUserInfo(string identity, string info) =>
        SetOrClearAttribute(identity, "user", "info", info);

    public void MoveUser(string distinguishedName, string targetOrganizationalUnitDn)
    {
        using var entry = Open($"LDAP://{distinguishedName}");
        using var newParent = Open($"LDAP://{targetOrganizationalUnitDn}");
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.MoveTo(newParent);
    }

    public void AddUserToGroup(string identity, string groupName)
    {
        using var user = RequireEntry(identity, "user");
        using var group = RequireEntry(groupName, "group");
        group.Properties["member"].Add(user.Properties["distinguishedName"].Value);
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        group.CommitChanges();
    }

    public void SetUserEnabled(string identity, bool enabled)
    {
        using var entry = RequireEntry(identity, "user");
        var uac = entry.Properties["userAccountControl"].Value is int existingUac ? existingUac : 0x200;
        uac = enabled ? uac & ~0x2 : uac | 0x2;
        entry.Properties["userAccountControl"].Value = uac;
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
    }

    public void ResetUserPassword(string identity, string newPassword)
    {
        using var entry = RequireEntry(identity, "user");
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.Invoke("SetPassword", newPassword);
    }

    public PasswordResetResult ResetHelpdeskPassword(string identity, string expectedSid, string newPassword, bool mustChangeAtNextLogon)
    {
        if (_credentials is null) throw new InvalidOperationException("Explicit AD credentials required.");
        using var located = RequireEntry(identity, "user");
        // Pin password reset, independent updates and readback to the same DC, with explicit
        // SU credentials on each fresh entry. Avoid serverless binds changing DC mid-operation.
        var server = located.Options?.GetCurrentServerName()
            ?? throw new InvalidOperationException("Could not resolve the AD server for this account.");
        var dn = located.Properties["distinguishedName"].Value?.ToString()
            ?? throw new InvalidOperationException("Could not resolve the AD account path.");
        var targetPath = $"LDAP://{server}/{EscapeAdsiPath(dn)}";
        using var entry = Open(targetPath);
        var sid = entry.Properties["objectSid"].Value is byte[] bytes ? new SecurityIdentifier(bytes, 0).Value : null;
        if (string.IsNullOrWhiteSpace(expectedSid) || sid != expectedSid) throw new InvalidOperationException("AD identity changed.");
        var uac = entry.Properties["userAccountControl"].Value is int value ? value : 0;
        if ((uac & 2) != 0) throw new InvalidOperationException("AD account is disabled.");
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.Invoke("SetPassword", newPassword);
        // Always push the unlock, regardless of the lock state read from AD.
        // Commit independently so a password-expiration permission failure cannot suppress it.
        var warnings = new List<string>();
        // Diagnostics are constructed only from numeric codes and fixed labels. Do not include
        // exception messages, which could contain data supplied to the password API.
        string Failure(string step, Exception error)
        {
            var cause = error.GetBaseException();
            var code = unchecked((uint)cause.HResult);
            var extended = cause is DirectoryServicesCOMException ds ? $", AD code {ds.ExtendedError}" : "";
            var advice = code is 0x80070005 or 0x80072098
                ? " Check the signed-in SU account's delegated write permission for this attribute."
                : " Check AD connectivity and the indicated attribute's write permissions.";
            return $"{step} failed on {server} (0x{code:X8}{extended}).{advice}";
        }
        void WriteInteger(string attribute, int attributeValue)
        {
            using var update = Open(targetPath);
            // Match .NET AccountManagement's ADSI integer-write path (not boxed Int64).
            update.Properties[attribute].Value = attributeValue;
            InventoryManager.Core.Tickets.TicketRequirement.Require();
            update.CommitChanges();
        }
        try
        {
            WriteInteger("lockoutTime", 0);
        }
        catch (Exception ex) { warnings.Add(Failure("Unlock (lockoutTime)", ex)); }
        if (mustChangeAtNextLogon)
        {
            try
            {
                // A fresh entry avoids retrying a failed pending unlock write.
                using var changeEntry = Open(targetPath);
                changeEntry.RefreshCache(["userAccountControl"]);
                var currentUac = Convert.ToInt32(changeEntry.Properties["userAccountControl"].Value);
                if ((currentUac & 0x10000) != 0)
                {
                    changeEntry.Properties["userAccountControl"].Value = currentUac & ~0x10000;
                    InventoryManager.Core.Tickets.TicketRequirement.Require();
                    changeEntry.CommitChanges();
                }
                changeEntry.Properties["pwdLastSet"].Value = 0;
                InventoryManager.Core.Tickets.TicketRequirement.Require();
                changeEntry.CommitChanges();
            }
            catch (Exception ex) { warnings.Add(Failure("Change at next logon (pwdLastSet / userAccountControl)", ex)); }
        }
        try
        {
            // A base search reads AD large integers as Int64 rather than ADSI COM wrappers.
            using var verifyEntry = Open(targetPath);
            using var verify = new DirectorySearcher(verifyEntry)
            {
                Filter = "(objectClass=user)", SearchScope = SearchScope.Base,
                ClientTimeout = TimeSpan.FromSeconds(15), ServerTimeLimit = TimeSpan.FromSeconds(15),
            };
            verify.PropertiesToLoad.Add("lockoutTime");
            verify.PropertiesToLoad.Add("pwdLastSet");
            verify.PropertiesToLoad.Add("userAccountControl");
            var readback = verify.FindOne();
            bool IsZero(string attribute) => readback is not null && readback.Properties[attribute].Count > 0
                && Convert.ToInt64(readback.Properties[attribute][0]) == 0;
            var unlocked = IsZero("lockoutTime");
            var neverExpiresCleared = readback is not null && readback.Properties["userAccountControl"].Count > 0
                && (Convert.ToInt32(readback.Properties["userAccountControl"][0]) & 0x10000) == 0;
            var applied = mustChangeAtNextLogon && IsZero("pwdLastSet") && neverExpiresCleared;
            if (!unlocked || (mustChangeAtNextLogon && !applied))
                warnings.Add("Unlock/change-at-next-logon could not both be verified. Check the account in AD before handing over the password.");
            return new(unlocked, applied, warnings.Count == 0 ? null
                : "Password was reset. " + string.Join(" ", warnings) + " Resetting again is not required.");
        }
        catch (Exception ex)
        {
            warnings.Add(Failure("Readback verification", ex));
            return new(false, false, "Password was reset. " + string.Join(" ", warnings)
                + " Check the account in AD; resetting again is not required.");
        }
    }

    public string ForceUnlockUser(string identity, string expectedSid)
    {
        if (_credentials is null) throw new InvalidOperationException("Explicit SU credentials required.");
        using var located = RequireEntry(identity, "user");
        var server = located.Options?.GetCurrentServerName();
        if (string.IsNullOrWhiteSpace(server)) throw new InvalidOperationException("Could not identify the AD server.");
        var dn = located.Properties["distinguishedName"].Value?.ToString()
            ?? throw new InvalidOperationException("Could not identify the AD account.");
        var path = $"LDAP://{server}/{EscapeAdsiPath(dn)}";
        using var entry = Open(path);
        var sid = entry.Properties["objectSid"].Value is byte[] bytes ? new SecurityIdentifier(bytes, 0).Value : null;
        if (string.IsNullOrWhiteSpace(expectedSid) || sid != expectedSid) throw new InvalidOperationException("AD identity changed; reload the person.");
        if ((Convert.ToInt32(entry.Properties["userAccountControl"].Value) & 2) != 0)
            throw new InvalidOperationException("This account is disabled. Unlock does not enable an account.");
        // Always write, including when the initial state is already unlocked.
        entry.Properties["lockoutTime"].Value = 0;
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
        using var verifyEntry = Open(path);
        using var verify = new DirectorySearcher(verifyEntry)
        {
            Filter = "(objectClass=user)", SearchScope = SearchScope.Base,
            ClientTimeout = TimeSpan.FromSeconds(15), ServerTimeLimit = TimeSpan.FromSeconds(15),
        };
        verify.PropertiesToLoad.Add("lockoutTime");
        verify.PropertiesToLoad.Add("objectSid");
        var result = verify.FindOne();
        if (result is null || result.Properties["lockoutTime"].Count == 0
            || Convert.ToInt64(result.Properties["lockoutTime"][0]) != 0
            || result.Properties["objectSid"].Count == 0
            || new SecurityIdentifier((byte[])result.Properties["objectSid"][0], 0).Value != expectedSid)
            throw new InvalidOperationException($"Unlock was sent to {server}, but readback did not confirm it. The account may have relocked; check AD before retrying.");
        return server;
    }

    public bool SupportsExchangeSchema()
    {
        try
        {
            using var rootDse = new DirectoryEntry("LDAP://RootDSE");
            var schemaNc = rootDse.Properties["schemaNamingContext"].Value?.ToString();
            if (schemaNc is null)
            {
                return false;
            }
            using var schemaRoot = Open($"LDAP://{schemaNc}");
            using var searcher = new DirectorySearcher(schemaRoot)
            {
                Filter = "(ldapDisplayName=msExchHideFromAddressLists)",
            };
            return searcher.FindOne() is not null;
        }
        catch
        {
            return false;
        }
    }

    public void SetUserHiddenFromAddressLists(string identity, bool hidden)
    {
        using var entry = RequireEntry(identity, "user");
        entry.Properties["msExchHideFromAddressLists"].Value = hidden;
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
    }

    public int GetUserPrimaryGroupId(string identity)
    {
        using var entry = RequireEntry(identity, "user");
        return entry.Properties["primaryGroupID"].Value is int rid ? rid
            : throw new InvalidOperationException("AD did not return the user's primary group ID.");
    }

    public IReadOnlyList<string> GetUserGroupDistinguishedNames(string identity)
    {
        using var entry = RequireEntry(identity, "user");
        var values = entry.Properties["memberOf"];
        var result = new List<string>();
        foreach (var value in values)
        {
            if (value?.ToString() is { } dn)
            {
                result.Add(dn);
            }
        }
        return result;
    }

    public void RemoveUserFromGroup(string identity, string groupDistinguishedName)
    {
        using var user = RequireEntry(identity, "user");
        var server = user.Options?.GetCurrentServerName()
            ?? throw new InvalidOperationException("Could not determine the AD server for group removal.");
        using var group = Open($"LDAP://{server}/{EscapeAdsiPath(groupDistinguishedName)}");
        group.Properties["member"].Remove(user.Properties["distinguishedName"].Value);
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        group.CommitChanges();
    }

    public bool OrganizationalUnitExists(string organizationalUnitDn)
    {
        try
        {
            using var entry = Open($"LDAP://{organizationalUnitDn}");
            var objectClass = entry.Properties["objectClass"];
            foreach (var value in objectClass)
            {
                if (string.Equals(value?.ToString(), "organizationalUnit", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    // ---- Computers ----

    public AdComputerInfo? GetComputer(string identity)
    {
        using var entry = FindEntry(identity, "computer");
        entry?.RefreshCache(["name", "distinguishedName", "userAccountControl", "description"]);
        return entry is null ? null : MapComputer(entry);
    }

    public void SetComputerEnabled(string identity, bool enabled)
    {
        using var entry = RequireEntry(identity, "computer");
        var uac = entry.Properties["userAccountControl"].Value is int existingUac ? existingUac : 0x1000;
        uac = enabled ? uac & ~0x2 : uac | 0x2;
        entry.Properties["userAccountControl"].Value = uac;
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
    }

    public void SetComputerDescription(string identity, string? description) =>
        SetOrClearAttribute(identity, "computer", "description", description);

    public void MoveComputer(string identity, string targetOrganizationalUnitDn)
    {
        using var entry = RequireEntry(identity, "computer");
        using var newParent = Open($"LDAP://{_computerDomainController.Value}/{EscapeAdsiPath(targetOrganizationalUnitDn)}");
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.MoveTo(newParent);
    }

    // ---- Groups / OUs ----

    public string? GetGroupSid(string groupName)
    {
        using var entry = FindEntry(groupName, "group");
        if (entry?.Properties["objectSid"].Value is not byte[] sidBytes)
        {
            return null;
        }
        return new SecurityIdentifier(sidBytes, 0).Value;
    }

    /// <summary>
    /// SIDs of every group the named group is a member of TRANSITIVELY (its parent groups up the
    /// whole nesting chain), never including the group itself. Closes the privilege-nesting
    /// bypass a direct SID/RID check on the target group alone would miss: an ordinary-looking
    /// group that is itself a member of Domain Admins (directly or several levels up) confers
    /// Domain Admin, yet its own SID is not a privileged RID. Uses AD's LDAP_MATCHING_RULE_IN_CHAIN
    /// ("member:1.2.840.113556.1.4.1941:") so the whole chain is evaluated by the DC in one query.
    /// Best-effort: returns an empty list (never throws) if the group has no parents or can't be
    /// resolved, so a transient AD hiccup can never block an ordinary group grant - the direct
    /// check on the target group stays the primary, fail-closed gate.
    /// </summary>
    public IReadOnlyList<string> GetGroupParentGroupSids(string groupName)
    {
        var result = new List<string>();
        try
        {
            using var group = FindEntry(groupName, "group");
            var dn = group?.Properties["distinguishedName"].Value?.ToString();
            if (string.IsNullOrEmpty(dn))
            {
                return result;
            }
            using var root = OpenRoot();
            using var searcher = new DirectorySearcher(root)
            {
                Filter = $"(&(objectClass=group)(member:1.2.840.113556.1.4.1941:={EscapeLdapFilterValue(dn)}))",
                PageSize = 1000,
            };
            searcher.PropertiesToLoad.Add("objectSid");
            using var found = searcher.FindAll();
            foreach (SearchResult r in found)
            {
                if (r.Properties["objectSid"].Count > 0 && r.Properties["objectSid"][0] is byte[] sidBytes)
                {
                    result.Add(new SecurityIdentifier(sidBytes, 0).Value);
                }
            }
        }
        catch
        {
            // Supplemental defense-in-depth only - swallow and fall back to the direct check.
        }
        return result;
    }

    public IReadOnlyList<string> ListPrivilegedUserSamAccountNames(string? domainSid)
    {
        using var root = OpenRoot();
        var groupDns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sid in PrivilegedGroupPolicy.GetPrivilegedGroupSids(domainSid))
        {
            var sidBytes = new byte[new SecurityIdentifier(sid).BinaryLength];
            new SecurityIdentifier(sid).GetBinaryForm(sidBytes, 0);
            var sidFilter = string.Concat(sidBytes.Select(b => $"\\{b:x2}"));
            using var searcher = new DirectorySearcher(root) { Filter = $"(&(objectClass=group)(objectSid={sidFilter}))" };
            searcher.PropertiesToLoad.Add("distinguishedName");
            if (searcher.FindOne() is { } found)
            {
                groupDns.Add(GetProp(found, "distinguishedName"));
            }
        }
        foreach (var name in PrivilegedGroupPolicy.PrivilegedGroupNames)
        {
            using var group = FindEntry(name, "group");
            if (group?.Properties["distinguishedName"].Value?.ToString() is { Length: > 0 } dn)
            {
                groupDns.Add(dn);
            }
        }

        // memberOf-in-chain covers direct and nested membership; primaryGroupID covers the rare
        // account whose primary group was switched to a privileged domain group (that membership
        // never appears in member/memberOf).
        var clauses = groupDns.Select(dn => $"(memberOf:1.2.840.113556.1.4.1941:={EscapeLdapFilterValue(dn)})").ToList();
        if (!string.IsNullOrWhiteSpace(domainSid))
        {
            clauses.AddRange(PrivilegedGroupPolicy.PrivilegedGroupRids.Select(rid => $"(primaryGroupID={rid})"));
        }
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (clauses.Count == 0)
        {
            return result.ToList();
        }
        using (var userSearcher = new DirectorySearcher(root)
        {
            Filter = $"(&(objectClass=user)(objectCategory=person)(|{string.Concat(clauses)}))",
            PageSize = 1000,
        })
        {
            userSearcher.PropertiesToLoad.Add("sAMAccountName");
            using var found = userSearcher.FindAll();
            foreach (SearchResult r in found)
            {
                result.Add(GetProp(r, "sAMAccountName"));
            }
        }
        result.Remove("");
        return result.ToList();
    }

    /// <summary>A blank/whitespace term lists every group in the domain (no name filter at all,
    /// rather than relying on an empty-substring wildcard) - GroupPickerDialog uses this to load
    /// the full picklist once up front instead of requiring a search term before showing anything.</summary>
    public IReadOnlyList<AdGroupSummary> SearchGroupsByName(string term)
    {
        var trimmed = term.Trim();
        var filter = string.IsNullOrEmpty(trimmed)
            ? "(objectClass=group)"
            : $"(&(objectClass=group)(name=*{EscapeLdapFilterValue(trimmed)}*))";
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root)
        {
            Filter = filter,
            PageSize = 1000,
        };
        searcher.PropertiesToLoad.Add("name");
        searcher.PropertiesToLoad.Add("distinguishedName");
        searcher.PropertiesToLoad.Add("objectSid");
        var results = new List<AdGroupSummary>();
        searcher.PropertiesToLoad.Add("groupType");
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            results.Add(new AdGroupSummary(GetProp(result, "name"), GetProp(result, "distinguishedName"), GetSidProp(result, "objectSid"))
            {
                IsSecurityGroup = result.Properties["groupType"].Count > 0
                    ? (Convert.ToInt64(result.Properties["groupType"][0]) & 0x80000000L) != 0 : null,
            });
        }
        return results;
    }

    /// <summary>Like GetProp, but for a binary objectSid attribute - returns the SID's string form
    /// (e.g. "S-1-5-21-...-512") or null if the property is missing/not a byte array.</summary>
    private static string? GetSidProp(SearchResult result, string name) =>
        result.Properties[name].Count > 0 && result.Properties[name][0] is byte[] sidBytes
            ? new SecurityIdentifier(sidBytes, 0).Value
            : null;

    public IReadOnlyList<AdOrganizationalUnitInfo> ListOrganizationalUnits()
    {
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root) { Filter = "(objectClass=organizationalUnit)", PageSize = 1000 };
        searcher.PropertiesToLoad.Add("name");
        searcher.PropertiesToLoad.Add("distinguishedName");
        var results = new List<AdOrganizationalUnitInfo>();
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            results.Add(new AdOrganizationalUnitInfo(GetProp(result, "name"), GetProp(result, "distinguishedName")));
        }
        return results;
    }

    public IReadOnlyList<AdUserMatchInfo> ListAllUsers()
    {
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root)
        {
            Filter = "(&(objectClass=user)(objectCategory=person))",
            PageSize = 1000,
        };
        foreach (var prop in new[] { "sAMAccountName", "givenName", "sn", "userAccountControl" })
        {
            searcher.PropertiesToLoad.Add(prop);
        }
        var results = new List<AdUserMatchInfo>();
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            var uac = result.Properties["userAccountControl"].Count > 0 ? (int)result.Properties["userAccountControl"][0] : 0;
            results.Add(new AdUserMatchInfo(GetProp(result, "sAMAccountName"), GetProp(result, "givenName"), GetProp(result, "sn"), (uac & 0x2) == 0));
        }
        return results;
    }

    public IReadOnlyList<AdPersonInfo> ListAllPeople()
    {
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root)
        {
            Filter = "(&(objectClass=user)(objectCategory=person))",
            PageSize = 1000,
        };
        foreach (var prop in new[]
        {
            "sAMAccountName", "givenName", "sn", "displayName", "userAccountControl", "title", "department",
            "physicalDeliveryOfficeName", "description", "distinguishedName", "mail", "manager", "whenCreated", "lastLogonTimestamp",
        })
        {
            searcher.PropertiesToLoad.Add(prop);
        }
        var results = new List<AdPersonInfo>();
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            var uac = result.Properties["userAccountControl"].Count > 0 ? (int)result.Properties["userAccountControl"][0] : 0;
            DateTime? created = result.Properties["whenCreated"].Count > 0 && result.Properties["whenCreated"][0] is DateTime c ? c.ToLocalTime() : null;
            DateTime? lastLogon = null;
            if (result.Properties["lastLogonTimestamp"].Count > 0 && result.Properties["lastLogonTimestamp"][0] is long ft && ft > 0)
            {
                try { lastLogon = DateTime.FromFileTimeUtc(ft).ToLocalTime(); } catch (ArgumentOutOfRangeException) { }
            }
            var manager = GetProp(result, "manager");
            var person = new AdPersonInfo(
                GetProp(result, "sAMAccountName"), GetProp(result, "givenName"), GetProp(result, "sn"), GetProp(result, "displayName"),
                (uac & 0x2) == 0, GetProp(result, "title"), GetProp(result, "department"), GetProp(result, "physicalDeliveryOfficeName"),
                GetProp(result, "description"), GetProp(result, "distinguishedName"), GetProp(result, "mail"),
                manager.Length == 0 ? null : manager, created, lastLogon);
            if (PeopleView.IncludeInAdPeoplePull(person)) { results.Add(person); }
        }
        return results;
    }

    public IReadOnlyList<AdComputerMatchInfo> ListComputersInOu(string organizationalUnitDn)
    {
        using var ouRoot = Open($"LDAP://{organizationalUnitDn}");
        using var searcher = new DirectorySearcher(ouRoot)
        {
            Filter = "(objectClass=computer)",
            PageSize = 1000,
        };
        foreach (var prop in new[] { "name", "distinguishedName", "userAccountControl" })
        {
            searcher.PropertiesToLoad.Add(prop);
        }
        var results = new List<AdComputerMatchInfo>();
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            var uac = result.Properties["userAccountControl"].Count > 0 ? (int)result.Properties["userAccountControl"][0] : 0;
            results.Add(new AdComputerMatchInfo(GetProp(result, "name"), GetProp(result, "distinguishedName"), (uac & 0x2) == 0));
        }
        return results;
    }

    public IReadOnlyList<AdUserChangeInfo> GetRecentlyChangedUsers(int days)
    {
        var cutoff = DateTime.UtcNow.AddDays(-days).ToString("yyyyMMddHHmmss.0Z");
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root)
        {
            Filter = $"(&(objectClass=user)(objectCategory=person)(whenChanged>={cutoff}))",
            PageSize = 1000,
        };
        foreach (var prop in new[] { "givenName", "sn", "userAccountControl", "whenChanged", "whenCreated" })
        {
            searcher.PropertiesToLoad.Add(prop);
        }
        var results = new List<AdUserChangeInfo>();
        using var found = searcher.FindAll();
        foreach (SearchResult result in found)
        {
            var uac = result.Properties["userAccountControl"].Count > 0 ? (int)result.Properties["userAccountControl"][0] : 0;
            var whenChanged = result.Properties["whenChanged"].Count > 0 ? (DateTime?)result.Properties["whenChanged"][0] : null;
            var whenCreated = result.Properties["whenCreated"].Count > 0 ? (DateTime?)result.Properties["whenCreated"][0] : null;
            results.Add(new AdUserChangeInfo(GetProp(result, "givenName"), GetProp(result, "sn"), (uac & 0x2) == 0, whenChanged, whenCreated));
        }
        return results.OrderByDescending(u => u.WhenChanged).ToList();
    }

    public bool SamAccountNameExists(string samAccountName)
    {
        using var root = OpenRoot();
        using var searcher = new DirectorySearcher(root) { Filter = $"(sAMAccountName={EscapeLdapFilterValue(samAccountName)})" };
        return searcher.FindOne() is not null;
    }

    // ---- Helpers ----

    /// <summary>
    /// Security note: this deliberately NEVER treats <paramref name="identity"/> as a bind target,
    /// even if it happens to be shaped like a distinguished name - it always resolves through an
    /// escaped LDAP search instead. An earlier version short-circuited to a direct
    /// `Open($"LDAP://{identity}")` bind whenever the string merely looked like a DN (contained
    /// "DC=" and "="), which meant a Username field value that was never actually validated -
    /// reachable via CSV import (no format check on that column) or a hand-edited shared
    /// inventory.json - could silently redirect every AD action here (Transfer, Offboard, Check
    /// AD, Match User) onto an attacker-chosen object instead of the intended user. The one
    /// legitimate "I already have a trusted DN" case (resolving a Manager's DN, itself fetched
    /// from a real prior AD read) now goes through the separate, explicitly-named
    /// GetUserByDistinguishedName instead, so there is no ambiguous path left for untrusted data
    /// to reach a raw bind.
    /// </summary>
    // ---- Copy User Permissions ----

    public string? GetUserSid(string identity)
    {
        using var entry = FindEntry(identity, "user");
        return entry?.Properties["objectSid"].Value is byte[] sidBytes
            ? new SecurityIdentifier(sidBytes, 0).Value
            : null;
    }

    public AdGroupInfo? GetGroupByDistinguishedName(string groupDistinguishedName)
    {
        try
        {
            using var entry = Open($"LDAP://{EscapeAdsiPath(groupDistinguishedName)}");
            string Get(string prop) => entry.Properties[prop].Value?.ToString() ?? "";
            var sid = entry.Properties["objectSid"].Value is byte[] sidBytes ? new SecurityIdentifier(sidBytes, 0).Value : null;
            // groupType bit flags: 0x80000000 = security-enabled; 0x2 global, 0x4 domain local, 0x8 universal.
            var groupType = entry.Properties["groupType"].Value is int gt ? gt : 0;
            var scope = (groupType & 0x8) != 0 ? "Universal" : (groupType & 0x4) != 0 ? "DomainLocal" : "Global";
            return new AdGroupInfo(Get("sAMAccountName"), Get("name"), Get("distinguishedName"), sid,
                IsSecurityGroup: (groupType & unchecked((int)0x80000000)) != 0, scope) { Mail = Get("mail") };
        }
        catch
        {
            return null;
        }
    }

    public void AddUserToGroupByDistinguishedName(string identity, string groupDistinguishedName)
    {
        using var user = RequireEntry(identity, "user");
        using var group = Open($"LDAP://{EscapeAdsiPath(groupDistinguishedName)}");
        group.Properties["member"].Add(user.Properties["distinguishedName"].Value);
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        group.CommitChanges();
    }

    public bool HasOnboardingMembership(AdUserInfo user, AdGroupInfo group)
    {
        using var entry = Open($"LDAP://{_computerDomainController.Value}/{EscapeAdsiPath(group.DistinguishedName)}");
        return HasDirectMember(entry, user.DistinguishedName, group.Sid);
    }

    public void AddOnboardingMembership(AdUserInfo user, string? userSid, AdGroupInfo group, AdCredentialContext? alternate)
    {
        var server = _computerDomainController.Value;
        using var target = Open($"LDAP://{server}/{EscapeAdsiPath(user.DistinguishedName)}");
        if (target.Properties["objectSid"].Value is not byte[] userBytes || new SecurityIdentifier(userBytes, 0).Value != userSid)
            throw new InvalidOperationException("The onboarding account identity changed. Review the queued user.");
        var path = $"LDAP://{server}/{EscapeAdsiPath(group.DistinguishedName)}";
        if (alternate is not null && (string.IsNullOrWhiteSpace(alternate.Username) || string.IsNullOrEmpty(alternate.ToNetworkCredential().Password)))
            throw new InvalidOperationException("Enter the delegated account and its password.");
        using var entry = alternate is null ? Open(path) : new DirectoryEntry(path, alternate.Username,
            alternate.ToNetworkCredential().Password, AuthenticationTypes.Secure | AuthenticationTypes.Signing | AuthenticationTypes.Sealing);
        if (!entry.SchemaClassName.Equals("group", StringComparison.OrdinalIgnoreCase) ||
            entry.Properties["objectSid"].Value is not byte[] bytes || new SecurityIdentifier(bytes, 0).Value != group.Sid)
            throw new InvalidOperationException("The selected group identity changed. Review the queued group.");
        Tickets.TicketRequirement.Require();
        entry.Properties["member"].Add(user.DistinguishedName);
        entry.CommitChanges();
    }

    /// <summary>ADSI treats "/" in an LDAP:// path as a separator, so a DN containing one (legal in
    /// a CN, e.g. "CN=HR/Payroll,...") must have it escaped before binding.</summary>
    private static string EscapeAdsiPath(string distinguishedName) => distinguishedName.Replace("/", "\\/");

    private DirectoryEntry? FindEntry(string identity, string objectClass)
    {
        using var root = objectClass == "computer" ? Open($"LDAP://{_computerDomainController.Value}") : OpenRoot();
        var safeIdentity = EscapeLdapFilterValue(identity);
        // Computer objects' sAMAccountName always carries a trailing "$" (e.g. "LAB-HQ-L04$" for a
        // computer literally named "LAB-HQ-L04") - matching on the plain "name" attribute instead
        // is what lets a bare device name like the PowerShell ActiveDirectory module's own
        // Get-ADComputer -Identity resolve without the caller needing to know about the "$".
        var identityFilter = objectClass == "computer"
            ? $"(|(name={safeIdentity})(sAMAccountName={safeIdentity}$))"
            : $"(sAMAccountName={safeIdentity})";
        using var searcher = new DirectorySearcher(root)
        {
            Filter = $"(&(objectClass={objectClass}){identityFilter})",
        };
        searcher.PropertiesToLoad.Add("distinguishedName");
        var result = searcher.FindOne();
        return result?.GetDirectoryEntry();
    }

    private DirectoryEntry RequireEntry(string identity, string objectClass) =>
        FindEntry(identity, objectClass) ?? throw new InvalidOperationException($"'{identity}' ({objectClass}) was not found in Active Directory.");

    public IReadOnlyList<AdAttributeInfo> GetUserAttributes(string identity)
    {
        if (_credentials is null) throw new InvalidOperationException("Sign in with SU credentials to read AD attributes.");
        if (string.IsNullOrWhiteSpace(identity)) throw new ArgumentException("This person has no linked AD username.");
        using var entry = RequireEntry(identity, "user");
        using var searcher = new DirectorySearcher(entry)
        {
            Filter = "(objectClass=user)", SearchScope = SearchScope.Base,
            ClientTimeout = TimeSpan.FromSeconds(30), ServerTimeLimit = TimeSpan.FromSeconds(30),
        };
        searcher.PropertiesToLoad.AddRange(["*", "allowedAttributes", "canonicalName", "msDS-User-Account-Control-Computed", "msDS-UserPasswordExpiryTimeComputed"]);
        var result = searcher.FindOne() ?? throw new InvalidOperationException("The AD user could not be read.");
        var names = new HashSet<string>(result.Properties.PropertyNames.Cast<string>(), StringComparer.OrdinalIgnoreCase);
        if (result.Properties.Contains("allowedAttributes"))
        {
            foreach (var name in result.Properties["allowedAttributes"].Cast<object>().Select(v => v.ToString()))
            {
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
        }
        var attributes = new List<AdAttributeInfo>();
        foreach (var name in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var values = result.Properties.Contains(name)
                ? result.Properties[name].Cast<object>().Select(v => AdAttributeFormatter.Format(name, v)).ToArray()
                : Array.Empty<string>();
            attributes.Add(new(name, values));
        }
        return attributes;
    }

    private void SetOrClearAttribute(string identity, string objectClass, string attribute, string? value)
    {
        using var entry = RequireEntry(identity, objectClass);
        if (string.IsNullOrEmpty(value))
        {
            if (entry.Properties.Contains(attribute))
            {
                entry.Properties[attribute].Clear();
            }
        }
        else
        {
            entry.Properties[attribute].Value = value;
        }
        InventoryManager.Core.Tickets.TicketRequirement.Require();
        entry.CommitChanges();
    }

    private static AdUserInfo MapUser(DirectoryEntry entry)
    {
        string Get(string prop) => entry.Properties[prop].Value?.ToString() ?? "";
        var uac = entry.Properties["userAccountControl"].Value is int i ? i : 0;
        var managerDn = Get("manager");
        return new AdUserInfo(
            SamAccountName: Get("sAMAccountName"),
            DistinguishedName: Get("distinguishedName"),
            GivenName: Get("givenName"),
            Surname: Get("sn"),
            Enabled: (uac & 0x2) == 0,
            ManagerDistinguishedName: string.IsNullOrEmpty(managerDn) ? null : managerDn,
            Description: Get("description"),
            Office: Get("physicalDeliveryOfficeName"),
            Info: Get("info")) { UserPrincipalName = Get("userPrincipalName"), EmailAddress = Get("mail"), PasswordNeverExpires = (uac & 0x10000) != 0 };
    }

    private static AdComputerInfo MapComputer(DirectoryEntry entry)
    {
        string Get(string prop) => entry.Properties[prop].Value?.ToString() ?? "";
        var uac = entry.Properties["userAccountControl"].Value is int i ? i : 0;
        return new AdComputerInfo(
            Name: Get("name"),
            DistinguishedName: Get("distinguishedName"),
            Enabled: (uac & 0x2) == 0,
            Description: Get("description"));
    }

    private static string GetProp(SearchResult result, string name) =>
        result.Properties[name].Count > 0 ? result.Properties[name][0]?.ToString() ?? "" : "";

    /// <summary>Escapes an LDAP search filter value per RFC 4515 - never build a filter by
    /// direct string concatenation of user/AD-sourced input without this.</summary>
    private static string EscapeLdapFilterValue(string value) => value
        .Replace("\\", "\\5c")
        .Replace("*", "\\2a")
        .Replace("(", "\\28")
        .Replace(")", "\\29")
        .Replace("\0", "\\00");

    /// <summary>Escapes a DN component (the part after "CN=") per RFC 4514.</summary>
    private static string EscapeDnComponent(string value)
    {
        var escaped = value
            .Replace("\\", "\\\\")
            .Replace(",", "\\,")
            .Replace("+", "\\+")
            .Replace("\"", "\\\"")
            .Replace("<", "\\<")
            .Replace(">", "\\>")
            .Replace(";", "\\;")
            .Replace("\0", "\\00");
        // RFC 4514: a leading '#' or space, and a trailing space, must also be escaped or the
        // RDN is malformed - e.g. a display name like "#Ops" or one with stray edge whitespace.
        if (escaped.StartsWith(' ') || escaped.StartsWith('#'))
        {
            escaped = "\\" + escaped;
        }
        if (escaped.EndsWith(' '))
        {
            escaped = escaped[..^1] + "\\ ";
        }
        return escaped;
    }
}


