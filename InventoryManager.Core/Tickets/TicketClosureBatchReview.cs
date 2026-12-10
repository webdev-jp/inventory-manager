using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tickets;

/// <summary>A short-lived decision for one explicitly reviewed processing batch, never a session-wide approval.</summary>
public sealed class TicketClosureBatchReview(IReadOnlyList<TicketUpdate> batch)
{
    private readonly Dictionary<string,Task<bool>> _decisions=new(StringComparer.Ordinal);
    public IReadOnlyList<TicketUpdate> Related(TicketUpdate job)=>batch.Where(j=>
        j.Actor.Equals(job.Actor,StringComparison.OrdinalIgnoreCase)&&j.Machine.Equals(job.Machine,StringComparison.OrdinalIgnoreCase)&&
        TicketReference.Normalize(j.Ticket).Equals(TicketReference.Normalize(job.Ticket),StringComparison.OrdinalIgnoreCase)&&
        HappyFoxTicketRouting.CanOfferClosure(j)).ToArray();
    public Task<bool> Review(TicketUpdate job,TicketMail source,Func<IReadOnlyList<TicketUpdate>,Task<bool>> prompt)
    {
        if(!HappyFoxTicketRouting.IsClosePromptPilot(job.Actor)||!HappyFoxTicketRouting.CanOfferClosure(job)||job.Ticket.Length==0||
            !LoanerTicketMessage.Matches(source.Subject,job.Ticket))return Task.FromResult(false);
        var key=string.Join("\n",job.Actor.ToLowerInvariant(),job.Machine.ToLowerInvariant(),TicketReference.Normalize(job.Ticket),source.StoreId,
            source.ConversationId.Length>0?"thread:"+source.ConversationId:"message:"+source.EntryId,(source.ReplyAddress.Length>0?source.ReplyAddress:source.Sender).ToLowerInvariant());
        lock(_decisions)
        {
            if(_decisions.TryGetValue(key,out var decision))return decision;
            var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);_decisions.Add(key,completion.Task);
            _=Complete();return completion.Task;
            async Task Complete(){try{completion.SetResult(await prompt(Related(job)));}catch(Exception ex){completion.SetException(ex);}}
        }
    }
}
