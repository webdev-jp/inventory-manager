using InventoryManager.Core.Security;
using InventoryManager.Core.Tickets;
namespace InventoryManager.Core.Tests;
public class TicketUpdateRecoveryTests
{
    private static SecurityEvent Reset()=>new("2026-12-03T14:04:22Z","suexampletech3","LAB-VC-L71",SecurityEventType.PasswordResetCompleted,SecuritySeverity.Info,"person","Task ticket: IT00012843; Password reset confirmed. Unlock confirmed: True. Change at next sign-in applied: False.");
    private static SecurityEvent Fail(SecurityEvent source,string error="The ticket folder has no matching Outlook sending account.")=>source with{TimestampUtc="2026-12-03T14:04:25Z",Type=SecurityEventType.TicketUpdateFailed,Severity=SecuritySeverity.Warning,Detail="Update "+TicketUpdateEvidence.Id(source)+": "+error};
    [Fact]public void MissingFailedResetAppearsWithoutResettingOrAutomaticallySending()
    {
        var source=Reset();var result=Assert.Single(TicketUpdateRecovery.MissingPasswordEmails([source,Fail(source)],[]));
        Assert.Equal(TicketUpdateEvidence.Id(source),result.Id);Assert.Equal("NeedsAttention",result.State);Assert.Equal("suexampletech3",result.Actor);Assert.Equal("LAB-VC-L71",result.Machine);Assert.Contains("Outlook sending account",result.Detail);Assert.DoesNotContain("Pending",result.State);
        Assert.Empty(TicketUpdateRecovery.MissingPasswordEmails([source,Fail(source)],[result]));
    }
    [Fact]public void AmbiguousSubmissionRemainsUnknownAndSubmittedOrCancelledStaysFinal()
    {
        var source=Reset();var failure=Fail(source,"Unexpected Outlook submission error");
        Assert.Equal("Unknown",Assert.Single(TicketUpdateRecovery.MissingPasswordEmails([source,failure],[])).State);
        foreach(var final in new[]{SecurityEventType.TicketUpdateSubmitted,SecurityEventType.TicketUpdateCancelled})
        {
            var evidence=failure with{Type=final};
            Assert.Equal(final==SecurityEventType.TicketUpdateSubmitted?"Submitted":"Cancelled",Assert.Single(TicketUpdateRecovery.MissingPasswordEmails([source,failure,evidence],[])).State);
        }
    }
    [Fact]public void FailureCannotBeAssociatedWithAnotherOperatorOrInventAnAction()
    {
        var source=Reset();Assert.Empty(TicketUpdateRecovery.MissingPasswordEmails([Fail(source)],[]));
        Assert.Empty(TicketUpdateRecovery.MissingPasswordEmails([source,Fail(source) with{Actor="othertech"}],[]));
    }
}