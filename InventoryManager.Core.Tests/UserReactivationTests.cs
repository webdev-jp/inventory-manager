using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public class UserReactivationTests
{
    private const string OldOu="OU=Disabled Users,DC=example,DC=local";
    private const string NewOu="OU=Staff,DC=example,DC=local";
    private static (FakeAdService Ad,RecordingSecurityAudit Audit,UserReactivationSnapshot Before,UserReactivationService Service) Setup()
    {
        var ad=new FakeAdService{Credentials=AdCredentialContext.FromPlainText("Contoso\\support","fake-secret")};
        ad.Users["jdoe"]=new("jdoe","CN=Jane Doe,"+OldOu,"Jane","Doe",false,null,"","","");
        var id=new UserNameSnapshot("dc.example.local","S-1-5-21-1-2-3-1100",Guid.NewGuid().ToString("D"),"anchor","CN=Jane Doe,"+OldOu,
            "jdoe","jdoe@example.org","jdoe@example.org",["SMTP:jdoe@example.org"],new("Jane","Doe","Jane Doe"));
        var before=new UserReactivationSnapshot(id,OldOu,false,123);
        ad.ReactivationSnapshots["jdoe"]=before;
        ad.ExistingOrganizationalUnits.Add(NewOu);
        var audit=new RecordingSecurityAudit();return(ad,audit,before,new(ad,audit,"support"));
    }

    [Fact]
    public void ReturningEmployeeKeepsIdentityAndUsesSelectedOuAndUnlock()
    {
        var (ad,audit,before,service)=Setup();Assert.Equal(before,service.Load("jdoe"));
        var result=service.Apply(before,NewOu,true,"12451");
        Assert.True(result.Enabled);Assert.Equal(NewOu,result.ParentDn);Assert.Equal(0,result.LockoutTime);
        Assert.True(UserNameChangePolicy.SameIdentityAndEmail(before.Identity,result.Identity with{DistinguishedName=before.Identity.DistinguishedName}));
        var call=Assert.Single(ad.ReactivationCalls);Assert.Equal(NewOu,call.Ou);Assert.True(call.Unlock);
        Assert.Empty(ad.ResetPasswords);Assert.Empty(ad.GroupMemberships);
        Assert.Equal(new[]{SecurityEventType.UserReactivationRequested,SecurityEventType.UserReactivationCompleted},audit.Events.Select(e=>e.Type));
        Assert.All(audit.Events,e=>Assert.DoesNotContain("fake-secret",e.Detail));
    }

    [Fact]
    public void OptionalMoveAndUnlockCanBeLeftOff()
    {
        var (ad,_,before,service)=Setup();
        var result=service.Apply(before,null,false,"12451");
        Assert.Equal(OldOu,result.ParentDn);Assert.Equal(123,result.LockoutTime);
        Assert.False(Assert.Single(ad.ReactivationCalls).Unlock);
    }

    [Theory]
    [InlineData("sid")][InlineData("guid")][InlineData("mail")][InlineData("ou")][InlineData("enabled")]
    public void ChangedPreviewCannotWrite(string change)
    {
        var (ad,_,before,service)=Setup();
        ad.ReactivationSnapshots["jdoe"]=change switch{
            "sid"=>before with{Identity=before.Identity with{Sid="S-1-5-21-1-2-3-9999"}},
            "guid"=>before with{Identity=before.Identity with{ObjectGuid=Guid.NewGuid().ToString("D")}},
            "mail"=>before with{Identity=before.Identity with{Mail="other@example.org"}},
            "ou"=>before with{ParentDn=NewOu},_=>before with{Enabled=true}};
        Assert.Throws<InvalidOperationException>(()=>service.Apply(before,NewOu,true,"12451"));Assert.Empty(ad.ReactivationCalls);
    }

    [Fact]
    public void MissingTicketOrUnknownOuCannotWrite()
    {
        var (ad,_,before,service)=Setup();
        Assert.Throws<TicketRequiredException>(()=>service.Apply(before,NewOu,true,""));
        Assert.Throws<InvalidOperationException>(()=>service.Apply(before,"OU=Unknown,DC=example,DC=local",true,"12451"));
        Assert.Empty(ad.ReactivationCalls);
    }

    [Fact]
    public void ExplicitCredentialsAndFreshProtectionCheckAreRequired()
    {
        var (ad,_,before,service)=Setup();ad.Credentials=null;
        Assert.Throws<UnauthorizedAccessException>(()=>service.Load("jdoe"));
        ad.Credentials=AdCredentialContext.FromPlainText("support","fake-secret");ad.PrivilegedUsers.Add("jdoe");
        Assert.Throws<InvalidOperationException>(()=>service.Apply(before,NewOu,true,"12451"));Assert.Empty(ad.ReactivationCalls);
    }

    [Theory]
    [InlineData("enabled")][InlineData("ou")][InlineData("unlock")][InlineData("identity")]
    public void PartialReadbackNeverReportsSuccess(string failure)
    {
        var (ad,audit,before,service)=Setup();
        ad.ReactivationOverride=(target,ou,unlock)=>target with{Enabled=failure!="enabled",ParentDn=failure=="ou"?OldOu:NewOu,
            LockoutTime=failure=="unlock"?123:0,Identity=target.Identity with{Mail=failure=="identity"?"other@example.org":target.Identity.Mail}};
        Assert.Throws<InvalidOperationException>(()=>service.Apply(before,NewOu,true,"12451"));
        Assert.Contains(audit.Events,e=>e.Type==SecurityEventType.UserReactivationFailed);
        Assert.DoesNotContain(audit.Events,e=>e.Type==SecurityEventType.UserReactivationCompleted);
    }

    [Fact]
    public void AdPermissionFailureRetainsFailureEvidence()
    {
        var (ad,audit,before,service)=Setup();
        ad.ReactivationOverride=(_,_,_)=>throw new UnauthorizedAccessException("OU move denied");
        Assert.Throws<UnauthorizedAccessException>(()=>service.Apply(before,NewOu,true,"12451"));
        Assert.Contains(audit.Events,e=>e.Type==SecurityEventType.UserReactivationFailed);
    }

    [Theory]
    [InlineData(SecurityEventType.UserReactivationCompleted)]
    [InlineData(SecurityEventType.UserReactivationFailed)]
    public void TicketEvidenceUsesNormalizedReferenceAndPreservesOutcome(SecurityEventType type)
    {
        var job=TicketUpdateEvidence.From(new("2026-11-20T15:00:00Z","support","PC",type,
            type==SecurityEventType.UserReactivationCompleted?SecuritySeverity.Info:SecuritySeverity.Warning,"jdoe","Ticket: 12451."),[])!;
        Assert.Equal("IT00012451",job.Ticket);Assert.Equal("Pending",job.State);
        Assert.StartsWith("Asset Management: User Reactivation ",HappyFoxTicketRouting.NewTicketSubject(job));
        Assert.False(job.VerifiedForClosure);Assert.False(HappyFoxTicketRouting.ShouldClose(job));
        if(type==SecurityEventType.UserReactivationFailed)Assert.Contains("not fully confirmed",job.Summary);
        else Assert.Contains("licenses",job.Summary);
    }
}
