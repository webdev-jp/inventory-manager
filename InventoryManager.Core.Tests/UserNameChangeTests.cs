using System.Text.Json;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public class UserNameChangeTests
{
    private static UserNameSnapshot Snapshot()=>new("dc.example.local","S-1-5-21-1-2-3-1100",Guid.NewGuid().ToString("D"),"anchor","CN=Jane Doe,OU=Staff,DC=example,DC=local","jdoe","jdoe@example.org","jdoe@example.org",["SMTP:jdoe@example.org","smtp:jane@example.org"],new("Jane","Doe","Jane Doe"));
    private static (FakeAdService Ad,RecordingSecurityAudit Audit,UserNameSnapshot Snapshot,UserNameChangeService Service) Setup(string actor="suexampleowner")
    {
        var ad=new FakeAdService{Credentials=AdCredentialContext.FromPlainText("Contoso\\suexampleowner","fake-secret")};
        ad.Users["jdoe"]=new("jdoe","CN=Jane Doe,OU=Staff,DC=example,DC=local","Jane","Doe",true,null,"","","");
        var snapshot=Snapshot();ad.NameSnapshots["jdoe"]=snapshot;var audit=new RecordingSecurityAudit();return(ad,audit,snapshot,new(ad,audit,actor));
    }
    [Fact]
    public void ChangesOnlyNamesAndKeepsAccountAndEmails()
    {
        var (ad,audit,before,service)=Setup();var names=new UserNameValues("Jane","O’Brien","Jane O’Brien");
        var after=service.Apply(before,names,"12451");Assert.Equal(names,after.Names);Assert.True(UserNameChangePolicy.SameIdentityAndEmail(before,after));Assert.Single(ad.NameChangeCalls);
        Assert.Contains(audit.Events,e=>e.Type==SecurityEventType.UserNameChangeRequested&&e.Detail.Contains("Jane Doe"));
        Assert.Contains(audit.Events,e=>e.Type==SecurityEventType.UserNameChangeCompleted&&e.Detail.Contains("Pending synchronization"));
        Assert.All(audit.Events,e=>Assert.DoesNotContain("fake-secret",e.Detail));
    }
    [Theory]
    [InlineData("suexampletech2")][InlineData("exampleowner")][InlineData("suexampleowner2")]
    public void OtherActorsCannotLoadOrChange(string actor)
    {
        var (ad,_,before,service)=Setup(actor);Assert.Throws<UnauthorizedAccessException>(()=>service.Load("jdoe"));Assert.Throws<UnauthorizedAccessException>(()=>service.Apply(before,new("Jane","Smith","Jane Smith"),"12451"));Assert.Empty(ad.NameChangeCalls);
    }
    [Fact]
    public void PreviewChangesAndMissingTicketsBlockBeforeWrite()
    {
        var (ad,_,before,service)=Setup();ad.NameSnapshots["jdoe"]=before with{Mail="different@example.org"};
        Assert.Throws<InvalidOperationException>(()=>service.Apply(before,new("Jane","Smith","Jane Smith"),"12451"));Assert.Empty(ad.NameChangeCalls);
        ad.NameSnapshots["jdoe"]=before;
        using var policy=TicketRequirement.TestConfiguration(()=>throw new TicketRequiredException());
        Assert.Throws<TicketRequiredException>(()=>service.Apply(before,new("Jane","Smith","Jane Smith"),""));Assert.Empty(ad.NameChangeCalls);
    }
    [Fact]
    public void NoOpAndInvalidNameCannotWrite()
    {
        var (ad,_,before,service)=Setup();Assert.Throws<InvalidOperationException>(()=>service.Apply(before,before.Names,"12451"));
        Assert.Throws<ArgumentException>(()=>service.Apply(before,new("Jane","Smith","Name\r\nInjected"),"12451"));Assert.Empty(ad.NameChangeCalls);
    }
    [Fact]
    public void MismatchedReadbackIsNeverReportedAsSuccess()
    {
        var (ad,audit,before,service)=Setup();ad.NameChangeOverride=(s,v)=>s with{Names=v,UserPrincipalName="changed@example.org"};
        Assert.Throws<InvalidOperationException>(()=>service.Apply(before,new("Jane","Smith","Jane Smith"),"12451"));
        Assert.DoesNotContain(audit.Events,e=>e.Type==SecurityEventType.UserNameChangeCompleted);Assert.Contains(audit.Events,e=>e.Type==SecurityEventType.UserNameChangeFailed);
    }
    [Fact]
    public void AliasesAreAnUnorderedButExactProtectedSet()
    {
        var before=Snapshot();Assert.True(UserNameChangePolicy.SameIdentityAndEmail(before,before with{ProxyAddresses=before.ProxyAddresses.Reverse().ToArray()}));
        Assert.False(UserNameChangePolicy.SameIdentityAndEmail(before,before with{ProxyAddresses=["SMTP:changed@example.org"]}));
        Assert.False(UserNameChangePolicy.SameIdentityAndEmail(before,before with{ConsistencyGuid="other"}));
        Assert.False(UserNameChangePolicy.SameIdentityAndEmail(before,before with{DistinguishedName="CN=Other,DC=example,DC=local"}));
        Assert.Equal(UserNameChangeTicketMessage.Fingerprint(before),UserNameChangeTicketMessage.Fingerprint(before with{ProxyAddresses=before.ProxyAddresses.Reverse().ToArray(),Server="other-dc.example.local"}));
        Assert.NotEqual(UserNameChangeTicketMessage.Fingerprint(before),UserNameChangeTicketMessage.Fingerprint(before with{Names=new("Jane","Smith","Jane Smith")}));
    }
    [Fact]
    public void CloudVerificationRequiresSameSynchronizedIdentityAndNames()
    {
        var before=Snapshot();var values=new UserNameValues("Jane","Smith","Jane Smith");
        JsonDocument Cloud(string sid,string display)=>JsonDocument.Parse(JsonSerializer.Serialize(new{onPremisesSecurityIdentifier=sid,userPrincipalName=before.UserPrincipalName,mail=before.Mail,onPremisesSyncEnabled=true,givenName=values.FirstName,surname=values.LastName,displayName=display}));
        using var correct=Cloud(before.Sid,values.DisplayName);Assert.True(UserNameCloudVerifier.Matches(before,values,correct.RootElement));
        using var pending=Cloud(before.Sid,"Jane Doe");Assert.False(UserNameCloudVerifier.Matches(before,values,pending.RootElement));
        using var wrong=Cloud("other-sid",values.DisplayName);Assert.Throws<InvalidOperationException>(()=>UserNameCloudVerifier.Matches(before,values,wrong.RootElement));
    }
    [Fact]
    public void PendingNameSynchronizationCannotOfferTicketClosure()
    {
        var job=new TicketUpdate("id","suexampleowner","jdoe","User name changed","Name updated in AD. Microsoft 365 synchronization is pending.","IT00012451",DateTimeOffset.UtcNow);
        Assert.False(HappyFoxTicketRouting.CanOfferClosure(job));Assert.Empty(HappyFoxTicketRouting.ReplyCommand(job,true));
        var customerMessage=UserNameChangeTicketMessage.Create(new("Jane","Doe","Jane Doe"),new("Jane","Smith","Jane Smith"));
        Assert.False(HappyFoxTicketRouting.CanOfferClosure(job with{Summary=customerMessage}));
    }
}
