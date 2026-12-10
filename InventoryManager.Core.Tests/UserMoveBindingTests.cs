using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tests;

public class UserMoveBindingTests
{
    private static UserNameSnapshot User(string dn)=>new("dc.example.local","S-1-5-21-1-2-3-1100",Guid.NewGuid().ToString("D"),"anchor",dn,"sampleu","sampleu@example.org","sampleu@example.org",[],new("Sample","Exampleperson","Exampleperson, Sample"));
    [Theory]
    [InlineData("CN=Exampleperson\\, Sample,OU=Disabled users,DC=example,DC=local","CN=Exampleperson\\, Sample")]
    [InlineData("CN=Back\\\\slash\\, Person,OU=Disabled users,DC=example,DC=local","CN=Back\\\\slash\\, Person")]
    [InlineData("CN=Ordinary Name,CN=Users,DC=example,DC=local","CN=Ordinary Name")]
    public void MoveUsesDnBindingAndKeepsTheEscapedRelativeName(string dn,string expectedRdn)
    {
        var binding=UserMoveBinding.From(User(dn));
        Assert.Equal("LDAP://dc.example.local/"+dn,binding.SourcePath);Assert.DoesNotContain("<GUID=",binding.SourcePath);
        Assert.Equal(expectedRdn,binding.RelativeName);
    }
    [Fact]
    public void AdsiPathEscapesSlashWithoutChangingTheRdn()
    {
        var binding=UserMoveBinding.From(User("CN=Name/Team,OU=Staff,DC=example,DC=local"));
        Assert.Contains("CN=Name\\/Team,",binding.SourcePath);Assert.Equal("CN=Name/Team",binding.RelativeName);
    }
    [Fact]
    public void MissingDnOrServerCannotProduceMoveTarget()
    {
        Assert.Throws<InvalidOperationException>(()=>UserMoveBinding.From(User("<GUID=11111111-1111-1111-1111-111111111111>")));
        Assert.Throws<InvalidOperationException>(()=>UserMoveBinding.From(User("CN=Name,OU=Staff,DC=example,DC=local") with{Server="LDAP://untrusted/path"}));
    }
}
