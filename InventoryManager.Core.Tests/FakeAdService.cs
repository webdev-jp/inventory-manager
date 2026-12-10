using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tests;

/// <summary>
/// In-memory stand-in for a domain, used to unit-test OnboardingService (and later Transfer/
/// Offboarding) without ever touching real AD. Deliberately minimal - only what those services
/// actually call.
/// </summary>
public sealed class FakeAdService : IAdService
{
    public List<(UserReactivationSnapshot Target,ReturnGroup Group)> ReturnGroupRestoreCalls{get;}=[];
    public string RestoreReturningUserGroup(UserReactivationSnapshot expected,ReturnGroup group)
    {
        ReturnGroupRestoreCalls.Add((expected,group));
        if(GetUserSid(expected.Identity.Username)!=expected.Identity.Sid||GroupsByDn.GetValueOrDefault(group.DistinguishedName)?.Sid!=group.Sid)throw new InvalidOperationException("Identity changed");
        if(!GetUserGroupDistinguishedNames(expected.Identity.Username).Contains(group.DistinguishedName))AddUserToGroupByDistinguishedName(expected.Identity.Username,group.DistinguishedName);
        return expected.Identity.Server;
    }
    public void ClearReturningUserExpiration(string username,string expectedSid)
    {if(GetUserSid(username)!=expectedSid)throw new InvalidOperationException("Identity changed");}
    public Dictionary<string,UserReactivationSnapshot> ReactivationSnapshots {get;}=new(StringComparer.OrdinalIgnoreCase);
    public List<(UserReactivationSnapshot Target,string Ou,bool Unlock)> ReactivationCalls {get;}=[];
    public Func<UserReactivationSnapshot,string,bool,UserReactivationSnapshot>? ReactivationOverride {get;set;}
    public UserReactivationSnapshot GetUserReactivationSnapshot(string username)=>ReactivationSnapshots[username];
    public UserReactivationSnapshot ReactivateUser(UserReactivationSnapshot expected,string destinationOu,bool unlock)
    {
        ReactivationCalls.Add((expected,destinationOu,unlock));
        var parent=destinationOu.Length>0?destinationOu:expected.ParentDn;
        var result=ReactivationOverride?.Invoke(expected,destinationOu,unlock)??expected with{
            Enabled=true,ParentDn=parent,LockoutTime=unlock?0:expected.LockoutTime,
            Identity=expected.Identity with{DistinguishedName="CN=Jane Doe,"+parent}};
        ReactivationSnapshots[expected.Identity.Username]=result;
        if(Users.TryGetValue(expected.Identity.Username,out var user))Users[expected.Identity.Username]=user with{Enabled=result.Enabled,DistinguishedName=result.Identity.DistinguishedName};
        return result;
    }
    public List<(string Identity, string Sid)> UnlockCalls { get; } = [];
    public Func<string, string, string>? UnlockOverride { get; set; }
    public string ForceUnlockUser(string identity, string expectedSid)
    {
        UnlockCalls.Add((identity, expectedSid));
        return UnlockOverride?.Invoke(identity, expectedSid) ?? "dc.example.local";
    }
    public AdPasswordPolicy NewUserPasswordPolicy { get; set; } = new(0, false);
    public AdPasswordPolicy GetNewUserPasswordPolicy() => NewUserPasswordPolicy;
    public AdCredentialContext? Credentials { get; set; }
    public Dictionary<string,UserNameSnapshot> NameSnapshots {get;}=new(StringComparer.OrdinalIgnoreCase);
    public List<(UserNameSnapshot Snapshot,UserNameValues Values)> NameChangeCalls {get;}=[];
    public Func<UserNameSnapshot,UserNameValues,UserNameSnapshot>? NameChangeOverride {get;set;}
    public UserNameSnapshot GetUserNameSnapshot(string username)=>NameSnapshots[username];
    public UserNameSnapshot ChangeUserNames(UserNameSnapshot snapshot,UserNameValues values)
    {
        NameChangeCalls.Add((snapshot,values));var result=NameChangeOverride?.Invoke(snapshot,values)??snapshot with{Names=values};NameSnapshots[snapshot.Username]=result;return result;
    }
    public Dictionary<string, AdUserInfo> Users { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, IReadOnlyList<AdAttributeInfo>> UserAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<AdAttributeInfo> GetUserAttributes(string identity) => UserAttributes.GetValueOrDefault(identity) ?? [];
    public Dictionary<string, AdComputerInfo> Computers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> GroupSids { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> GroupMemberships { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? DomainSid { get; set; } = "S-1-5-21-1-2-3";
    public string? DomainNetBiosName { get; set; } = "TESTDOM";
    public List<string> CreateUserCalls { get; } = [];
    /// <summary>Captures the last CreateUser call's provenance-marker attribute/value, so a test
    /// can actually assert the marker was passed through - the real AdService writes this to a
    /// real LDAP attribute (see OnboardingMarker), which a fake in-memory user has no equivalent
    /// field for.</summary>
    public (string Attribute, string Value)? LastProvenanceMarker { get; private set; }
    /// <summary>Captures the full last CreateUser request so a test can assert on fields
    /// (JobTitle/Department/Company/LogonScript) that AdUserInfo itself has no equivalent property
    /// for - same rationale as LastProvenanceMarker above.</summary>
    public NewAdUserRequest? LastCreateUserRequest { get; private set; }
    public List<(string Identity, string Group)> AddToGroupCalls { get; } = [];
    public List<(string Identity, string? Description)> ComputerDescriptionCalls { get; } = [];
    public Func<string, string, string, bool>? ValidateCredentialsOverride { get; set; }
    public Func<string, string, string, bool>? IsUserInGroupOverride { get; set; }

    // ---- Phase 5 (Offboarding) additions ----
    public Dictionary<string, List<string>> GroupDnsByUser { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ResetPasswords { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ExistingOrganizationalUnits { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ExchangeSchemaSupported { get; set; } = true;
    public Dictionary<string, bool> HiddenFromAddressLists { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> GroupsThatFailToRemove { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, AddUserToGroup throws for this exact group name - simulates a real AD
    /// failure (e.g. insufficient rights) independent of the privileged-group deny-list.</summary>
    public HashSet<string> GroupsThatFailToAdd { get; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- AD Sync / Check AD additions ----
    public List<AdUserMatchInfo> AllUsers { get; } = [];
    public Dictionary<string, List<AdComputerMatchInfo>> ComputersByOu { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<AdUserChangeInfo> RecentlyChangedUsers { get; } = [];

    public IReadOnlyList<AdUserMatchInfo> ListAllUsers() => AllUsers;
    public List<AdPersonInfo> AllPeople { get; } = [];
    public IReadOnlyList<AdPersonInfo> ListAllPeople() => AllPeople;

    // ---- Protected-account additions ----
    public HashSet<string> PrivilegedUsers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FailPrivilegedLookup { get; set; }

    public IReadOnlyList<string> ListPrivilegedUserSamAccountNames(string? domainSid) =>
        FailPrivilegedLookup ? throw new InvalidOperationException("AD unavailable") : PrivilegedUsers.ToList();

    public IReadOnlyList<AdComputerMatchInfo> ListComputersInOu(string organizationalUnitDn) =>
        ComputersByOu.TryGetValue(organizationalUnitDn, out var list) ? list : [];

    public IReadOnlyList<AdUserChangeInfo> GetRecentlyChangedUsers(int days) => RecentlyChangedUsers;

    public bool ValidateCredentials(string domain, string username, string password) =>
        ValidateCredentialsOverride?.Invoke(domain, username, password) ?? false;

    public bool IsUserInGroupTransitive(string domain, string username, string groupName) =>
        IsUserInGroupOverride?.Invoke(domain, username, groupName) ?? false;

    public string? GetDomainNetBiosName() => DomainNetBiosName;

    public string? GetDomainSid() => DomainSid;

    public AdUserInfo? GetUser(string identity) => Users.GetValueOrDefault(identity);

    public AdUserInfo? GetUserByDistinguishedName(string distinguishedName) =>
        Users.Values.FirstOrDefault(u => u.DistinguishedName == distinguishedName);

    public IReadOnlyList<AdUserSummary> SearchUsersByName(string term) =>
        Users.Values
            .Where(u => u.GivenName.Contains(term, StringComparison.OrdinalIgnoreCase) || u.Surname.Contains(term, StringComparison.OrdinalIgnoreCase))
            .Select(u => new AdUserSummary(u.SamAccountName, u.GivenName, u.Surname, "", u.DistinguishedName))
            .ToList();

    public IReadOnlyList<AdUserSummary> SearchUsersByExactSurname(string surname) =>
        Users.Values
            .Where(u => string.Equals(u.Surname, surname, StringComparison.OrdinalIgnoreCase))
            .Select(u => new AdUserSummary(u.SamAccountName, u.GivenName, u.Surname, "", u.DistinguishedName))
            .ToList();

    public AdUserInfo CreateUser(NewAdUserRequest request)
    {
        CreateUserCalls.Add(request.SamAccountName);
        LastCreateUserRequest = request;
        if (!string.IsNullOrWhiteSpace(request.ProvenanceMarkerAttribute))
        {
            LastProvenanceMarker = (request.ProvenanceMarkerAttribute, request.ProvenanceMarkerValue);
        }
        var dn = $"CN={request.GivenName} {request.Surname},{request.OrganizationalUnitDn}";
        var user = new AdUserInfo(
            request.SamAccountName,
            dn,
            request.GivenName,
            request.Surname,
            Enabled: true,
            request.ManagerDistinguishedName,
            request.Description,
            request.Office,
            request.InfoNote) { UserPrincipalName = request.UserPrincipalName };
        Users[request.SamAccountName] = user;
        return user;
    }

    public void SetUserManager(string identity, string managerDistinguishedName) =>
        Users[identity] = Users[identity] with { ManagerDistinguishedName = managerDistinguishedName };

    public void CompleteQueuedProfile(string identity, string expectedSid, IReadOnlyDictionary<string,string> fields)
    {
        if (GetUserSid(identity) != expectedSid) throw new InvalidOperationException("Identity changed");
        UserAttributes[identity] = fields.Select(p => new AdAttributeInfo(p.Key, [p.Value])).ToArray();
    }

    public void SetUserDescription(string identity, string? description) =>
        Users[identity] = Users[identity] with { Description = description ?? "" };

    public void SetUserOffice(string identity, string? office) =>
        Users[identity] = Users[identity] with { Office = office ?? "" };

    public void SetUserInfo(string identity, string info) =>
        Users[identity] = Users[identity] with { Info = info };

    public void MoveUser(string distinguishedName, string targetOrganizationalUnitDn)
    {
        var entry = Users.Values.FirstOrDefault(u => u.DistinguishedName == distinguishedName);
        if (entry is not null)
        {
            Users[entry.SamAccountName] = entry with { DistinguishedName = $"{distinguishedName}-MOVED-TO-{targetOrganizationalUnitDn}" };
        }
    }

    public void AddUserToGroup(string identity, string groupName)
    {
        AddToGroupCalls.Add((identity, groupName));
        if (GroupsThatFailToAdd.Contains(groupName))
        {
            throw new InvalidOperationException($"Simulated failure adding to '{groupName}'.");
        }
        GroupMemberships.Add($"{identity}::{groupName}");
    }

    public AdComputerInfo? GetComputer(string identity) => Computers.GetValueOrDefault(identity);

    public Action<string,bool>? SetComputerEnabledOverride {get;set;}
    public List<(string Identity,bool Enabled)> SetComputerEnabledCalls {get;}=[];
    public void SetComputerEnabled(string identity, bool enabled)
    {
        SetComputerEnabledCalls.Add((identity,enabled));
        if(SetComputerEnabledOverride is not null){SetComputerEnabledOverride(identity,enabled);return;}
        Computers[identity] = Computers[identity] with { Enabled = enabled };
    }

    public Action<string,string?>? SetComputerDescriptionOverride {get;set;}
    public void SetComputerDescription(string identity, string? description)
    {
        ComputerDescriptionCalls.Add((identity, description));
        if(SetComputerDescriptionOverride is not null){SetComputerDescriptionOverride(identity,description);return;}
        if (!Computers.TryGetValue(identity, out var computer))
        {
            throw new InvalidOperationException($"Computer '{identity}' not found.");
        }
        Computers[identity] = computer with { Description = description ?? "" };
    }

    public List<(string Identity, string TargetOuDn)> MoveComputerCalls { get; } = [];
    public Action<string,string>? MoveComputerOverride {get;set;}

    public void MoveComputer(string identity, string targetOrganizationalUnitDn)
    {
        MoveComputerCalls.Add((identity, targetOrganizationalUnitDn));
        if(MoveComputerOverride is not null){MoveComputerOverride(identity,targetOrganizationalUnitDn);return;}
        if (!Computers.TryGetValue(identity, out var computer))
        {
            throw new InvalidOperationException($"Computer '{identity}' not found.");
        }
        var cn = computer.DistinguishedName.Split(',')[0];
        Computers[identity] = computer with { DistinguishedName = $"{cn},{targetOrganizationalUnitDn}" };
    }

    public void SetUserEnabled(string identity, bool enabled) =>
        Users[identity] = Users[identity] with { Enabled = enabled };

    public void ResetUserPassword(string identity, string newPassword) =>
        ResetPasswords[identity] = newPassword;

    public Func<string, string, string, bool, PasswordResetResult>? HelpdeskResetOverride { get; set; }
    public PasswordResetResult ResetHelpdeskPassword(string identity, string expectedSid, string newPassword, bool mustChangeAtNextLogon)
    {
        if (HelpdeskResetOverride is not null) return HelpdeskResetOverride(identity, expectedSid, newPassword, mustChangeAtNextLogon);
        if (GetUserSid(identity) != expectedSid) throw new InvalidOperationException("Identity changed");
        ResetPasswords[identity] = newPassword;
        if (mustChangeAtNextLogon) Users[identity] = Users[identity] with { PasswordNeverExpires = false };
        return new(true, mustChangeAtNextLogon);
    }

    public bool SupportsExchangeSchema() => ExchangeSchemaSupported;

    public void SetUserHiddenFromAddressLists(string identity, bool hidden) =>
        HiddenFromAddressLists[identity] = hidden;

    public int PrimaryGroupId { get; set; } = 513;
    public int GetUserPrimaryGroupId(string identity) => PrimaryGroupId;
    public IReadOnlyList<string> GetUserGroupDistinguishedNames(string identity) =>
        GroupDnsByUser.TryGetValue(identity, out var groups) ? groups : [];

    public void RemoveUserFromGroup(string identity, string groupDistinguishedName)
    {
        if (GroupsThatFailToRemove.Contains(groupDistinguishedName))
        {
            throw new InvalidOperationException($"Simulated failure removing from '{groupDistinguishedName}'.");
        }
        GroupDnsByUser.GetValueOrDefault(identity)?.Remove(groupDistinguishedName);
    }

    public bool OrganizationalUnitExists(string organizationalUnitDn) => ExistingOrganizationalUnits.Contains(organizationalUnitDn);

    public string? GetGroupSid(string groupName) => GroupSids.GetValueOrDefault(groupName);

    /// <summary>Test hook: parent-group SIDs per group name, for the privilege-nesting check.
    /// Empty by default so existing tests see no nesting.</summary>
    public Dictionary<string, List<string>> GroupParentSids { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> GetGroupParentGroupSids(string groupName) =>
        GroupParentSids.TryGetValue(groupName, out var sids) ? sids : [];

    public IReadOnlyList<AdGroupSummary> SearchGroupsByName(string term) =>
        GroupSids.Keys.Where(g => g.Contains(term, StringComparison.OrdinalIgnoreCase))
            .Select(g => new AdGroupSummary(g, $"CN={g},OU=Groups,DC=test,DC=local", GroupSids[g]))
            .ToList();

    public IReadOnlyList<AdOrganizationalUnitInfo> ListOrganizationalUnits() => ExistingOrganizationalUnits.Select(dn=>new AdOrganizationalUnitInfo(dn,dn)).ToArray();

    public bool SamAccountNameExists(string samAccountName) => Users.ContainsKey(samAccountName);

    // ---- Copy User Permissions additions ----
    public Dictionary<string, string> UserSids { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Groups resolvable by DN. A DN listed in a user's GroupDnsByUser but missing here
    /// simulates an unreadable group.</summary>
    public Dictionary<string, AdGroupInfo> GroupsByDn { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string Identity, string GroupDn)> AddToGroupByDnCalls { get; } = [];
    public HashSet<string> GroupDnsThatFailToAdd { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DeniedGroupWrites { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? GetUserSid(string identity) => UserSids.GetValueOrDefault(identity);

    public AdGroupInfo? GetGroupByDistinguishedName(string groupDistinguishedName)
    {
        if (GroupsByDn.TryGetValue(groupDistinguishedName, out var registered)) return registered;
        // A group registered only by name (GroupSids) resolves at the DN SearchGroupsByName hands out, the way a
        // real directory does - OnboardingService looks groups up by name, then re-reads them by that DN.
        var name = GroupNameFromDn(groupDistinguishedName);
        return name is not null && GroupSids.TryGetValue(name, out var sid)
            ? new AdGroupInfo(name, name, groupDistinguishedName, sid, true, "Global")
            : null;
    }

    private string? GroupNameFromDn(string dn)
    {
        const string prefix = "CN=";
        var comma = dn.IndexOf(',');
        return dn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && comma > prefix.Length ? dn[prefix.Length..comma] : null;
    }

    public void AddUserToGroupByDistinguishedName(string identity, string groupDistinguishedName)
    {
        AddToGroupByDnCalls.Add((identity, groupDistinguishedName));
        // The name-based bookkeeping (AddToGroupCalls / GroupsThatFailToAdd / GroupMemberships) applies here too,
        // since onboarding now adds groups by DN but its tests describe them by name.
        var groupName = GroupsByDn.GetValueOrDefault(groupDistinguishedName)?.SamAccountName ?? GroupNameFromDn(groupDistinguishedName) ?? groupDistinguishedName;
        AddToGroupCalls.Add((identity, groupName));
        if (DeniedGroupWrites.Contains(groupDistinguishedName))
            throw new System.Runtime.InteropServices.COMException("Insufficient access rights", unchecked((int)0x80072098));
        if (GroupDnsThatFailToAdd.Contains(groupDistinguishedName) || GroupsThatFailToAdd.Contains(groupName))
        {
            throw new InvalidOperationException($"Simulated failure adding to '{groupDistinguishedName}'.");
        }
        GroupMemberships.Add($"{identity}::{groupName}");
        if (!GroupDnsByUser.TryGetValue(identity, out var list))
        {
            GroupDnsByUser[identity] = list = [];
        }
        list.Add(groupDistinguishedName);
    }

    public bool HasOnboardingMembership(AdUserInfo user, AdGroupInfo group) =>
        GetUserGroupDistinguishedNames(user.SamAccountName).Contains(group.DistinguishedName, StringComparer.OrdinalIgnoreCase);
    public string? DelegatedGroupWriter { get; set; }
    public void AddOnboardingMembership(AdUserInfo user, string? userSid, AdGroupInfo group, AdCredentialContext? alternate)
    {
        if (alternate is not null && alternate.Username == DelegatedGroupWriter)
        {
            if (!GroupDnsByUser.TryGetValue(user.SamAccountName, out var memberships))
                GroupDnsByUser[user.SamAccountName] = memberships = [];
            memberships.Add(group.DistinguishedName);
            return;
        }
        AddUserToGroupByDistinguishedName(user.SamAccountName, group.DistinguishedName);
    }

    /// <summary>Test helper: registers a group resolvable by both DN and name.</summary>
    public string AddGroup(string samAccountName, string sid, bool security = true)
    {
        var dn = $"CN={samAccountName},OU=Groups,DC=test,DC=local";
        GroupsByDn[dn] = new AdGroupInfo(samAccountName, samAccountName, dn, sid, security, "Global");
        GroupSids[samAccountName] = sid;
        return dn;
    }
}
