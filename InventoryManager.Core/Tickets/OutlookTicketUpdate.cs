using System.Net;
using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using InventoryManager.Core.Transfer;

namespace InventoryManager.Core.Tickets;

public static class OutlookTicketUpdate
{
    internal static string CommentHtml(string encodedHtml) => encodedHtml + "<br><br>&nbsp;";
    public static async Task SubmitAsync(TicketUpdate job,TicketEmailFolder? folder,TicketUpdateStore queue,ISecurityAudit audit,
        Func<TicketUpdate,TicketMail,Task<bool>>? confirmClosure=null)
    {
        var source=await ResolveAsync(job,()=>OutlookLoanerTicketReply.FindAsync(job.Ticket,folder));
        var close=await ReplyClosureDecisionAsync(job,source,confirmClosure);
        // A failed/limited search throws above. Only a completed zero-result search permits fallback.
        await SendAsync(job,source,folder,draft=>queue.Begin(job,draft),account=>queue.Submitted(job.Id,account),()=>queue.Attention(job.Id,"Submission outcome is uncertain. Check Outlook Sent Items/Outbox and the helpdesk before any retry."),audit,close);
    }
    public static async Task<bool?> ReplyClosureDecisionAsync(TicketUpdate job,TicketMail? source,Func<TicketUpdate,TicketMail,Task<bool>>? confirmClosure)
    {
        if (HappyFoxTicketRouting.RequestsCommentClosure(job))
        {
            if (source is null || !HappyFoxReply.IsHelpDeskNotification(source)
                || !source.ReplyAddress.Equals(HappyFoxReply.HelpDesk, StringComparison.OrdinalIgnoreCase)
                || !LoanerTicketMessage.Matches(source.Subject, job.Ticket))
                throw new InvalidOperationException("Find a matching HappyFox notification before sending the closure request.");
            return true;
        }
        if(OnboardingMailPolicy.IsFailureNotice(job)||OnboardingMailPolicy.IsLegacyFailure(job))return false;
        if(!HappyFoxTicketRouting.IsClosePromptPilot(job.Actor))return null;
        if(source is null||job.Ticket.Length==0||!LoanerTicketMessage.Matches(source.Subject,job.Ticket)||!HappyFoxTicketRouting.CanOfferClosure(job)||confirmClosure is null)return false;
        return await confirmClosure(job,source);
    }
    public static async Task<TicketMail?> ResolveAsync(TicketUpdate job,Func<Task<IReadOnlyList<TicketMail>>> search)
    {
        if (job.CreateViaHappyFox) throw new InvalidOperationException("This ticket can only be created through HappyFox.");
        if(OnBehalfTicket.IsRequest(job))OnBehalfTicket.Validate(job);
        OnboardingMailPolicy.VerifyRoute(job);
        if(job.Action=="Account offboarding"&&!TicketUpdateEvidence.IsCompletedOffboarding(job.Summary,job.Target))throw new InvalidOperationException("Incomplete offboarding cannot send a ticket email.");
        if(OnboardingMailPolicy.IsFailureNotice(job))return null;
        TicketRequirement.RefuseBypassEmail(job.Ticket);
        if(job.CreateNew||job.Ticket.Length==0){if(!job.AllowMissingTicketCreation)throw new InvalidOperationException("Link the existing helpdesk ticket before sending this update.");return null;}
        var matches=await search();
        if(job.Action==AssetTicketComment.Action)
            matches=matches.Where(m=>HappyFoxReply.IsHelpDeskNotification(m)&&m.ReplyAddress.Equals(HappyFoxReply.HelpDesk,StringComparison.OrdinalIgnoreCase)
                &&LoanerTicketMessage.Matches(m.Subject,job.Ticket)).ToArray();
        if(matches.Count==0){if(!job.AllowMissingTicketCreation)throw new InvalidOperationException("The linked ticket email was not found in the configured Outlook folder. No new ticket was requested.");return null;}
        return LoanerTicketMessage.UniqueThread(matches)??throw new InvalidOperationException("More than one ticket reply destination matched. Choose matching email in Ticket email updates; no new ticket was requested.");
    }
    public static Task SubmitMissingLoanerTicketAsync(LoanerTicketEmail loan,TicketEmailFolder? folder,LoanerTicketEmailStore queue,ISecurityAudit audit,string inventoryPath)
    {
        if(loan.EventKind=="Returned")throw new InvalidOperationException("A loaner return must update the original ticket. Link the original ticket and retry; no new ticket was created.");
        var job=new TicketUpdate("loaner-"+loan.Id,loan.Actor,loan.Person,"Loaner "+loan.EventKind,LoanerTicketMessage.Text(loan),TicketRequirement.IsCreate(loan.Ticket)?"":loan.Ticket,loan.AssignedAt,"Pending",true);
        return SendAsync(job,null,folder,draft=>queue.BeginNewTicket(loan,draft,()=>{
            if(loan.EventKind!="Assigned")return;
            var inventory=new InventoryManager.Core.Persistence.InventoryStore(inventoryPath);inventory.Load();
            var active=inventory.Items.Select(LoanerAssignment.Get).FirstOrDefault(link=>link?.SessionId==loan.Id);
            if(active is null||!LoanerTicketMessage.SameTicket(active.Ticket,loan.Ticket))throw new InvalidOperationException("Loaner assignment or ticket changed. Review before sending.");
        }),_=>queue.Submitted(loan.Id),()=>queue.Attention(loan.Id,"New-ticket submission is uncertain. Check Outlook and the helpdesk before any retry."),audit);
    }
    public static async Task SubmitChosenAsync(TicketUpdate job,TicketMail source,TicketEmailFolder? folder,TicketUpdateStore queue,ISecurityAudit audit,
        Func<TicketUpdate,TicketMail,Task<bool>>? confirmClosure=null)
    {
        var close=await ReplyClosureDecisionAsync(job,source,confirmClosure);
        await SendAsync(job,source,folder,draft=>queue.Begin(job,draft),account=>queue.Submitted(job.Id,account),()=>queue.Attention(job.Id,"Submission outcome is uncertain. Check Outlook before any retry."),audit,close);
    }
    private static Task<bool> SendAsync(TicketUpdate job,TicketMail? source,TicketEmailFolder? folder,Action<string> claim,Action<string> submitted,Action uncertain,ISecurityAudit audit,bool? closeTicket=null)
    {
        if (job.Action == AssetTicketComment.Action || HappyFoxAccountReplies.Handles(job) || HappyFoxTicketApi.IsRepairReply(job))
            throw new InvalidOperationException("This ticket update must be submitted through the HappyFox API.");
        TicketRequirement.RefuseBypassEmail(job.Ticket);
        OnboardingMailPolicy.VerifyRoute(job);
        if(job.Action=="Account offboarding"&&!TicketUpdateEvidence.IsCompletedOffboarding(job.Summary,job.Target))throw new InvalidOperationException("Incomplete offboarding cannot send a ticket email.");
        var failureNotice=OnboardingMailPolicy.IsFailureNotice(job);
        if(failureNotice&&source is not null)throw new InvalidOperationException("Onboarding failure notifications cannot reply to a ticket email.");
        if(job.Action=="User name changed"&&!job.OperatorApproved)throw new InvalidOperationException("Approve this name-change ticket update using the push update button before sending.");
        if(!failureNotice&&source is null&&!job.AllowMissingTicketCreation)throw new InvalidOperationException("This onboarding update must reply to its existing ticket; creating another ticket is disabled.");
        return OutlookLoanerTicketReply.Sta(()=>{
            dynamic? app=null,session=null,root=null,mail=null,message=null,accounts=null,account=null,recipients=null,properties=null,property=null;
            var began=false;
            try {
                app=ClassicOutlookNewHireReader.CreateOutlook();session=app.GetNamespace("MAPI");
                if(source is null)root=folder is null?session.GetDefaultFolder(6):session.GetFolderFromID(folder.EntryId,folder.StoreId);
                var storeId=source?.StoreId??(string)root!.StoreID;
                accounts=session.Accounts;
                var availableAccounts=new List<string>();
                for(var i=1;i<=(int)accounts.Count;i++){
                    dynamic? candidate=null,delivery=null;
                    try{candidate=accounts.Item(i);availableAccounts.Add((string)(candidate.SmtpAddress??candidate.DisplayName??"Unnamed account"));delivery=candidate.DeliveryStore;if(delivery is not null&&OutlookAccountMatching.SameStore((string)delivery.StoreID,storeId,(left,right)=>(bool)session.CompareEntryIDs(left,right))){account=candidate;candidate=null;break;}}
                    finally{Release(delivery);Release(candidate);}
                }
                if(account is null)throw new InvalidOperationException("The ticket folder has no matching Outlook sending account. Outlook accounts found: "+(availableAccounts.Count>0?string.Join(", ",availableAccounts):"none")+". Open this mailbox as a sending account in Classic Outlook, then select its Inbox in Outlook folders.");
                var newTicket=source is null;
                if(source is not null){
                    mail=session.GetItemFromID(source.EntryId,source.StoreId);
                    if((int)mail.Class!=43||!(bool)mail.Sent||(string)(mail.Subject??"")!=source.Subject||!LoanerTicketMessage.Matches(source.Subject,job.Ticket))throw new InvalidOperationException("The ticket email changed; search again.");
                    if(job.Action==AssetTicketComment.Action&&(!string.Equals((string)mail.SenderEmailAddress,HappyFoxReply.HelpDesk,StringComparison.OrdinalIgnoreCase)
                        ||!source.ReplyAddress.Equals(HappyFoxReply.HelpDesk,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("Choose a HappyFox notification for the linked ticket.");
                    message=mail.Reply();
                    if (string.Equals((string)mail.SenderEmailAddress, HappyFoxReply.HelpDesk, StringComparison.OrdinalIgnoreCase)
                        && HappyFoxReply.CleanReplySubject(source, job.Ticket) is { } replySubject)
                        message.Subject = replySubject;
                }else{
                    message=app.CreateItem(0);
                    message.Subject=failureNotice?OnboardingMailPolicy.FailureSubject(job):HappyFoxTicketRouting.NewTicketSubject(job);
                    message.To=failureNotice?OnboardingMailPolicy.FailureRecipient:"helpdesk@contoso.example";
                }
                message.SendUsingAccount=account;recipients=message.Recipients;
                if((int)recipients.Count==0||!(bool)recipients.ResolveAll())throw new InvalidOperationException("Outlook could not resolve the ticket recipient.");
                string route=OutlookLoanerTicketReply.RecipientAddresses(recipients);
                if(newTicket&&route!=(failureNotice?OnboardingMailPolicy.FailureRecipient:"helpdesk@contoso.example"))throw new InvalidOperationException("The email recipient did not resolve to the required address.");
                if(!newTicket&&(string.IsNullOrWhiteSpace(source!.ReplyAddress)||route!=source.ReplyAddress))throw new InvalidOperationException("The ticket reply address is unavailable or changed. No reply was sent.");
                if(!failureNotice&&route==((string)account.SmtpAddress).ToLowerInvariant())throw new InvalidOperationException("The message would be sent back to the operator. No send was attempted.");
                var fallback=!failureNotice&&newTicket&&job.Ticket.Length>0&&job.Action!="Account offboarding"?$"The referenced ticket {job.Ticket} was not found in the configured Outlook folder. Please create a ticket for this completed/reported action.\r\n\r\n":"";
                var command=newTicket?"":HappyFoxTicketRouting.ReplyCommand(job,closeTicket);
                var reply = failureNotice ? OnboardingMailPolicy.FailureBody(job) : TicketUpdateEvidence.Body(job);
                if (job.CloseRequested && job.Action == AssetTicketComment.Action && reply.Length == 0) reply = "Closing this ticket.";
                var separator = job.Action == AssetTicketComment.Action ? "\r\n" : "\r\n\r\n";
                var text = (command.Length > 0 ? command + separator : "") + fallback + reply;
                var encoded = WebUtility.HtmlEncode(text).Replace("\r\n", "<br>");
                if (job.Action == AssetTicketComment.Action) encoded = CommentHtml(encoded);
                var html = "<div style=\"font-family:Calibri,Arial,sans-serif;font-size:11pt\">" + encoded + "</div>";
                message.BodyFormat=2;
                message.HTMLBody = newTicket || job.Action == AssetTicketComment.Action
                    ? "<html><body>"+html+"</body></html>"
                    : LoanerTicketMessage.PrependHtml((string)(message.HTMLBody??""),html);
                properties=message.UserProperties;property=properties.Add("InventoryTicketUpdate",1,false);property.Value=job.Id;
                message.Save();
                audit.Record(SecurityEventType.TicketUpdateRequested,SecuritySeverity.Info,job.Actor,job.Target,failureNotice?$"Onboarding failure notification {job.Id} to {OnboardingMailPolicy.FailureRecipient}; separate email, no ticket-thread reply.":$"Update {job.Id}; {(newTicket?"new helpdesk ticket request":"existing ticket reply")}; reference {job.Ticket}; HappyFox assignment requested: {(newTicket||command.Contains("assignee:",StringComparison.OrdinalIgnoreCase)?HappyFoxTicketRouting.Assignee(job.Actor):"unchanged")}; closure requested: {(newTicket?HappyFoxTicketRouting.ShouldClose(job):command.Length>0)}. HappyFox processing is not independently verified.");
                claim((string)message.EntryID);began=true;
                message.Send();
                submitted((string)account.SmtpAddress);
                audit.Record(SecurityEventType.TicketUpdateSubmitted,SecuritySeverity.Info,job.Actor,job.Target,$"Update {job.Id} submitted to Outlook as {(string)account.SmtpAddress}; helpdesk delivery/ticket creation not independently verified.");
                return true;
            }catch{
                if(began)uncertain();
                throw;
            }finally{Release(property);Release(properties);Release(recipients);Release(message);Release(account);Release(accounts);Release(mail);Release(root);Release(session);Release(app);}
        });
    }
    private static void Release(object? value)=>ClassicOutlookNewHireReader.Release(value);
}
