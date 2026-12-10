using InventoryManager.Core.Onboarding;

namespace InventoryManager.Core.Tests;

public class NewHireInboxTests
{
    private static NewHireRequestDraft Draft(string name="Avery Testwell")=>new(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),"Equipment or Facilities Form #IT00012675","sender@example.org",DateTime.UtcNow,DateTime.UtcNow,"Pending",name,"Supervisor","Staff","Office","Title","Code",new Dictionary<string,string>{{"Name of employee",name}});
    [Theory]
    [InlineData("Completed")][InlineData("Dismissed")]
    public void ProcessedNamesStaySuppressedEvenWhenMessageTicketAndFormChange(string status)
    {
        var folder=Path.Combine(Path.GetTempPath(),"HireHistory-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try{
            var store=new NewHireRequestQueueStore(Path.Combine(folder,"queue.json"));var first=Draft();store.AddNew([first]);store.SetStatus(first.Id,status,"suexampleowner");
            var changed=Draft("  AVERY   TESTWELL  ") with{Subject="Equipment or Facilities Form #IT00099999",FormFields=new Dictionary<string,string>{{"Name of employee","Avery Testwell"},{"Office","Different office"}}};
            Assert.Empty(store.AddNew([changed]));var history=store.GetAll().Single();Assert.Equal(status,history.Status);Assert.Equal("suexampleowner",history.ProcessedBy);Assert.NotNull(history.ProcessedUtc);
            store.SetStatus(first.Id,"Pending","suexampleowner");Assert.Single(store.GetAll().Where(r=>r.Status=="Pending"));Assert.Empty(store.AddNew([changed]));
            Assert.Equal(history.ProcessedUtc,store.GetAll().Single().ProcessedUtc);
        }finally{Directory.Delete(folder,true);}
    }
    [Fact]
    public void CompletingAnExistingDuplicateArchivesAllPendingCopiesWithoutDeletingHistory()
    {
        var folder=Path.Combine(Path.GetTempPath(),"HireHistory-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try{
            var path=Path.Combine(folder,"queue.json");var first=Draft();var duplicate=Draft("avery testwell");
            File.WriteAllText(path,System.Text.Json.JsonSerializer.Serialize(new[]{first,duplicate}));var store=new NewHireRequestQueueStore(path);
            store.SetStatus(first.Id,"Completed","operator");Assert.Equal(2,store.GetAll().Count);Assert.All(store.GetAll(),r=>Assert.Equal("Completed",r.Status));
            Assert.Empty(store.AddNew([Draft() with{Subject="New form #IT00088888"}]));
        }finally{Directory.Delete(folder,true);}
    }
    [Theory]
    [InlineData("New ticket: Equipment or Facilities Form [#86] #IT00012675")]
    [InlineData("Contoso New Hire Equipment/Facilities")]
    public void SupportsCurrentAndLegacyFormTitles(string subject)
    {
        var html="<table><tr><td>Name of employee</td><td>Avery Testwell</td></tr><tr><td>Supervisor</td><td>Example Manager</td></tr></table>";
        Assert.True(NewHireFormParser.TryParse(subject,html,"","sender@example.org",DateTime.Now,"key",out var request));
        Assert.Equal("Avery Testwell",request!.EmployeeName);
    }
    [Fact]
    public void UnrelatedMessagesAndFormsWithoutEmployeeNamesAreNotImported()
    {
        Assert.False(NewHireFormParser.TryParse("Equipment order","<table><tr><td>Name</td><td>Other</td></tr></table>","","",DateTime.Now,"key",out _));
        Assert.False(NewHireFormParser.TryParse(NewHireFormParser.CurrentFormTitle,"<table><tr><td>Notes</td><td>Example</td></tr></table>","","",DateTime.Now,"key",out _));
    }
    [Fact]
    public void TicketLaunchMatchesTheExactReferenceOrItsSavedForm()
    {
        var selected = Draft();
        var unrelated = Draft("Example Other") with { Subject = "Equipment or Facilities Form #IT000266750" };
        OnboardingPlan Plan(string ticket) => new(ticket, "Test", "Person", "", "", "", "", "Contoso", "testperson",
            "example.org", "", "", "", [], "", false, "", true, []);
        var linked = new OnboardingJob { Plan = Plan("NEW-previous"), EmailRequestId = selected.Id };
        var byTicket = new OnboardingJob { Plan = Plan("12675") };
        var different = new OnboardingJob { Plan = Plan("266750"), EmailRequestId = unrelated.Id };
        var matches = OnboardingTicketMatch.Find("#it12675", [selected, unrelated], [linked, byTicket, different]);
        Assert.Equal(selected, Assert.Single(matches.Requests));
        Assert.Equal(new[] { linked.Id, byTicket.Id }, matches.Jobs.Select(j => j.Id));
    }

    [Fact]
    public void ImportedPlainTextFormPrefillsEachFieldAndUsesOnlyTheSelectedTicket()
    {
        const string subject = "Equipment or Facilities Form [#86] #IT00012675";
        const string body = "Name of employee: Example Employee\r\nSupervisor of employee: Example Manager\r\nWork location: Example North\r\nJob Title: Example Role";
        var draft = OnboardingTicketMatch.ParseForm("12675", subject, "", body, DateTime.Now);
        Assert.NotNull(draft);
        Assert.Equal("Example Employee", draft.EmployeeName);
        Assert.Equal("Example Manager", draft.Supervisor);
        Assert.Equal("Example Role", draft.JobTitle);
        Assert.Equal("Example North", draft.WorkLocation);
        Assert.Null(OnboardingTicketMatch.ParseForm("266750", subject, "", body, DateTime.Now));
    }

    [Fact]
    public void RepeatedReadOrUnreadScansCannotAddTheSameTicketTwice()
    {
        var folder=Path.Combine(Path.GetTempPath(),"NewHireInboxTest-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try{
            var html="<table><tr><td>Name of employee</td><td>Avery Testwell</td></tr></table>";
            Assert.True(NewHireFormParser.TryParse("Equipment or Facilities Form #IT00012675",html,"","sender@example.org",DateTime.Now,"first-message",out var first));
            var queue=new NewHireRequestQueueStore(Path.Combine(folder,"queue.json"));Assert.Single(queue.AddNew([first!]));
            Assert.Empty(queue.AddNew([first! with{Id=Guid.NewGuid().ToString("N"),MessageKey="other-notification"}]));Assert.Single(queue.GetAll());
        }finally{Directory.Delete(folder,true);}
    }
}
