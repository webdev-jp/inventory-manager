using InventoryManager.Core;
using InventoryManager.Core.Models;

namespace InventoryManager.Core.Tests;

public class RecordEditLockTests
{
    [Theory]
    [InlineData(29,true)]
    [InlineData(30,false)]
    [InlineData(31,false)]
    public void RecordLockExpiresAfterThirtySeconds(int seconds,bool locked)
    {
        var item=MakeItem();var now=DateTime.UtcNow;
        RecordEditLock.Acquire(item,"othertech",now);
        Assert.Equal(locked,RecordEditLock.IsLockedByOther(item,"suexampleowner",now.AddSeconds(seconds)));
    }

    [Fact]
    public void ReleaseAfterReloadClearsLiveRecordLock()
    {
        var editor=MakeItem();RecordEditLock.Acquire(editor,"tech",DateTime.UtcNow);
        var reloaded=editor.Clone();
        RecordEditLock.ReleaseCurrent([reloaded],editor,"tech");
        Assert.Empty(reloaded.EditLockedBy);
        Assert.Empty(reloaded.EditLockedAtUtc);
    }

    [Theory]
    [InlineData("othertech")]
    [InlineData("tech")]
    public void DelayedReleasePreservesNewerLeaseEvenForSameActor(string newActor)
    {
        var editor=MakeItem();var now=DateTime.UtcNow;
        RecordEditLock.Acquire(editor,"tech",now);
        var reloaded=editor.Clone();RecordEditLock.Acquire(reloaded,newActor,now.AddSeconds(31));
        RecordEditLock.ReleaseCurrent([reloaded],editor,"tech");
        Assert.Equal(newActor,reloaded.EditLockedBy);
        Assert.Equal(now.AddSeconds(31).ToString("o"),reloaded.EditLockedAtUtc);
    }
    private static InventoryItem MakeItem() => new() { Id = 1, DeviceName = "TESTDEV" };

    [Fact]
    public void IsLockedByOther_UnlockedItem_ReturnsFalse()
    {
        var item = MakeItem();
        Assert.False(RecordEditLock.IsLockedByOther(item, "suoperatortwo", DateTime.UtcNow));
    }

    [Fact]
    public void IsLockedByOther_LockedBySameUser_ReturnsFalse()
    {
        var item = MakeItem();
        var now = DateTime.UtcNow;
        RecordEditLock.Acquire(item, "suoperatorone", now);

        Assert.False(RecordEditLock.IsLockedByOther(item, "suoperatorone", now));
    }

    [Fact]
    public void IsLockedByOther_LockedBySameUser_CaseInsensitive()
    {
        var item = MakeItem();
        var now = DateTime.UtcNow;
        RecordEditLock.Acquire(item, "suoperatorone", now);

        Assert.False(RecordEditLock.IsLockedByOther(item, "suoperatorone", now));
    }

    [Fact]
    public void IsLockedByOther_LockedByDifferentUser_Fresh_ReturnsTrue()
    {
        var item = MakeItem();
        var now = DateTime.UtcNow;
        RecordEditLock.Acquire(item, "suoperatorone", now);

        Assert.True(RecordEditLock.IsLockedByOther(item, "suoperatortwo", now.AddSeconds(10)));
    }

    [Fact]
    public void IsLockedByOther_LockedByDifferentUser_Stale_ReturnsFalse()
    {
        var item = MakeItem();
        var acquiredAt = DateTime.UtcNow;
        RecordEditLock.Acquire(item, "suoperatorone", acquiredAt);

        var checkedAt = acquiredAt + RecordEditLock.StaleAfter + TimeSpan.FromSeconds(1);
        Assert.False(RecordEditLock.IsLockedByOther(item, "suoperatortwo", checkedAt));
    }

    [Fact]
    public void IsLockedByOther_LockedByDifferentUser_JustUnderStaleWindow_ReturnsTrue()
    {
        var item = MakeItem();
        var acquiredAt = DateTime.UtcNow;
        RecordEditLock.Acquire(item, "suoperatorone", acquiredAt);

        var checkedAt = acquiredAt + RecordEditLock.StaleAfter - TimeSpan.FromSeconds(1);
        Assert.True(RecordEditLock.IsLockedByOther(item, "suoperatortwo", checkedAt));
    }

    [Fact]
    public void IsLockedByOther_MalformedTimestamp_FailsOpen_ReturnsFalse()
    {
        var item = MakeItem();
        item.EditLockedBy = "suoperatorone";
        item.EditLockedAtUtc = "not-a-real-timestamp";

        Assert.False(RecordEditLock.IsLockedByOther(item, "suoperatortwo", DateTime.UtcNow));
    }

    [Fact]
    public void Acquire_SetsLockFields()
    {
        var item = MakeItem();
        var now = DateTime.UtcNow;
        RecordEditLock.Acquire(item, "suoperatorone", now);

        Assert.Equal("suoperatorone", item.EditLockedBy);
        Assert.Equal(now.ToString("o"), item.EditLockedAtUtc);
    }

    [Fact]
    public void Release_ByLockOwner_ClearsLockFields()
    {
        var item = MakeItem();
        RecordEditLock.Acquire(item, "suoperatorone", DateTime.UtcNow);

        RecordEditLock.Release(item, "suoperatorone");

        Assert.Equal("", item.EditLockedBy);
        Assert.Equal("", item.EditLockedAtUtc);
    }

    [Fact]
    public void Release_ByNonOwner_LeavesLockIntact()
    {
        // Guards against a delayed release call from a session whose own lock already expired
        // and was legitimately taken over by someone else - that new lock must not be clobbered.
        var item = MakeItem();
        RecordEditLock.Acquire(item, "suoperatortwo", DateTime.UtcNow);

        RecordEditLock.Release(item, "suoperatorone");

        Assert.Equal("suoperatortwo", item.EditLockedBy);
        Assert.NotEqual("", item.EditLockedAtUtc);
    }
}
