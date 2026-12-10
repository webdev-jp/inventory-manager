using InventoryManager.Core.Tickets;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tests;

public class TicketClosureBatchReviewTests
{
    private static TicketUpdate Job(string id,string action="Inventory records updated",string ticket="IT00012673")=>
        new(id,"suexampleowner","sampleu",action,"Confirmed",ticket,DateTimeOffset.UtcNow,Machine:"PC");
    private static TicketMail Mail()=>new("entry","store","Ticket #IT00012673","helpdesk@example.org","conversation",DateTime.UtcNow,"ticket@example.org");
    [Theory]
    [InlineData(true)][InlineData(false)]
    public async Task RelatedTransferAndInventoryUpdatesAskOnceForEitherDecision(bool decision)
    {
        var first=Job("transfer","User transfer tasks processed");var second=Job("inventory");
        var review=new TicketClosureBatchReview([first,second]);var calls=0;
        Task<bool> Prompt(IReadOnlyList<TicketUpdate> related){calls++;Assert.Equal(2,related.Count);return Task.FromResult(decision);}
        Assert.Equal(decision,await review.Review(first,Mail(),Prompt));Assert.Equal(decision,await review.Review(second,Mail(),Prompt));Assert.Equal(1,calls);
    }
    [Fact]
    public async Task NewBatchOrAnotherReplyThreadRequiresFreshApproval()
    {
        var job=Job("one");var calls=0;Task<bool> Prompt(IReadOnlyList<TicketUpdate> _){calls++;return Task.FromResult(true);}
        var review=new TicketClosureBatchReview([job]);await review.Review(job,Mail(),Prompt);
        await review.Review(job,Mail() with{ConversationId="different"},Prompt);
        await review.Review(job,Mail() with{ReplyAddress="another@example.org"},Prompt);
        await new TicketClosureBatchReview([job]).Review(job,Mail(),Prompt);Assert.Equal(4,calls);
    }
    [Fact]
    public async Task FailedOrUnverifiedActionsCannotInheritCloseApproval()
    {
        var good=Job("good");var failed=Job("bad","Device Transfer Failed");var reset=Job("partial","Password Reset Completed");
        var review=new TicketClosureBatchReview([good,failed,reset]);
        Assert.True(await review.Review(good,Mail(),related=>{Assert.Single(related);return Task.FromResult(true);}));
        Assert.False(await review.Review(failed,Mail(),_=>throw new Exception("Failure prompted")));
        Assert.False(await review.Review(reset,Mail(),_=>throw new Exception("Unverified reset prompted")));
    }
    [Fact]
    public async Task ConcurrentCallbacksShareThePendingDecision()
    {
        var job=Job("one");var review=new TicketClosureBatchReview([job]);var answer=new TaskCompletionSource<bool>();var calls=0;
        var first=review.Review(job,Mail(),_=>{calls++;return answer.Task;});var second=review.Review(job,Mail(),_=>throw new Exception("Duplicate prompt"));
        answer.SetResult(false);Assert.False(await first);Assert.False(await second);Assert.Equal(1,calls);
    }
}
