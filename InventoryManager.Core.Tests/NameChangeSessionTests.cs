using System.Net;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Ad;
using InventoryManager.Core.Security;

namespace InventoryManager.Core.Tests;

public class NameChangeSessionTests
{
    private sealed class CloudHandler : HttpMessageHandler
    {
        public UserNameSnapshot Target=null!;public int Posts;public bool Pending,WrongIdentity,ReturnFalse;public HttpStatusCode PostStatus=HttpStatusCode.OK;
        public Guid CloudId=Guid.NewGuid();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer",request.Headers.Authorization?.Scheme);
            if(request.Method==HttpMethod.Get)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{id=CloudId.ToString(),onPremisesSecurityIdentifier=WrongIdentity?"wrong":Target.Sid,onPremisesSyncEnabled=true,userPrincipalName=Target.UserPrincipalName,mail=Target.Mail,givenName=Target.Names.FirstName,surname=Target.Names.LastName,displayName=Pending?"Old name":Target.Names.DisplayName}))});
            Assert.Equal(HttpMethod.Post,request.Method);Assert.EndsWith($"/users/{CloudId:D}/revokeSignInSessions",request.RequestUri!.AbsolutePath);Assert.Equal("application/json",request.Content!.Headers.ContentType!.MediaType);Posts++;
            return Task.FromResult(new HttpResponseMessage(PostStatus){Content=new StringContent(ReturnFalse?"{\"value\":false}":"{\"value\":true}",Encoding.UTF8,"application/json")});
        }
    }
    private static (FakeAdService Ad,RecordingSecurityAudit Audit,UserNameSnapshot Snapshot,CloudHandler Handler) Setup()
    {
        var ad=new FakeAdService{Credentials=AdCredentialContext.FromPlainText("suexampleowner","fake-secret","Contoso")};ad.Users["jdoe"]=new("jdoe","CN=Jane,DC=fake,DC=local","Jane","Smith",true,null,"","","");
        var snapshot=new UserNameSnapshot("dc.fake.local","S-1-5-21-1-2-3-1100",Guid.NewGuid().ToString(),"anchor","CN=Jane,DC=fake,DC=local","jdoe","jdoe@fake.local","jdoe@fake.local",["SMTP:jdoe@fake.local"],new("Jane","Smith","Jane Smith"));ad.NameSnapshots["jdoe"]=snapshot;
        return(ad,new(),snapshot,new(){Target=snapshot});
    }
    [Fact]
    public async Task RevokesOnlyTheVerifiedCloudObjectAfterMatchingTheNewName()
    {
        var (ad,audit,target,handler)=Setup();await new NameChangeSessionService(ad,audit,"suexampleowner",handler).RevokeMicrosoft365Async(target,"fake-token","12451");
        Assert.Equal(1,handler.Posts);Assert.Contains(audit.Events,e=>e.Type==SecurityEventType.NameChangeCloudSignOutAccepted);Assert.All(audit.Events,e=>{Assert.DoesNotContain("fake-token",e.Detail);Assert.DoesNotContain("fake-secret",e.Detail);});
    }
    [Theory]
    [InlineData(true,false)][InlineData(false,true)]
    public async Task PendingNamesAndWrongIdentitiesNeverRevoke(bool pending,bool wrong)
    {
        var (ad,audit,target,handler)=Setup();handler.Pending=pending;handler.WrongIdentity=wrong;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new NameChangeSessionService(ad,audit,"suexampleowner",handler).RevokeMicrosoft365Async(target,"fake-token","12451"));Assert.Equal(0,handler.Posts);
    }
    [Fact]
    public async Task DeniedOrFalseResponsesDoNotClaimSuccessfulSignOut()
    {
        foreach(var denied in new[]{true,false}){
            var (ad,audit,target,handler)=Setup();handler.PostStatus=denied?HttpStatusCode.Forbidden:HttpStatusCode.OK;handler.ReturnFalse=!denied;
            await Assert.ThrowsAsync<InvalidOperationException>(()=>new NameChangeSessionService(ad,audit,"suexampleowner",handler).RevokeMicrosoft365Async(target,"fake-token","12451"));
            Assert.DoesNotContain(audit.Events,e=>e.Type==SecurityEventType.NameChangeCloudSignOutAccepted);Assert.Contains(audit.Events,e=>e.Type==SecurityEventType.NameChangeSessionSignOutFailed);
        }
    }
    [Fact]
    public async Task OtherActorsCannotRevokeOrLogOffWindows()
    {
        var (ad,audit,target,handler)=Setup();var service=new NameChangeSessionService(ad,audit,"suexampletech2",handler);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.RevokeMicrosoft365Async(target,"fake-token","12451"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.SignOutWindowsAsync(target,"PC","12451"));Assert.Equal(0,handler.Posts);
    }
    [Theory]
    [InlineData("PC;logoff")][InlineData("\\\\PC")][InlineData("PC\r\nother")]
    public async Task WindowsHostnamesCannotInjectCommands(string hostname)
    {
        var (ad,audit,target,handler)=Setup();await Assert.ThrowsAsync<ArgumentException>(()=>new NameChangeSessionService(ad,audit,"suexampleowner",handler).SignOutWindowsAsync(target,hostname,"12451"));
        Assert.DoesNotContain(audit.Events,e=>e.Type==SecurityEventType.NameChangeWindowsSignOutRequested);
    }
}
