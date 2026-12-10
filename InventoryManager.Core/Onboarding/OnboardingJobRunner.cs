using InventoryManager.Core.Ad;
using InventoryManager.Core.Persistence;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Onboarding;

public sealed class OnboardingPasswordRequiredException : Exception { }
public sealed class OnboardingJobRunner(IAdService ad, OnboardingJobStore jobs, string inventoryPath, string actor, ISecurityAudit audit, OnboardingRunLog log,
    Func<string, string, AdCredentialContext?>? askForGroupAdmin = null)
{
    private void Step(OnboardingJob job,string key,string state,string detail){log.Write(key,state,detail);jobs.Step(job,key,state,detail);}
    public void VerifyLegacyIdentity(OnboardingJob job)
    {
        if(!job.LegacyIdentityConfirmationRequired)return;
        var user=ad.GetUser(job.Plan.SamAccountName) ?? throw new InvalidOperationException("The previous onboarding account no longer exists.");
        VerifyProfile(job,user);
        if(!user.Enabled || !ad.GetUserAttributes(user.SamAccountName).Any(a=>a.Name.Equals(OnboardingMarker.Attribute,StringComparison.OrdinalIgnoreCase)&&a.Values.Contains(OnboardingMarker.Value)))
            throw new InvalidOperationException("The previous onboarding account could not be linked to Inventory Manager's creation marker. Review it manually.");
        job.AccountSid=ad.GetUserSid(user.SamAccountName) ?? throw new InvalidOperationException("Account SID was not readable.");
        job.LegacyIdentityConfirmationRequired=false;
        Step(job,"AD account","Verified","Administrator confirmed existing account against the recorded previous onboarding and current profile; SID pinned.");
    }
    private void VerifyProfile(OnboardingJob job,AdUserInfo user)
    {
        var p=job.Plan;
        if(!string.Equals(user.SamAccountName,p.SamAccountName,StringComparison.OrdinalIgnoreCase)
            || !string.Equals(user.UserPrincipalName,$"{p.SamAccountName}@{p.UpnSuffix}",StringComparison.OrdinalIgnoreCase)
            || !string.Equals(user.GivenName,p.FirstName,StringComparison.OrdinalIgnoreCase) || !string.Equals(user.Surname,p.LastName,StringComparison.OrdinalIgnoreCase)
            || !string.Equals(user.ManagerDistinguishedName,p.ManagerDistinguishedName,StringComparison.OrdinalIgnoreCase)
            || !user.DistinguishedName.EndsWith(","+p.OrganizationalUnitDn,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Existing account profile does not match the queued onboarding. No replacement account or overwrite was attempted.");
        var reason=ProtectedAccountPolicy.Load(ad,ad.GetDomainSid()).GetProtectionReason(user.SamAccountName);
        if(reason is not null)throw new InvalidOperationException("Protected account: "+reason);
    }
    public void RunLocal(OnboardingJob job,string password,Action<string>? progress=null,CancellationToken cancellation=default)
    {
        jobs.EnsureSetupSteps(job);
        cancellation.ThrowIfCancellationRequested();
        if(job.LegacyIdentityConfirmationRequired)throw new InvalidOperationException("Confirm the previous account identity before retrying this recovered onboarding.");
        var p=job.Plan;
        var existing=ad.GetUser(p.SamAccountName);
        if(new[]{p.JobTitle,p.Description,p.Office,p.Department,p.Company,p.StaffType}.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("Required onboarding profile information is missing. Review job title, description, office, department, company and staff type in the saved plan before continuing.");
        if(!System.Text.RegularExpressions.Regex.IsMatch(p.UsageLocation,"^[A-Z]{2}$"))
            throw new InvalidOperationException("Select a two-letter usage country before cloud setup.");
        string? resumeSid=null;
        if(existing is not null)
        {
            VerifyProfile(job,existing);
            var sid=ad.GetUserSid(p.SamAccountName) ?? throw new InvalidOperationException("Existing account SID could not be read.");
            if(job.AccountSid.Length>0 && job.AccountSid!=sid)throw new InvalidOperationException("The queued account SID changed. No replacement account was created.");
            if(job.Steps["AD account"].State!="Verified")
            {
                if(!ad.GetUserAttributes(p.SamAccountName).Any(a=>a.Name.Equals(OnboardingMarker.Attribute,StringComparison.OrdinalIgnoreCase)&&a.Values.Contains(job.Marker)))
                    throw new InvalidOperationException("An account already exists but is not linked to this onboarding job. No duplicate account was created.");
                if(password.Length==0)throw new OnboardingPasswordRequiredException();
                var errors=ad.GetNewUserPasswordPolicy().Validate(password,p.SamAccountName,AdUserNaming.FormatName(p.LastName,p.FirstName));
                if(errors.Count>0)throw new InvalidOperationException(string.Join(" ",errors));
                job.AccountSid=sid;jobs.Save(job);
                Step(job,"AD account","Running","Resuming this job's own partially created account with a newly supplied temporary password.");
                ad.CompleteQueuedUserSetup(p.SamAccountName,sid,job.Marker,password);
                Step(job,"AD account","Verified","Account setup recovered; enabled account and required password change verified.");
            }
            else if(job.AccountSid.Length==0)throw new InvalidOperationException("Verified account has no pinned SID. Identity review is required.");
            resumeSid=sid;
        }
        else
        {
            if(job.AccountSid.Length>0 || job.Steps["AD account"].State=="Verified")throw new InvalidOperationException("The previously created account was removed. Retry will not recreate it.");
            if(password.Length==0)throw new OnboardingPasswordRequiredException();
        }
        var request=p.Request(actor,password) with {ProvenanceMarkerValue=job.Marker};
        var previouslySkipped = p.GroupNames.Where(name => job.Steps["Group: " + name].State is "Skipped" or "Not required")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var service=new OnboardingService(ad,audit:audit,logStep:(step,outcome,detail)=>{
            progress?.Invoke(step+": "+outcome+" — "+detail);
            var key=step switch {"CreateADUser"=>"AD account","ComputerDescription"=>"Computer setup",_=>""};
            if(step=="AddSecurityGroup")key=p.GroupNames.FirstOrDefault(n=>detail==n || detail.StartsWith(n+":",StringComparison.Ordinal)) is {} n ? "Group: "+n : "";
            if(step=="CreateADUser" && outcome=="Succeeded")job.AccountSid=ad.GetUserSid(p.SamAccountName) ?? throw new InvalidOperationException("Created account SID could not be pinned.");
            if(key.Length>0)Step(job,key,outcome switch {"Succeeded"=>"Verified","Started"=>"Running","Skipped"=>"Skipped",_=>"Failed"},detail);
        },groupResolved:(name,sid)=>{
            if(job.GroupSids.TryGetValue(name,out var prior) && prior!=sid)throw new InvalidOperationException("Queued group identity changed. Review the group before retrying.");
            job.GroupSids[name]=sid;jobs.Save(job);
        },cancellationRequested:()=>cancellation.IsCancellationRequested,manageComputer:false,askForGroupAdmin:askForGroupAdmin);
        var result=service.CreateUser(request,resumeSid,previouslySkipped);
        cancellation.ThrowIfCancellationRequested();
        Step(job,"AD profile","Running","Checking required profile fields and filling missing values from the saved plan.");
        ad.CompleteQueuedProfile(p.SamAccountName,job.AccountSid,new Dictionary<string,string>{
            ["displayName"]=AdUserNaming.FormatName(p.LastName,p.FirstName),["description"]=p.Description,
            ["physicalDeliveryOfficeName"]=p.Office,["title"]=p.JobTitle,["department"]=p.Department,
            ["company"]=p.Company,["employeeType"]=p.StaffType,["scriptPath"]=OnboardingRequest.DefaultLogonScript});
        Step(job,"AD profile","Verified","Display name, description, office, title, department, company, staff type and logon script read back from AD.");
        progress?.Invoke("Checking shared inventory...");
        var asset=p.NoLaptopRequired?"person:"+p.SamAccountName:"device:"+p.ComputerName;
        var assetKey=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(asset.Trim().ToUpperInvariant())));
        using var assetLease=new FileStream(Path.Combine(jobs.Root,"asset-"+assetKey+".runlock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var inventory=new InventoryStore(inventoryPath);inventory.Load();
        var rows=inventory.Items.Where(i=>p.NoLaptopRequired
            ? InventorySchema.IsNoDevice(i.DeviceName)&&i.Username.Equals(p.SamAccountName,StringComparison.OrdinalIgnoreCase)
            : i.DeviceName.Equals(p.ComputerName,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(rows.Length>1)throw new InvalidOperationException("Multiple inventory rows match this onboarding. Resolve the duplicate before retrying.");
        var row=rows.SingleOrDefault();
        if(row is not null && RecordEditLock.IsLockedByOther(row,actor,DateTime.UtcNow))throw new InvalidOperationException("The inventory record is being edited by "+row.EditLockedBy+".");
        if(job.Steps["Inventory"].State=="Verified")
        {
            if(row is null || !row.Username.Equals(p.SamAccountName,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The previously verified device/person assignment changed. Review it before retrying.");
            Step(job,"Inventory","Verified","Existing queued inventory assignment verified; no duplicate row created.");
        }
        else
        {
            if(row is not null && !row.Username.Equals(p.SamAccountName,StringComparison.OrdinalIgnoreCase) && !row.Username.Equals(p.ExpectedDeviceUsername,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected device was reassigned since this job was queued. No assignment was overwritten.");
            Step(job,"Inventory","Running","Saving queued inventory assignment.");
            OnboardingInventory.Upsert(inventory.Items,request,result,p.DeviceFields);
            if(inventory.Save()!=InventorySaveResult.Success)throw new IOException("Shared inventory is busy; this step remains queued.");
            var saved=inventory.Items.SingleOrDefault(i=>p.NoLaptopRequired ? InventorySchema.IsNoDevice(i.DeviceName)&&i.Username.Equals(p.SamAccountName,StringComparison.OrdinalIgnoreCase)
                :i.DeviceName.Equals(p.ComputerName,StringComparison.OrdinalIgnoreCase));
            if(saved is null || !saved.Username.Equals(p.SamAccountName,StringComparison.OrdinalIgnoreCase))throw new IOException("Inventory readback did not confirm the assignment.");
            Step(job,"Inventory","Verified","Shared inventory readback confirmed.");
        }
        if(!p.NoLaptopRequired && p.ComputerFoundInAd)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                // Only touch the computer after the selected user's inventory assignment is confirmed.
                Step(job,"Computer setup","Running","Verifying assigned computer description.");
                var wanted=$"{AdUserNaming.FormatName(p.LastName,p.FirstName)}***";
                if(ad.GetComputer(p.ComputerName)?.Description!=wanted)ad.SetComputerDescription(p.ComputerName,wanted);
                if(ad.GetComputer(p.ComputerName)?.Description!=wanted)throw new InvalidOperationException("Computer description readback is unconfirmed.");
                Step(job,"Computer setup","Verified","Assigned computer description readback confirmed.");
            }
            catch(Exception ex){Step(job,"Computer setup","Failed",OnboardingRunLog.Sanitize(ex.Message));}
        }
    }
}
