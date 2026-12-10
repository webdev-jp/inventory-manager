using System.Text.Json;
using InventoryManager.Core.Offboarding;

namespace InventoryManager.Core.Ad;

public sealed record ReturnGroup(string Name,string DistinguishedName,string Sid,string Mail="");
public sealed record ReturnDistribution(string Smtp,string Guid="");
public sealed record ReturnManagerAccess(string Manager,string Right);
public sealed class ReturnAccessPlan
{
    public string SourceHistory{get;set;}="";
    public string Description{get;set;}="";
    public string[] GroupDns{get;set;}=[];
    public string[] SyncedGroupGuids{get;set;}=[];
    public ReturnDistribution[] Distributions{get;set;}=[];
    public string[] SkuIds{get;set;}=[];
    public ReturnManagerAccess[] ManagerGrants{get;set;}=[];
    public Dictionary<string,bool> Protocols{get;set;}=new();
    public static ReturnAccessPlan Merge(IReadOnlyList<ReturnAccessPlan> oldestFirst)
    {
        var merged=new ReturnAccessPlan();
        merged.GroupDns=oldestFirst.SelectMany(p=>p.GroupDns).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        merged.SyncedGroupGuids=oldestFirst.SelectMany(p=>p.SyncedGroupGuids).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        merged.Distributions=oldestFirst.SelectMany(p=>p.Distributions).GroupBy(p=>p.Smtp,StringComparer.OrdinalIgnoreCase).Select(g=>g.First()).ToArray();
        merged.SkuIds=oldestFirst.SelectMany(p=>p.SkuIds).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        merged.ManagerGrants=oldestFirst.SelectMany(p=>p.ManagerGrants).Distinct().ToArray();
        merged.Description=oldestFirst.Select(p=>p.Description).FirstOrDefault(d=>d.Length>0&&!d.StartsWith("Offboarded",StringComparison.OrdinalIgnoreCase))??"";
        foreach(var plan in oldestFirst)foreach(var pair in plan.Protocols)merged.Protocols.TryAdd(pair.Key,pair.Value);
        merged.SourceHistory=string.Join(Environment.NewLine,oldestFirst.Select(p=>p.SourceHistory));return merged;
    }

