using System.Net.Mail;

namespace InventoryManager.Core.Tickets;

/// <summary>Owner-only email pilot using HappyFox's forwarded-message contact parser.</summary>
public static class OnBehalfTicket
{
    public static bool IsRequest(TicketUpdate job) => job.Action == "Ticket created on behalf";

    public static void Validate(TicketUpdate job)
    {
        if (!IsRequest(job) || !job.Actor.Equals("suexampleowner", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only suexampleowner can create tickets on behalf of another person.");
        foreach(var value in new[]{job.RequesterName,job.RequesterEmail,job.RequestSubject})
            if(string.IsNullOrWhiteSpace(value)||value.IndexOfAny(['\r','\n'])>=0)
                throw new ArgumentException("Enter a requester name, email address and subject on single lines.");
        if(job.RequesterName.Length>150 || job.RequestSubject.Length>180 || job.Summary.Length>12000 || string.IsNullOrWhiteSpace(job.Summary))
            throw new ArgumentException("Enter a subject (up to 180 characters) and description (up to 12,000 characters).");
        if(!MailAddress.TryCreate(job.RequesterEmail,out var address)||address.Address!=job.RequesterEmail || !address.Host.Contains('.'))
            throw new ArgumentException("Enter the requester's email address without a display name.");
        if(job.RequesterName.IndexOfAny(['<','>'])>=0 || job.RequestSubject.IndexOfAny(['[',']'])>=0)
            throw new ArgumentException("Remove angle brackets from the requester name and square brackets from the subject.");
        if(!job.CreateNew || (!job.CreateViaHappyFox && !job.AllowMissingTicketCreation) || job.Ticket.Length>0)
            throw new InvalidOperationException("This form creates a new ticket only.");
    }

    public static TicketUpdate Create(string actor,string name,string email,string subject,string description,string? id=null)
    {
        var job=new TicketUpdate(id??"on-behalf-"+Guid.NewGuid().ToString("N"),actor,name.Trim(),"Ticket created on behalf",description.Trim(),"",DateTimeOffset.UtcNow,
            State:"Pending",CreateNew:true,Machine:Environment.MachineName,
            RequesterName:name.Trim(),RequesterEmail:email.Trim(),RequestSubject:subject.Trim());
        Validate(job);return job;
    }

    public static string Subject(TicketUpdate job)
    {
        Validate(job);
        return $"Asset Management: {job.RequestSubject} [assignee:exampleowner]";
    }

    public static string Body(TicketUpdate job)
    {
        Validate(job);
        return $"---------- Forwarded message ----------\r\nFrom: {job.RequesterName} <{job.RequesterEmail}>\r\nDate: {job.At:O}\r\nSubject: {job.RequestSubject}\r\nTo: helpdesk@contoso.example\r\n\r\n{job.Summary}\r\n\r\nCreated on behalf of {job.RequesterName} by {job.Actor} using Inventory Manager.\r\nAssignment requested: exampleowner.";
    }
}
