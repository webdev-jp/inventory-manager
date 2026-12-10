using InventoryManager.Core.Ad;
using InventoryManager.Core.Onboarding;

namespace InventoryManager.Core.Tests;

public class ImportedManagerResolverTests
{
    private static FakeAdService Setup()
    {
        var ad=new FakeAdService();var dn="CN=Testemployee\\, Miguel,OU=Staff,DC=example,DC=local";
        ad.AllPeople.Add(new("testemployee","Miguel","Testemployee","Testemployee, Miguel",true,"Manager","","","",dn,"testemployee@example.org",null,null,null));
        ad.Users["testemployee"]=new("testemployee",dn,"Miguel","Testemployee",true,null,"","","");return ad;
    }
    [Theory]
    [InlineData("Miguel Testemployee")][InlineData(" TESTEMPLOYEE,   miguel ")][InlineData("testemployee")][InlineData("testemployee@example.org")]
    public void ExactUniqueManagerIsLinkedAndRefreshed(string name)=>Assert.Equal("testemployee",ImportedManagerResolver.Resolve(Setup(),name)?.SamAccountName);
    [Theory]
    [InlineData("Miguel")][InlineData("Acun")][InlineData("")]
    public void PartialOrMissingNameRequiresExplicitSelection(string name)=>Assert.Null(ImportedManagerResolver.Resolve(Setup(),name));
    [Theory]
    [InlineData("Casey Li",true)]
    [InlineData("Li, Casey",true)]
    [InlineData("Cas Li",false)]
    [InlineData("Casey L",false)]
    public void ShortFormUsesCorroboratedAdNameAndRequiresUniqueAccount(string input, bool expected)
    {
        var ad = Setup();
        var person = ad.AllPeople[0] with { GivenName = "Casey", Surname = "Jordan Li", DisplayName = "Li, Casey Samira" };
        ad.AllPeople[0] = person;
        ad.Users[person.SamAccountName] = ad.Users[person.SamAccountName] with { GivenName = person.GivenName, Surname = person.Surname };
        Assert.Equal(expected, ImportedManagerResolver.Resolve(ad, input) is not null);
        ad.AllPeople.Add(person with { SamAccountName = "second", Surname = "Li", DisplayName = "Li, Casey" });
        Assert.Null(ImportedManagerResolver.Resolve(ad, input));
    }
    [Fact]
    public void DuplicateDisabledOrChangedManagerCannotBeChosenAutomatically()
    {
        var ad=Setup();ad.AllPeople.Add(ad.AllPeople[0] with{SamAccountName="another"});Assert.Null(ImportedManagerResolver.Resolve(ad,"Miguel Testemployee"));
        ad=Setup();ad.Users["testemployee"]=ad.Users["testemployee"] with{Enabled=false};Assert.Null(ImportedManagerResolver.Resolve(ad,"Miguel Testemployee"));
        ad=Setup();ad.Users["testemployee"]=ad.Users["testemployee"] with{DistinguishedName="CN=Other,DC=example,DC=local"};Assert.Null(ImportedManagerResolver.Resolve(ad,"Miguel Testemployee"));
    }
}
