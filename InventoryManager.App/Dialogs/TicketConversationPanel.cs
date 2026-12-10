using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

internal sealed class TicketConversationPanel : Panel
{
    private readonly TableLayoutPanel _thread = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 3, Padding = new Padding(8)
    };
    private readonly List<(Label Content, int Percent)> _wrappedLabels = [];
    private int _wrappedWidth = -1;

    public TicketConversationPanel()
    {
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(248, 250, 252);
        _thread.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 15));
        _thread.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 70));
        _thread.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 15));
        Controls.Add(_thread);
        ClientSizeChanged += (_, _) => WrapMessages();
    }

    public void ShowMessages(IReadOnlyList<TicketUpdate> entries, string currentActor)
    {
        _thread.SuspendLayout();
        try
        {
            foreach (var old in _thread.Controls.Cast<Control>().ToArray()) old.Dispose();
            _thread.RowStyles.Clear();
            _thread.RowCount = 0;
            _wrappedLabels.Clear();
            _wrappedWidth = -1;
            foreach (var entry in entries) AddMessage(entry, currentActor);
            WrapMessages();
        }
        finally { _thread.ResumeLayout(performLayout: true); }
    }

    public void ScrollToLatest()
    {
        if (_thread.Controls.Count > 0) AutoScrollPosition = new Point(0, _thread.Height);
    }

    private void AddMessage(TicketUpdate entry, string currentActor)
    {
        var local = entry.State == "Local only";
        var incoming = entry.State == "Received";
        var opened = entry.Action == ImportedHappyFoxTicket.OpenedAction;
        var outgoing = entry.Action == AssetTicketComment.Action && !local;
        var author = opened && entry.Target.Length > 0 ? entry.Target
            : entry.Actor.Equals(currentActor, StringComparison.OrdinalIgnoreCase) ? "You" : entry.Actor;
        var role = local ? "Local note" : opened ? "Ticket opened" : incoming ? "HappyFox reply"
            : outgoing ? (entry.HappyFoxPrivateNote ? "HappyFox private note · " : entry.CloseRequested ? "HappyFox closure request · " : "Reply to HappyFox · ") + entry.State : entry.Action;

        var card = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            Padding = new Padding(8), Margin = new Padding(4, 5, 4, 5),
            BackColor = SystemInformation.HighContrast ? SystemColors.Window : local || entry.HappyFoxPrivateNote ? Color.FromArgb(255, 247, 222)
                : outgoing ? Color.FromArgb(226, 239, 255) : Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        card.SuspendLayout();
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        int percent = incoming || outgoing ? 85 : local ? 70 : 100;
        AddLine($"{author}  ·  {role}  ·  {entry.At.ToLocalTime():M/d/yyyy h:mm tt}");
        if (!string.IsNullOrWhiteSpace(entry.Summary)) AddLine(entry.Summary);
        if (entry.ScreenshotIds.Length > 0) AddLine("Screenshot attachment(s)");
        if (!incoming && !local && entry.Detail.Length > 0) AddLine(entry.Detail);

        var row = _thread.RowCount++;
        _thread.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _thread.Controls.Add(card, outgoing || local ? 1 : 0, row);
        _thread.SetColumnSpan(card, incoming || outgoing ? 2 : local ? 1 : 3);
        card.ResumeLayout(performLayout: false);

        void AddLine(string text)
        {
            var label = new Label { UseMnemonic = false, AutoSize = true, Text = text, ForeColor = SystemColors.WindowText };
            card.Controls.Add(label, 0, card.RowCount++);
            _wrappedLabels.Add((label, percent));
        }
    }

    private void WrapMessages()
    {
        var width = Math.Max(240, ClientSize.Width - SystemInformation.VerticalScrollBarWidth - _thread.Padding.Horizontal);
        if (width == _wrappedWidth) return;
        _wrappedWidth = width;
        _thread.SuspendLayout();
        try
        {
            foreach (var (label, percent) in _wrappedLabels)
                label.MaximumSize = new Size(width * percent / 100 - 34, 0);
        }
        finally { _thread.ResumeLayout(); }
    }
}
