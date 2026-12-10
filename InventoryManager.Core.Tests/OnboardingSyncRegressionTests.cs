using System.Text;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
namespace InventoryManager.Core.Tests;

public class OnboardingSyncRegressionTests
{
    [Fact]
    public void ScopedSyncAuditPersistsJobIdentityAndDoesNotCreateTicketReply()
    {
        var folder=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try
        {
            var ledger=new SecurityEventLog(Path.Combine(folder,"security.jsonl"));
            IRequiredSecurityAudit audit=new OnboardingStepAudit(ledger,"job123");
            var e=audit.RecordRequired(SecurityEventType.DeltaSyncRequested,SecuritySeverity.Info,"suexampleowner","SYNC-SERVER","Initial sync requested");
            Assert.Contains("[Onboarding job: job123]",e.Detail);
            Assert.Single(ledger.ReadAll());Assert.True(ledger.Verify().IsIntact);
        }
        finally {Directory.Delete(folder,true);}
    }
    [Fact]
    public void MissingLedgerStillPreventsSync()
    {
        IRequiredSecurityAudit audit=new OnboardingStepAudit(NullSecurityAudit.Instance,"job123");
        Assert.Throws<InvalidOperationException>(()=>audit.RecordRequired(SecurityEventType.DeltaSyncRequested,SecuritySeverity.Info,"actor","server","sync"));
    }
    [Fact]
    public async Task CompletedHelperDoesNotWaitForBrowserToCloseInheritedOutputPipe()
    {
        using var stdout=new StreamReader(new OpenPipe());using var stderr=new StreamReader(new OpenPipe());
        using var guard=new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var errors=await HelperOutputReader.ReadAsync(stdout,stderr,Task.CompletedTask,_=>{},guard.Token);
        Assert.Equal("",errors);Assert.False(guard.IsCancellationRequested);
    }
    [Fact]
    public async Task OutputAndErrorsArePreservedOnNormalCompletion()
    {
        using var stdout=new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes("Usage country verified: US.\n")));
        using var stderr=new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes("warning\n")));
        var lines=new List<string>();
        var errors=await HelperOutputReader.ReadAsync(stdout,stderr,Task.CompletedTask,lines.Add,CancellationToken.None);
        Assert.Equal(["Usage country verified: US."],lines);Assert.Contains("warning",errors);
    }
    private sealed class OpenPipe:Stream
    {
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default){await Task.Delay(Timeout.Infinite,cancellationToken);return 0;}
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override void Flush()=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
