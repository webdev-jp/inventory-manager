using InventoryManager.Core.Security;

namespace InventoryManager.App;

public sealed partial class MainForm
{
    /// <summary>Shows File > "Sign out of cloud session" only while an Exchange, Graph or SharePoint sign-in is being kept (30 minutes,
    /// fixed), with who it is and how long is left - never a token.</summary>
    private void UpdateCloudSessionMenu(ToolStripMenuItem item)
    {
        var exchange = _exchangeSession.Status();
        var graph = _graphSession.Status();
        var sharePoint = _sharePointSession.Status();
        var latest = new[] { exchange?.UntilUtc, graph?.UntilUtc, sharePoint?.UntilUtc }.Where(x => x.HasValue).Select(x => x!.Value).DefaultIfEmpty().Max();
        var account = exchange?.Account ?? graph?.Account ?? sharePoint?.Account;
        item.Visible = exchange is not null || graph is not null || sharePoint is not null;
        if (!item.Visible) return;
        var minutes = Math.Max(1, (int)Math.Ceiling((latest - DateTimeOffset.UtcNow).TotalMinutes));
        item.Text = $"Sign out of cloud session ({account}, about {minutes} min left)";
    }

    /// <summary>Drops the remembered Exchange, Graph and SharePoint sign-ins from this app. Windows already open keep their own
    /// sign-in until they close; no browser cookies or tenant settings are touched.</summary>
    private void SignOutOfCloudSession()
    {
        var hadExchange = _exchangeSession.Status() is not null;
        var hadGraph = _graphSession.Status() is not null;
        var hadSharePoint = _sharePointSession.Status() is not null;
        _exchangeSession.Clear();
        _graphSession.Clear();
        _sharePointSession.Clear();
        if (hadExchange) _audit.Record(SecurityEventType.ExchangeSessionCleared, SecuritySeverity.Info, _suUsername, "Exchange", "Operator signed out of the remembered cloud session (File menu).");
        if (hadGraph) _audit.Record(SecurityEventType.GraphSessionCleared, SecuritySeverity.Info, _suUsername, "Graph", "Operator signed out of the remembered cloud session (File menu).");
        if (hadSharePoint) _audit.Record(SecurityEventType.SharePointSessionCleared, SecuritySeverity.Info, _suUsername, "SharePoint", "Operator signed out of the remembered cloud session (File menu).");
        Log("Signed out of the remembered cloud session. The next offboarding window will ask for a Microsoft sign-in.");
    }
}
