using InventoryManager.Core.Onboarding;
using InventoryManager.Core.Security;
using System.Net.Mail;

namespace InventoryManager.Core.Transfer;

public static class OutlookLoanerTicketReply
{
    private static void Release(object? value) => ClassicOutlookNewHireReader.Release(value);
    private static string ReplyAddress(dynamic mail)
    {
        dynamic? recipients = null;
        try
        {
            recipients = mail.ReplyRecipients;
            if ((int)recipients.Count > 0) return RecipientAddresses(recipients);
            var sender = (string)(mail.SenderEmailAddress ?? "");
            return (string)(mail.SenderEmailType ?? "") == "SMTP" && MailAddress.TryCreate(sender, out var address) ? address.Address.ToLowerInvariant() : "";
        }
        finally { Release(recipients); }
    }
    internal static string RecipientAddresses(dynamic recipients)
    {
        var addresses = new List<string>();
        if ((int)recipients.Count > 10) return "";
        for (int i = 1; i <= (int)recipients.Count; i++)
        {
            dynamic? recipient = null, entry = null, exchangeUser = null;
            try
            {
                recipient = recipients.Item(i); var smtp = (string)(recipient.Address ?? "");
                if (!MailAddress.TryCreate(smtp, out var parsed))
                {
                    entry = recipient.AddressEntry;
                    if (entry is not null && (string)entry.Type == "EX")
                    {
                        exchangeUser = entry.GetExchangeUser(); smtp = exchangeUser is null ? "" : (string)(exchangeUser.PrimarySmtpAddress ?? "");
                    }
                    if (!MailAddress.TryCreate(smtp, out parsed)) return "";
                }
                addresses.Add(parsed.Address.ToLowerInvariant());
            }
            finally { Release(exchangeUser); Release(entry); Release(recipient); }
        }
        return string.Join(";", addresses.Distinct().OrderBy(a => a, StringComparer.Ordinal));
    }
    internal static Task<T> Sta<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() => { try { result.SetResult(action()); } catch (Exception ex) { result.SetException(ex); } }) { IsBackground = true, Name = "Inventory Manager loaner ticket email" };
        worker.SetApartmentState(ApartmentState.STA); worker.Start(); return result.Task;
    }
    public static Task<IReadOnlyList<TicketMail>> FindAsync(string ticket, TicketEmailFolder? configured)
    {
        ticket = LoanerTicketMessage.Ticket(ticket);
        var fragment = LoanerTicketMessage.SearchFragment(ticket).Replace("'", "''");
        return ScanTicketMailAsync<TicketMail>(configured, $"{SubjectProperty} LIKE '%{fragment}%'", 500, (item, storeId) =>
        {
            dynamic mail = item;
            var subject = (string)(mail.Subject ?? "");
            if (!LoanerTicketMessage.Matches(subject, ticket)) return null;
            return new TicketMail((string)mail.EntryID, storeId, subject,
                (string)(mail.SenderName ?? "") + " <" + (string)(mail.SenderEmailAddress ?? "") + ">",
                (string)(mail.ConversationID ?? ""), (DateTime)mail.ReceivedTime, ReplyAddress(mail));
        });
    }

    internal const string SubjectProperty = "\"urn:schemas:httpmail:subject\"";

    internal static Task<IReadOnlyList<T>> ScanTicketMailAsync<T>(TicketEmailFolder? configured,
        string condition, int maxMatches, Func<object, string, T?> select, DateTimeOffset? since = null) where T : class => Sta<IReadOnlyList<T>>(() =>
    {
        dynamic? app = null, session = null, root = null, store = null;
        var found = new List<T>(); var deadline = DateTime.UtcNow.AddSeconds(45); int folders = 0;
        var inspected = 0;
        try
        {
            app = ClassicOutlookNewHireReader.CreateOutlook(); session = app.GetNamespace("MAPI");
            root = configured is null ? session.GetDefaultFolder(6) : session.GetFolderFromID(configured.EntryId, configured.StoreId);
            store = root.Store;
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folderId in new[] { 3, 4, 5, 16, 23 }) // Deleted, Outbox, Sent, Drafts, Junk.
            {
                dynamic? excludedFolder = null;
                try { excludedFolder = store.GetDefaultFolder(folderId); if (excludedFolder is not null) excluded.Add((string)excludedFolder.EntryID); }
                finally { Release(excludedFolder); }
            }
            void Scan(dynamic folder, int depth)
            {
                if (excluded.Contains((string)folder.EntryID)) return;
                if (++folders > 128 || depth > 12 || DateTime.UtcNow > deadline) throw new InvalidOperationException("Ticket email search exceeded its limit. Choose a narrower ticket folder and retry from Loaner ticket email updates.");
                dynamic? items = null, matches = null, children = null;
                try
                {
                    items = folder.Items;
                    matches = items.Restrict("@SQL=" + condition);
                    matches.Sort("[ReceivedTime]", true);
                    var count = (int)matches.Count;
                    if (since is null && count > maxMatches) throw new InvalidOperationException("Too many ticket emails match. Choose a narrower Outlook folder.");
                    var storeId = (string)folder.StoreID;
                    for (int i = 1; i <= count; i++)
                    {
                        if (DateTime.UtcNow > deadline) throw new InvalidOperationException("Ticket email search timed out. Choose a narrower folder and retry.");
                        dynamic? mail = null;
                        try
                        {
                            mail = matches.Item(i); if ((int)mail.Class != 43 || !(bool)mail.Sent) continue;
                            if (since is { } cutoff && new DateTimeOffset((DateTime)mail.ReceivedTime) < cutoff) break;
                            if (since is not null && ++inspected > maxMatches)
                                throw new InvalidOperationException("Too many recent ticket emails match. Choose a narrower Outlook folder.");
                            if (select((object)mail, storeId) is not { } match) continue;
                            found.Add(match);
                            if (found.Count > maxMatches) throw new InvalidOperationException("Too many ticket messages. Choose a narrower Outlook folder.");
                        }
                        finally { Release(mail); }
                    }
                    children = folder.Folders;
                    for (int i = 1; i <= (int)children.Count; i++)
                    {
                        dynamic? child = null;
                        try { child = children.Item(i); if ((int)child.DefaultItemType == 0) Scan(child, depth + 1); }
                        finally { Release(child); }
                    }
                }
                finally { Release(children); Release(matches); Release(items); }
            }
            Scan(root, 0); return found;
        }
        finally { Release(store); Release(root); Release(session); Release(app); }
    });

    public static Task SendAsync(LoanerTicketEmail job, TicketMail source, LoanerTicketEmailStore queue, ISecurityAudit audit, string inventoryPath,bool? closeTicket=null) => Sta(() =>
    {
        InventoryManager.Core.Tickets.TicketRequirement.RefuseBypassEmail(job.Ticket);
        dynamic? app = null, session = null, mail = null, reply = null, accounts = null, selectedAccount = null, recipients = null, properties = null, property = null;
        bool began = false;
        try
        {
            app = ClassicOutlookNewHireReader.CreateOutlook(); session = app.GetNamespace("MAPI");
            mail = session.GetItemFromID(source.EntryId, source.StoreId);
            if ((int)mail.Class != 43 || !(bool)mail.Sent || (string)(mail.Subject ?? "") != source.Subject || !LoanerTicketMessage.Matches(source.Subject, job.Ticket))
                throw new InvalidOperationException("The ticket email changed. Search again before sending.");
            accounts = session.Accounts;
            var availableAccounts=new List<string>();
            for (int i = 1; i <= (int)accounts.Count; i++)
            {
                dynamic? account = null, delivery = null;
                try
                {
                    account = accounts.Item(i);availableAccounts.Add((string)(account.SmtpAddress??account.DisplayName??"Unnamed account")); delivery = account.DeliveryStore;
                    if (delivery is not null && InventoryManager.Core.Tickets.OutlookAccountMatching.SameStore((string)delivery.StoreID,source.StoreId,(left,right)=>(bool)session.CompareEntryIDs(left,right))) { selectedAccount = account; account = null; break; }
                }
                finally { Release(delivery); Release(account); }
            }
            if (selectedAccount is null) throw new InvalidOperationException("The ticket folder does not belong to an Outlook sending account in this profile. Outlook accounts found: "+(availableAccounts.Count>0?string.Join(", ",availableAccounts):"none")+". Open this mailbox as a sending account in Classic Outlook, then select its Inbox in Outlook folders.");
            reply = mail.Reply(); reply.SendUsingAccount = selectedAccount;
            if (string.Equals((string)mail.SenderEmailAddress, Tickets.HappyFoxReply.HelpDesk, StringComparison.OrdinalIgnoreCase)
                && Tickets.HappyFoxReply.CleanReplySubject(source, job.Ticket) is { } replySubject)
                reply.Subject = replySubject;
            recipients = reply.Recipients;
            if ((int)recipients.Count == 0 || !(bool)recipients.ResolveAll()) throw new InvalidOperationException("Outlook could not resolve the ticket reply recipient. No reply was submitted.");
            var actualReplyAddress = RecipientAddresses(recipients);
            if (string.IsNullOrWhiteSpace(source.ReplyAddress) || actualReplyAddress != source.ReplyAddress)
                throw new InvalidOperationException("The ticket reply address is unavailable or changed. Open the source email in Outlook and review its reply address before sending manually.");
            if (actualReplyAddress == ((string)selectedAccount.SmtpAddress).ToLowerInvariant())
                throw new InvalidOperationException("The ticket reply would be sent back to your own mailbox. Select an incoming ticket-system notification instead.");
            reply.BodyFormat = 2;
            var closeCommand=Tickets.HappyFoxTicketRouting.ReplyCommand(Tickets.HappyFoxTicketRouting.LoanerUpdate(job),closeTicket);
            var closeHtml=closeCommand.Length>0?System.Net.WebUtility.HtmlEncode(closeCommand)+"<br><br>":"";
            reply.HTMLBody = LoanerTicketMessage.PrependHtml((string)(reply.HTMLBody ?? ""), closeHtml+LoanerTicketMessage.Html(job));
            properties = reply.UserProperties; property = properties.Add("InventoryLoanerSession", 1, false); property.Value = job.Id;
            reply.Save();
            audit.Record(SecurityEventType.LoanerTicketEmailRequested, SecuritySeverity.Info, job.Actor, job.Ticket, $"Sending loaner update for session {job.Id}; source subject '{source.Subject}'; original {job.OriginalDevice}; loaner {job.LoanerDevice}; HappyFox closure requested: {closeCommand.Length>0}.");
            queue.BeginSend(job, source, (string)reply.EntryID, () =>
            {
                if(job.EventKind!="Assigned")return;
                var inventory=new InventoryManager.Core.Persistence.InventoryStore(inventoryPath);inventory.Load();
                var active=inventory.Items.Select(LoanerAssignment.Get).FirstOrDefault(link=>link?.SessionId==job.Id);
                if(active is null||!LoanerTicketMessage.SameTicket(active.Ticket,job.Ticket))
                    throw new InvalidOperationException("The loaner's ticket or active assignment changed. Review/retry the current ticket update before sending.");
            }); began = true;
            reply.Send(); // Outlook may queue this offline; this is submission, not delivery confirmation.
            queue.Submitted(job.Id);
            audit.Record(SecurityEventType.LoanerTicketEmailSubmitted, SecuritySeverity.Info, job.Actor, job.Ticket, $"Loaner session {job.Id}: submitted to Outlook as {(string)selectedAccount.SmtpAddress}. Delivery/HappyFox processing not independently verified.");
            return true;
        }
        catch (Exception ex)
        {
            // Another machine may own Sending. Do not change its state if our claim failed.
            if (began) queue.Attention(job.Id, "Submission outcome is uncertain. Check Outlook Sent Items/Outbox before manual follow-up. " + ex.Message);
            audit.Record(SecurityEventType.LoanerTicketEmailFailed, SecuritySeverity.Warning, job.Actor, job.Ticket, $"Loaner {job.Id}: {ex.Message}");
            throw;
        }
        finally { Release(property); Release(properties); Release(recipients); Release(reply); Release(selectedAccount); Release(accounts); Release(mail); Release(session); Release(app); }
    });
}
