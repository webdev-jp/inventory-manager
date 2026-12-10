using System.Text.Json;

namespace InventoryManager.Core.Onboarding;

public static class OnboardingLegacyRecovery
{
    public static int Recover(string inventoryPath,string actor,string? sourceLog=null)
    {
        var queue=new OnboardingJobStore(inventoryPath);
        var known=queue.All();
        var removed=queue.Removed();
        var root=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!,"Logs","Onboarding");
        if(!Directory.Exists(root))return 0;
        var count=0;
        var files=sourceLog is null?Directory.EnumerateFiles(root,"Onboarding.log",SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).Take(250):new[]{sourceLog};
        foreach(var file in files)
        {
            if(known.Any(j=>j.SourceLog==file))continue;
            var rows=new List<JsonElement>();
            foreach(var line in File.ReadLines(file))
            {
                try{using var document=JsonDocument.Parse(line);rows.Add(document.RootElement.Clone());}catch(JsonException){}
            }
            string Field(JsonElement row,string name)=>row.TryGetProperty(name,out var value)?value.GetString()??"":"";
            bool Has(string step,string outcome)=>rows.Any(r=>Field(r,"Step")==step&&Field(r,"Outcome")==outcome);
            if(rows.Any(r=>Field(r,"Step")=="Queue") || !Has("CreateADUser","Succeeded") || !Has("Inventory","Succeeded"))continue;
            if(!rows.Any(r=>Field(r,"Outcome") is "Refused" or "FailedOrUncertain" or "CompletedWithWarnings" or "PartialSuccess" or "Failed"))continue;
            var planLine=rows.LastOrDefault(r=>Field(r,"Step")=="Plan"&&Field(r,"Outcome")=="Recorded");
            if(planLine.ValueKind==JsonValueKind.Undefined)continue;
            using var planDoc=JsonDocument.Parse(Field(planLine,"Detail"));var data=planDoc.RootElement;
            string Text(string key)=>data.TryGetProperty(key,out var value)?value.GetString()??"":"";
            bool Flag(string key)=>data.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.True;
            var sam=Field(planLine,"Username");if(sam.Length==0)continue;
            if(removed.Any(r=>r.SourceLog==file||r.Username.Equals(sam,StringComparison.OrdinalIgnoreCase)&&File.GetLastWriteTimeUtc(file)<=r.RemovedAtUtc.UtcDateTime))continue;
            if(known.Any(j=>j.Plan.SamAccountName.Equals(sam,StringComparison.OrdinalIgnoreCase)))continue;
            var plan=new OnboardingPlan(Text("TicketNumber"),Text("FirstName"),Text("LastName"),Text("Description"),Text("Office"),Text("JobTitle"),
                Text("Department"),Text("Company"),sam,"contoso.example",Text("OrganizationalUnitDn"),Text("ManagerDistinguishedName"),Text("ManagerDistinguishedName"),
                data.GetProperty("GroupNames").EnumerateArray().Select(v=>v.GetString()??"").ToArray(),Text("ComputerName"),!Flag("NoLaptopRequired")&&Text("ComputerName").Length>0,
                Text("StaffType").Length>0?Text("StaffType"):"Regular Staff",Flag("NoLaptopRequired"),new()){ExpectedDeviceUsername=sam};
            OnboardingJob job;
            try{job=queue.Create(plan,actor);}catch(InvalidOperationException){continue;}
            job.SourceLog=file;job.LegacyIdentityConfirmationRequired=true;job.Status="Incomplete";
            var emailQueue=new NewHireRequestQueueStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!,"new-hire-requests.json"));
            var ticket=System.Text.RegularExpressions.Regex.Match(plan.TicketNumber,@"IT\d+",System.Text.RegularExpressions.RegexOptions.IgnoreCase).Value;
            var emails=emailQueue.GetAll().Where(e=>ticket.Length>0&&e.Subject.Contains(ticket,StringComparison.OrdinalIgnoreCase)
                && e.EmployeeName.Trim().Equals($"{plan.FirstName} {plan.LastName}",StringComparison.OrdinalIgnoreCase)).ToArray();
            if(emails.Length==1){job.EmailRequestId=emails[0].Id;job.Steps["Email request"]=new("Pending","Reopened previous incomplete onboarding; completion awaits all required steps.",DateTimeOffset.UtcNow);}
            job.LastError="Recovered previous partial onboarding. Confirm the existing AD identity before retrying.";
            job.Steps["AD account"]=new("Identity confirmation needed","Previous log records successful creation; current SID must be confirmed by an administrator.",DateTimeOffset.UtcNow);
            job.Steps["Inventory"]=new("Verified","Previous dedicated log records saved inventory; assignment will be checked again.",DateTimeOffset.UtcNow);
            if(Has("CloudMembership","Succeeded"))job.Steps["All Staff membership"]=new("Verified","Previously verified cloud membership in dedicated onboarding log.",DateTimeOffset.UtcNow);
            queue.Save(job);
            if(job.EmailRequestId.Length>0)emailQueue.SetStatus(job.EmailRequestId,"Pending");
            count++;
        }
        return count;
    }
}
