using InventoryManager.Core.Tickets;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    private async Task<string?> PromptForHappyFoxClosureFieldsAsync(Form owner, string reference)
    {
        var priorCursor = owner.UseWaitCursor;
        owner.UseWaitCursor = true;
        try
        {
            var fields = await Task.Run(async () =>
            {
                var credentials = HappyFoxCredentials().Load()
                    ?? throw new InvalidOperationException("Connect HappyFox API from the Tickets tab.");
                return await HappyFoxTicketApi.ReadClosureFieldsAsync(credentials, reference);
            });
            if (owner.IsDisposed) return null;
            owner.UseWaitCursor = priorCursor;
            if (!fields.HasMissingFields) return "";
            using var editor = new Dialogs.HappyFoxTicketFieldsDialog(fields.Fields, fields.ValuesJson)
            {
                Text = $"Required to close {reference}"
            };
            return editor.ShowDialog(owner) == DialogResult.OK ? editor.ValuesJson : null;
        }
        finally { if (!owner.IsDisposed) owner.UseWaitCursor = priorCursor; }
    }
}
