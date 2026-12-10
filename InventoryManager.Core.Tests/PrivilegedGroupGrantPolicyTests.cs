using InventoryManager.Core.Ad;

namespace InventoryManager.Core.Tests;

public class PrivilegedGroupGrantPolicyTests
{
    [Fact]
    public void IsAllowed_UsernameOnList_ReturnsTrue()
    {
        Assert.True(PrivilegedGroupGrantPolicy.IsAllowed("suexampletech3", ["suexampletech3", "suexampletech4"]));
    }

    [Fact]
    public void IsAllowed_CaseInsensitive()
    {
        Assert.True(PrivilegedGroupGrantPolicy.IsAllowed("SUEXAMPLETECH3", ["suexampletech3"]));
    }

    [Fact]
    public void IsAllowed_UsernameNotOnList_ReturnsFalse()
    {
        Assert.False(PrivilegedGroupGrantPolicy.IsAllowed("ordinarysu", ["suexampletech3", "suexampletech4"]));
    }

    [Fact]
    public void IsAllowed_EmptyList_DeniesEveryone()
    {
        Assert.False(PrivilegedGroupGrantPolicy.IsAllowed("suexampletech3", []));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void IsAllowed_NullOrWhitespaceUsername_ReturnsFalse(string? username)
    {
        Assert.False(PrivilegedGroupGrantPolicy.IsAllowed(username, ["suexampletech3"]));
    }

    [Fact]
    public void IsAllowed_NoListPassed_UsesRealProductionList()
    {
        // Pins the two synthetic accounts selected for this fixture so an accidental future edit to
        // AllowedPrivilegedGroupGranters is caught either direction - losing a name, or someone
        // else being added without an explicit decision to do so.
        Assert.True(PrivilegedGroupGrantPolicy.IsAllowed("suexampletech3"));
        Assert.True(PrivilegedGroupGrantPolicy.IsAllowed("suexampletech4"));
        Assert.False(PrivilegedGroupGrantPolicy.IsAllowed("someone-else"));
    }
}
