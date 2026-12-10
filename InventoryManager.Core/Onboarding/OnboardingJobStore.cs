using System.Text.Json;
using InventoryManager.Core.Persistence;

namespace InventoryManager.Core.Onboarding;

// Explicit password-free DTO. Never serialize OnboardingRequest, credentials or browser tokens.
public sealed record OnboardingPlan(string TicketNumber, string FirstName, string LastName, string Description, string Office,
    string JobTitle, string Department, string Company, string SamAccountName, string UpnSuffix, string OrganizationalUnitDn,
    string ManagerDistinguishedName, string ManagerDisplay, string[] GroupNames, string ComputerName, bool ComputerFoundInAd,
    string StaffType, bool NoLaptopRequired, Dictionary<string,string> DeviceFields)
{
    public string ExpectedDeviceUsername {get;init;}="";
    public const string DefaultUsageLocation = "US";
    public string UsageLocation {get;init;} = DefaultUsageLocation;
    public string LicenseProduct {get;init;}="STANDARDPACK";
    public bool NoCloudLicenseRequired {get;init;}
    public static OnboardingPlan From(OnboardingRequest r, Dictionary<string,string> fields) => new(InventoryManager.Core.Tickets.TicketReference.Normalize(r.TicketNumber),r.FirstName,r.LastName,r.Description,r.Office,
        r.JobTitle,r.Department,r.Company,r.SamAccountName,r.UpnSuffix,r.OrganizationalUnitDn,r.ManagerDistinguishedName,r.ManagerDisplay,
        r.GroupNames.ToArray(),r.ComputerName,r.ComputerFoundInAd,r.StaffType,r.NoLaptopRequired, fields);
    public OnboardingRequest Request(string actor, string password = "") => new(InventoryManager.Core.Tickets.TicketReference.Normalize(TicketNumber),FirstName,LastName,Description,Office,JobTitle,Department,
        Company,SamAccountName,UpnSuffix,password,true,OrganizationalUnitDn,ManagerDistinguishedName,ManagerDisplay,GroupNames,ComputerName,ComputerFoundInAd,actor)
        {StaffType=StaffType,NoLaptopRequired=NoLaptopRequired};
}
public sealed record OnboardingStepState(string State, string Detail, DateTimeOffset UpdatedUtc);
public sealed class OnboardingJob
{
    public string Id {get;set;}=Guid.NewGuid().ToString("N");
    public required OnboardingPlan Plan {get;set;}
    public string EmailRequestId {get;set;}="";
    public string CreatedBy {get;set;}="";
    public DateTimeOffset CreatedUtc {get;set;}=DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc {get;set;}=DateTimeOffset.UtcNow;
    public string Status {get;set;}="Queued";
    public string AccountSid {get;set;}="";
    public bool LegacyIdentityConfirmationRequired {get;set;}
    public string SourceLog {get;set;}="";
    public string LastError {get;set;}="";
    public bool CompletionRecorded {get;set;}
    public Dictionary<string,OnboardingStepState> Steps {get;set;}=new();
    public Dictionary<string,string> GroupSids {get;set;}=new(StringComparer.OrdinalIgnoreCase);
    public string Marker => OnboardingMarker.Value+":"+Id;
    public static bool IsSettled(KeyValuePair<string,OnboardingStepState> step) =>
        step.Value.State is "Verified" or "Not required" ||
        (step.Key.StartsWith("Group: ", StringComparison.Ordinal) && step.Value.State == "Skipped");
    public bool Complete => Steps.Count>0 && Steps.All(IsSettled);
}
public sealed partial class OnboardingJobStore
{
    private static readonly JsonSerializerOptions Options=new(){WriteIndented=true};
    public string Root {get;}
    public OnboardingJobStore(string inventoryPath) {Root=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!,"OnboardingQueue");Directory.CreateDirectory(Root);}
    private string PathFor(string id) => Guid.TryParseExact(id,"N",out _) ? Path.Combine(Root,id+".json") : throw new InvalidOperationException("Invalid onboarding job ID.");
    public IReadOnlyList<OnboardingJob> All()
    {
        var jobs=new List<OnboardingJob>();
        foreach(var path in Directory.EnumerateFiles(Root,"*.json").Where(p=>Guid.TryParseExact(Path.GetFileNameWithoutExtension(p),"N",out _)))
        {
            var id=Path.GetFileNameWithoutExtension(path);if(IsRemoved(id))continue;
            try
            {
                var job=JsonSerializer.Deserialize<OnboardingJob>(File.ReadAllText(path))??throw new IOException("An onboarding queue record is unreadable: "+Path.GetFileName(path));
                if(!IsRemoved(id))jobs.Add(job);
            }
            catch(FileNotFoundException){/* Another operator deleted this entry during the refresh. */}
        }
        return jobs.OrderByDescending(j=>j.CreatedUtc).ToArray();
    }
    public OnboardingJob Get(string id)=>IsRemoved(id)?throw new IOException("This onboarding entry was deleted. Its account and inventory were retained."):
        JsonSerializer.Deserialize<OnboardingJob>(File.ReadAllText(PathFor(id))) ?? throw new IOException("Onboarding job could not be read.");
    public IDisposable Acquire(string id)=>new FileStream(PathFor(id)+".runlock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    public void Save(OnboardingJob job)
    {
        if(IsRemoved(job.Id))throw new IOException("This onboarding entry was deleted and cannot be resumed.");
        job.UpdatedUtc=DateTimeOffset.UtcNow;
        var path=PathFor(job.Id);var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(f,job,Options);f.Flush(true);} File.Move(temp,path,true);}
        finally {if(File.Exists(temp))File.Delete(temp);}
    }
    public void EnsureSetupSteps(OnboardingJob job)
    {
        // Upgrade unfinished jobs only. Completed history remains historical.
        if(job.Status=="Completed")return;
        var groups = OnboardingGroupDefaults.IncludeDefaults(job.Plan.OrganizationalUnitDn, job.Plan.GroupNames);
        job.Plan = job.Plan with { GroupNames = groups };
        foreach (var name in groups)
            job.Steps.TryAdd("Group: " + name, new("Pending", "Membership awaiting verification.", DateTimeOffset.UtcNow));
        if(string.IsNullOrWhiteSpace(job.Plan.Description) && !string.IsNullOrWhiteSpace(job.Plan.JobTitle))
            job.Plan=job.Plan with {Description=job.Plan.JobTitle};
        foreach(var key in new[]{"AD profile","Cloud usage location","Microsoft 365 license"})
            job.Steps.TryAdd(key,new("Pending","Required profile/cloud setup has not been verified.",DateTimeOffset.UtcNow));
        if(job.Plan.NoCloudLicenseRequired)job.Steps["Microsoft 365 license"]=new("Not required","Administrator selected no Microsoft 365 license.",DateTimeOffset.UtcNow);
        Save(job);
    }
    public OnboardingJob Create(OnboardingPlan plan,string actor,string emailId="")
    {
        plan = plan with { TicketNumber = Tickets.TicketReference.Normalize(plan.TicketNumber), UsageLocation = OnboardingPlan.DefaultUsageLocation };
        var gate=new InventoryLock(Path.Combine(Root,"create.lock"));var handle=gate.Acquire() ?? throw new IOException("Onboarding queue is busy.");
        try {
            var prior=All().FirstOrDefault(j=>(emailId.Length>0 && j.EmailRequestId==emailId)
                || (j.Status!="Completed" && j.Plan.SamAccountName.Equals(plan.SamAccountName,StringComparison.OrdinalIgnoreCase)));
            if(prior is not null)throw new InvalidOperationException("An onboarding entry already exists for this request. Open Onboarding Queue to review "+prior.Plan.SamAccountName+".");
            var job=new OnboardingJob{Plan=plan,CreatedBy=actor,EmailRequestId=emailId};
            foreach(var key in new[]{"AD account","Inventory","All Staff membership"}.Concat(plan.GroupNames.Select(n=>"Group: "+n))) job.Steps[key]=new("Pending","Not attempted.",DateTimeOffset.UtcNow);
            job.Steps["Computer setup"]=new(plan.NoLaptopRequired || !plan.ComputerFoundInAd?"Not required":"Pending","",DateTimeOffset.UtcNow);
            job.Steps["Email request"]=new(emailId.Length==0?"Not required":"Pending","Only completed after all setup steps verify.",DateTimeOffset.UtcNow);
            EnsureSetupSteps(job);return job;
        }finally{gate.Release(handle);}
    }
    public void Step(OnboardingJob job,string key,string state,string detail)
    {
        job.Steps[key]=new(state,OnboardingRunLog.Sanitize(detail),DateTimeOffset.UtcNow);
        job.Status=job.Complete?"Completed":"Incomplete";Save(job);
    }
}
