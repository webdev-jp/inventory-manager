using InventoryManager.Core.Onboarding;

namespace InventoryManager.Core.Tests;

public sealed class OnboardingSyncScopeTests
{
    [Theory]
    [InlineData("OU=IT,OU=System Apps,DC=contoso,DC=local", true)]
    [InlineData("OU=Interns,OU=IT,OU=System Apps,DC=contoso,DC=local", true)]
    [InlineData("ou=it,ou=system apps,dc=Contoso,dc=LOCAL", true)]
    [InlineData("OU=Other IT,OU=System Apps,DC=contoso,DC=local", false)]
    [InlineData("OU=System Apps,DC=contoso,DC=local", false)]
    [InlineData("OU=Example North,DC=contoso,DC=local", false)]
    public void ExcludedFoldersAlsoExcludeTheirDescendantsOnly(string ou, bool expected)
    {
        Assert.Equal(expected, OnboardingAutomation.IsExcluded(ou,
            ["OU=IT,OU=System Apps,DC=contoso,DC=local"]));
    }

    [Fact]
    public void ReadsPublishedServerExclusionsBesideInventory()
    {
        var folder=Directory.CreateTempSubdirectory("onboarding-sync-scope-");
        var scope=Path.Combine(folder.FullName,"onboarding-sync-scope.json");
        try
        {
            File.WriteAllText(scope,"{\"ExcludedOrganizationalUnits\":[\"OU=IT,DC=contoso,DC=local\"]}");
            Assert.Equal(["OU=IT,DC=contoso,DC=local"],OnboardingAutomation.ExcludedOus(Path.Combine(folder.FullName,"inventory.json")));
        }
        finally { File.Delete(scope); folder.Delete(); }
    }
}
