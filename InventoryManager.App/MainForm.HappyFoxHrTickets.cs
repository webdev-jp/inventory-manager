using InventoryManager.App.Dialogs;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private HappyFoxHrTicketStore HappyFoxHrTickets() => new(_store.DataFilePath);

    private async void ChooseHappyFoxOnboardingTicket()
    {
        try
        {
            using var picker = new HappyFoxHrTicketPicker(HappyFoxHrTickets(), termination: false);
            var choice = picker.ShowDialog(this);
            if (choice == DialogResult.Ignore)
            {
                OpenOnboardingWizard();
                return;
            }
            if (picker.SelectedTicket is not { } ticket) return;
            var matches = await Task.Run(() =>
            {
                if (ticket.Form is { } form) _newHireRequestQueue.AddNew([form]);
                return FindOnboardingForTicket(ticket.Number);
            });
            if (IsDisposed) return;
            var job = matches.Jobs.FirstOrDefault();
            if (job is not null)
            {
                var request = matches.Requests.FirstOrDefault(row => row.Id == job.EmailRequestId);
                if (request is not null) { OpenOnboardingWizard(request, ticket.Number); return; }
                MessageBox.Show(this, "An onboarding job already uses this ticket. Open it from Onboarding status.", "Choose PAF");
                return;
            }
            if (matches.Requests.Any(row => row.Status != "Pending"))
            {
                MessageBox.Show(this, "This request is already in the new-hire history. Reopen it there to review it again.", "Choose PAF");
                return;
            }
            var pending = matches.Requests.FirstOrDefault();
            if (pending is null && ticket.Form is { } staged)
                pending = (await Task.Run(_newHireRequestQueue.GetAll)).FirstOrDefault(row =>
                    row.EmployeeName.Equals(staged.EmployeeName, StringComparison.OrdinalIgnoreCase));
            if (IsDisposed) return;
            if (pending is not null && (pending.Status != "Pending" ||
                InventoryManager.Core.Onboarding.OnboardingTicketMatch.ReferenceFromSubject(pending.Subject) != ticket.Number))
            {
                MessageBox.Show(this, "This employee already has a request linked to another ticket. Review it in New Hire Queue / History.", "Choose PAF");
                return;
            }
            OpenOnboardingWizard(pending, ticket.Number);
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, ex.Message, "Choose HappyFox PAF", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
