using System.Text.Json;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class ReturnToWorkTests : IDisposable
{
    private readonly string _folder=Path.Combine(Path.GetTempPath(),"return-to-work-"+Guid.NewGuid().ToString("N"));
    private (FakeAdService Ad,RecordingSecurityAudit Audit,ReturnToWorkStore Store,ReturnToWorkJob Job,ReturnToWorkRunner Runner) Setup()
    {
        var ad=new FakeAdService{Credentials=AdCredentialContext.FromPlainText("support","fake-secret")};
        var identity=new UserNameSnapshot("dc.example.local","S-1-5-21-1-2-3-1100",Guid.NewGuid().ToString("D"),"anchor","CN=Jane Doe,OU=Disabled,DC=example,DC=local",
            "jdoe","jdoe@example.org","jdoe@example.org",["SMTP:jdoe@example.org"],new("Jane","Doe","Jane Doe"));
        var before=new UserReactivationSnapshot(identity,"OU=Disabled,DC=example,DC=local",false,0);
        ad.ReactivationSnapshots["jdoe"]=before;ad.UserSids["jdoe"]=identity.Sid;
        ad.Users["jdoe"]=new("jdoe",identity.DistinguishedName,"Jane","Doe",false,null,"Old description","","");
        var store=new ReturnToWorkStore(Path.Combine(_folder,"inventory.json"));var audit=new RecordingSecurityAudit();
        var job=new ReturnToWorkJob{Before=before,Ticket="12451",Actor="support",Access=new(){Description="Clinician"}};store.Create(job);
        return(ad,audit,store,job,new(ad,audit,"support",store));
    }
    [Fact]
    public async Task CloudFailureStaysQueuedAndRetryDoesNotResetPasswordAgain()
    {
        var (ad,audit,store,job,runner)=Setup();var resets=0;
        ad.HelpdeskResetOverride=(_,_,_,_)=>{resets++;return new(true,true);};
        await Assert.ThrowsAsync<IOException>(()=>runner.Run(job.Id,"Temporary#123","Temporary#123",_=>throw new IOException("Cloud unavailable"),_=>true));
        var pending=store.Get(job.Id);Assert.Equal("Incomplete",pending.Status);Assert.Equal("Verified",pending.Steps["Password"]);Assert.False(pending.Complete);
        Assert.DoesNotContain(audit.Events,e=>e.Type==SecurityEventType.ReturnToWorkCompleted);
        var completed=await runner.Run(job.Id,"","",_=>Task.CompletedTask,_=>true);
        Assert.True(completed.Complete);Assert.Equal("Completed",completed.Status);Assert.Equal(1,resets);Assert.Single(ad.ReactivationCalls);
        Assert.All(audit.Events,e=>Assert.DoesNotContain("Temporary#123",e.Detail));
        Assert.DoesNotContain("Temporary#123",File.ReadAllText(Path.Combine(store.Root,job.Id+".json")));
    }
    [Fact]
    public async Task RequiredDeviceMustBeVerifiedBeforeCompletion()
    {
        var (_,_,store,job,runner)=Setup();job.DeviceRequired=true;store.Save(job);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.Run(job.Id,"Temporary#123","Temporary#123",_=>Task.CompletedTask,_=>false));
        Assert.Equal("Verified",store.Get(job.Id).Steps["Cloud"]);Assert.False(store.Get(job.Id).Complete);
    }
    [Fact]
    public async Task MembershipRestoreUsesVerifiedAccountAndAlreadyAddedGroupsAreNotDuplicatedOnRetry()
    {
        var (ad,_,store,job,runner)=Setup();
        const string dn="CN=Example North Example Youth Team,OU=Printers,DC=example,DC=local";
        const string sid="S-1-5-21-1-2-3-2200";
        ad.GroupsByDn[dn]=new("Example North Example Youth Team","Example North Example Youth Team",dn,sid,true,"Global");ad.GroupSids["Example North Example Youth Team"]=sid;
        job.Groups=[new("Example North Example Youth Team",dn,sid)];store.Save(job);
        await Assert.ThrowsAsync<IOException>(()=>runner.Run(job.Id,"Temporary#123","Temporary#123",_=>throw new IOException("Cloud unavailable"),_=>true));
        await runner.Run(job.Id,"","",_=>Task.CompletedTask,_=>true);
        Assert.Equal(2,ad.ReturnGroupRestoreCalls.Count);Assert.Single(ad.AddToGroupByDnCalls);
        Assert.All(ad.ReturnGroupRestoreCalls,c=>{Assert.Equal(job.Before.Identity.Sid,c.Target.Identity.Sid);Assert.Equal(job.Before.Identity.Server,c.Target.Identity.Server);Assert.True(c.Target.Enabled);});
    }
    [Fact]
    public async Task PendingOffboardingAndChangedIdentityBlockBeforeWrites()
    {
        var (ad,_,_,job,runner)=Setup();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.Run(job.Id,"abc","abc",_=>Task.CompletedTask,_=>true,()=>throw new InvalidOperationException("Pending offboarding")));
        Assert.Empty(ad.ReactivationCalls);
        ad.ReactivationSnapshots["jdoe"]=job.Before with{Identity=job.Before.Identity with{Sid="S-1-5-21-1-2-3-9999"}};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.Run(job.Id,"abc","abc",_=>Task.CompletedTask,_=>true));Assert.Empty(ad.ReactivationCalls);
    }
    [Fact]
    public void OneActiveJobPerAdIdentityAndExclusiveClaim()
    {
        var (_,_,store,job,_)=Setup();
        Assert.Throws<InvalidOperationException>(()=>store.Create(new(){Before=job.Before,Ticket="123"}));
        using var claim=store.Acquire(job.Id);Assert.Throws<IOException>(()=>store.Acquire(job.Id));
    }
    private static string History(UserReactivationSnapshot target,bool wrong=false,bool test=false)=>JsonSerializer.Serialize(new{Mode="Offboard",Runs=new[]{new{
        SamAccountName=target.Identity.Username,UserSid=wrong?"S-1-5-21-1-2-3-9999":target.Identity.Sid,ObjectGuid=target.Identity.ObjectGuid,TestMode=test,
        Journal=new object[]{new{Step="RemoveGroups",Data=new{Groups=new[]{"CN=Printers,OU=Groups,DC=example,DC=local"}}},
            new{Step="RemoveLicenses",Data=new{SkuIds=new[]{"11111111-1111-1111-1111-111111111111"}}},
            new{Step="RemoveDistributionLists",Data=new{GroupSmtp="staff@example.org",GroupGuid="22222222-2222-2222-2222-222222222222"}},
            new{Step="GrantMbxAccess",Data=new{Manager="manager@example.org",Right="FullAccess",BaselineAbsent=true}}}}}});
    [Fact]
    public void PriorAccessImportUsesExactAccountAndExcludesTestRuns()
    {
        var (_,_,_,job,_)=Setup();var access=ReturnAccessPlan.Read(History(job.Before),job.Before);
        Assert.Single(access.GroupDns);Assert.Single(access.SkuIds);Assert.Single(access.Distributions);Assert.Single(access.ManagerGrants);
        Assert.Throws<InvalidDataException>(()=>ReturnAccessPlan.Read(History(job.Before,true),job.Before));
        Assert.Throws<InvalidDataException>(()=>ReturnAccessPlan.Read(History(job.Before,test:true),job.Before));
    }
    [Fact]
    public void WorkflowHasOneTicketOutcomeAndRetriesShareOneEpisode()
    {
        var id=Guid.NewGuid().ToString("N");
        SecurityEvent E(int second,SecurityEventType type,string detail)=>new($"2026-11-20T15:00:{second:00}.0000000Z","support","PC",type,SecuritySeverity.Info,"jdoe",detail);
        var start=E(0,SecurityEventType.ReturnToWorkRequested,$"Reviewed return-to-work job {id}; ticket 12451.");
        var reset=E(1,SecurityEventType.PasswordResetCompleted,"Unlock confirmed: True. Change at next sign-in applied: True. Ticket: 12451.");
        var fail=E(2,SecurityEventType.ReturnToWorkFailed,$"Return-to-work job {id} is incomplete. Ticket: 12451.");
        var retry=E(3,SecurityEventType.ReturnToWorkRequested,$"Reviewed return-to-work job {id}; ticket 12451.");
        var done=E(4,SecurityEventType.ReturnToWorkCompleted,$"Return-to-work job {id} completed; ticket 12451.");
        SecurityEvent[] history=[start,reset,fail,retry,done];Assert.Null(TicketUpdateEvidence.From(reset,history));
        var pending=TicketUpdateEvidence.From(fail,history)!;var complete=TicketUpdateEvidence.From(done,history)!;
        Assert.Equal(pending.EpisodeKey,complete.EpisodeKey);Assert.Equal("return-to-work:"+id,complete.EpisodeKey);
        var store=new TicketUpdateStore(Path.Combine(_folder,"tickets.json"));Directory.CreateDirectory(_folder);store.Add(pending);store.Add(complete);
        Assert.Single(store.Load().Where(j=>j.State=="Pending"));Assert.Contains("successfully completed",store.Load().Single(j=>j.State=="Pending").Summary);
        var independent=E(5,SecurityEventType.PasswordResetCompleted,reset.Detail);Assert.NotNull(TicketUpdateEvidence.From(independent,history));
    }
    public void Dispose(){if(Directory.Exists(_folder))Directory.Delete(_folder,true);}
}