    public static ReturnAccessPlan Read(string json,UserReactivationSnapshot target)
    {
        try{return ReadVerified(json,target);}
        catch(Exception ex) when(ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {throw new InvalidDataException("The history does not contain a verified offboarding snapshot for this account.",ex);}
    }
    private static ReturnAccessPlan ReadVerified(string json,UserReactivationSnapshot target)
    {
        using var doc=JsonDocument.Parse(json);var root=doc.RootElement;
        if(root.GetProperty("Mode").GetString()!="Offboard")throw new InvalidDataException("Choose an offboarding history file.");
        var result=new ReturnAccessPlan();var groups=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var synced=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var skus=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lists=new Dictionary<string,ReturnDistribution>(StringComparer.OrdinalIgnoreCase);var grants=new List<ReturnManagerAccess>();var found=false;
        foreach(var run in root.GetProperty("Runs").EnumerateArray())
        {
            if(run.TryGetProperty("TestMode",out var test)&&test.ValueKind==JsonValueKind.True)continue;
            string R(string key)=>run.TryGetProperty(key,out var v)?v.ToString():"";
            if(R("UserSid")!=target.Identity.Sid || !Guid.TryParse(R("ObjectGuid"),out var guid) || guid.ToString("D")!=Guid.Parse(target.Identity.ObjectGuid).ToString("D") ||
                !R("SamAccountName").Equals(target.Identity.Username,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The offboarding history belongs to a different AD identity. Access was not imported.");
            found=true;
            foreach(var entry in run.GetProperty("Journal").EnumerateArray())
            {
                var data=entry.GetProperty("Data");string S(string key)=>data.TryGetProperty(key,out var v)?v.ToString():"";
                IEnumerable<string> Array(string key)=>data.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.Array?v.EnumerateArray().Select(x=>x.ToString()):[];
                switch(entry.GetProperty("Step").GetString())
                {
                    case "RemoveGroups":foreach(var dn in Array("Groups"))groups.Add(dn);break;
                    case "RemoveDistributionLists":
                        if(data.TryGetProperty("AdSynced",out var sync)&&sync.ValueKind==JsonValueKind.True)synced.Add(Guid.Parse(S("AdGroupGuid")).ToString("D"));
                        else if(S("GroupSmtp").Length>0)lists.TryAdd(S("GroupSmtp"),new(S("GroupSmtp"),S("GroupGuid")));
                        break;
                    case "RemoveLicenses":foreach(var sku in Array("SkuIds"))skus.Add(Guid.Parse(sku).ToString("D"));break;
                    case "StampDescription":if(result.Description.Length==0)result.Description=S("OldDescription");break;
                    case "DisableProtocols":
                        foreach(var name in new[]{"ActiveSync","OWA","Imap","Pop"})if(data.TryGetProperty(name,out var enabled)&&enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)result.Protocols.TryAdd(name,enabled.GetBoolean());
                        break;
                    case "GrantMbxAccess":
                        if(data.TryGetProperty("BaselineAbsent",out var absent)&&absent.ValueKind==JsonValueKind.True && S("Right") is "FullAccess" or "SendAs")grants.Add(new(S("Manager"),S("Right")));
                        break;
                }
            }
        }
        if(!found)throw new InvalidDataException("No real offboarding run for this person was found.");
        result.GroupDns=groups.ToArray();result.SyncedGroupGuids=synced.ToArray();result.Distributions=lists.Values.ToArray();result.SkuIds=skus.ToArray();result.ManagerGrants=grants.Distinct().ToArray();return result;
    }
}

public sealed class ReturnToWorkJob
{
    public string Id{get;set;}=Guid.NewGuid().ToString("N");
    public required UserReactivationSnapshot Before{get;set;}
    public string Ticket{get;set;}="";
    public string DestinationOu{get;set;}="";
    public bool Unlock{get;set;}=true;
    public bool ResetPassword{get;set;}=true;
    public bool ClearExpiration{get;set;}=true;
    public bool RemoveManagerAccess{get;set;}
    public bool DeviceRequired{get;set;}
    public string Actor{get;set;}="";
    public string CloudAdmin{get;set;}="service-admin@contoso.example";
    public string Status{get;set;}="Queued";
    public DateTimeOffset CreatedUtc{get;set;}=DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedUtc{get;set;}
    public ReturnAccessPlan Access{get;set;}=new();
    public ReturnGroup[] Groups{get;set;}=[];
    public Dictionary<string,string> Steps{get;set;}=new();
    public string Error{get;set;}="";
    public bool Complete=>new[]{"AD account","Password","AD profile","AD groups","Cloud","Device"}.All(k=>Steps.GetValueOrDefault(k) is "Verified" or "Not required");
}

public sealed class ReturnToWorkStore
{
    public string Root{get;}
    public string LogRoot{get;}
    public ReturnToWorkStore(string inventoryPath)
    {
        var data=Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!;Root=Path.Combine(data,"ReturnToWorkQueue");LogRoot=Path.Combine(data,"Logs","ReturnToWork");
    }
    private string PathFor(string id)=>Guid.TryParseExact(id,"N",out _)?Path.Combine(Root,id+".json"):throw new InvalidDataException("Invalid return-to-work job ID.");
    public IReadOnlyList<ReturnToWorkJob> All()=>!Directory.Exists(Root)?[]:Directory.GetFiles(Root,"*.json").Select(p=>JsonSerializer.Deserialize<ReturnToWorkJob>(File.ReadAllText(p))??throw new InvalidDataException("Unreadable return-to-work job.")).OrderByDescending(j=>j.CreatedUtc).ToArray();
    public ReturnToWorkJob Get(string id)=>JsonSerializer.Deserialize<ReturnToWorkJob>(File.ReadAllText(PathFor(id)))??throw new InvalidDataException("Unreadable return-to-work job.");
    public void Create(ReturnToWorkJob job)
    {
        Directory.CreateDirectory(Root);using var gate=new FileStream(Path.Combine(Root,"create.runlock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        if(All().Any(j=>j.Status!="Completed"&&j.Before.Identity.Sid==job.Before.Identity.Sid))throw new InvalidOperationException("This person already has a return-to-work job. Open File > Return to work queue to continue it.");
        Save(job);
    }
    public IDisposable Acquire(string id){Directory.CreateDirectory(Root);return new FileStream(PathFor(id)+".runlock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
    public void Save(ReturnToWorkJob job)
    {
        Directory.CreateDirectory(Root);var path=PathFor(job.Id);var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(stream,job,new JsonSerializerOptions{WriteIndented=true});stream.Flush(true);}File.Move(temp,path,true);}
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    public IReadOnlyList<string> Histories(string logRoot,UserReactivationSnapshot target)
    {
        var parent=Path.GetDirectoryName(OffboardingLogStore.Reserve(logRoot,target.Identity.Username))!;
        var since=All().Where(j=>j.Status=="Completed"&&j.Before.Identity.Sid==target.Identity.Sid).Select(j=>(j.CompletedUtc??j.CreatedUtc).UtcDateTime).DefaultIfEmpty(DateTime.MinValue).Max();
        return Directory.Exists(parent)?Directory.GetFiles(parent,"invmgr-offboard-session-*.json",SearchOption.AllDirectories)
            .Where(p=>File.GetLastWriteTimeUtc(p)>since).OrderBy(File.GetLastWriteTimeUtc).ToArray():[];
    }
}
