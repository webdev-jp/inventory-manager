using System.Text.Json;
using InventoryManager.Core.Tickets;

namespace InventoryManager.Core.Tests;

public sealed class HappyFoxClosureFieldsTests
{
    [Fact]
    public void ClosureUsesCompletionRulesAndExistingAnswersToRevealDependencies()
    {
        using var metadata = JsonDocument.Parse("""
            [{"id":1,"name":"IT Issue Type","type":"dropdown","compulsory_on_completed":true,"choices":[{"id":10,"text":"Hardware"}],"categories":[{"category":11,"order":1}]},
             {"id":2,"name":"Hardware Issue","type":"text","compulsory_on_completed":true,"depends_on_choices":[10,12],"categories":[{"category":11,"order":2}]},
             {"id":3,"name":"Site","type":"text","compulsory_on_completed":true,"categories":[{"category":11,"order":3}]},
             {"id":4,"name":"Optional at closure","type":"text","required":true,"categories":[{"category":11,"order":4}]}]
            """);
        var fields = HappyFoxTicketApi.ParseTicketFields(metadata.RootElement, 11);
        using var incomplete = JsonDocument.Parse("""
            {"custom_fields":[{"id":1,"value":"Hardware","value_id":10},{"id":2,"value":null},{"id":3,"value":"Example"}]}
            """);
        var result = HappyFoxTicketApi.ClosureFields(incomplete.RootElement, fields);
        Assert.True(result.HasMissingFields);
        Assert.False(result.Fields.Single(field => field.Id == 4).Required);
        using var values = JsonDocument.Parse(result.ValuesJson);
        Assert.Equal(10, values.RootElement.GetProperty("1").GetInt32());
        Assert.Equal("Example", values.RootElement.GetProperty("3").GetString());

        using var complete = JsonDocument.Parse("""
            {"custom_fields":[{"id":1,"value_id":10},{"id":2,"value":"Keyboard"},{"id":3,"value":"Example"}]}
            """);
        Assert.False(HappyFoxTicketApi.ClosureFields(complete.RootElement, fields).HasMissingFields);
    }
}
