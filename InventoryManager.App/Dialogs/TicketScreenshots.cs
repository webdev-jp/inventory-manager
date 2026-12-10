using System.Drawing.Imaging;
using InventoryManager.Core.Tickets;

namespace InventoryManager.App.Dialogs;

internal sealed class TicketMessageTextBox : TextBox
{
    public Func<bool>? PasteScreenshot { get; set; }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        (keyData == (Keys.Control | Keys.V) && PasteScreenshot?.Invoke() == true)
        || base.ProcessCmdKey(ref msg, keyData);
}

internal sealed class TicketScreenshots : FlowLayoutPanel
{
    private readonly List<byte[]> _images = [];
    private readonly Button _preview = new() { Text = "Preview", AutoSize = true };
    private readonly Button _remove = new() { Text = "Remove last", AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, Margin = new Padding(5, 7, 0, 0) };
    public bool HasImages => _images.Count > 0;
    public event EventHandler? Changed;

    public TicketScreenshots(TicketMessageTextBox box)
    {
        Dock = DockStyle.Fill;
        Height = 34;
        WrapContents = false;
        var paste = new Button { Text = "Paste screenshot", AutoSize = true };
        box.PasteScreenshot = () => Paste(requireImage: false);
        paste.Click += (_, _) => Paste(requireImage: true);
        _preview.Click += (_, _) => Preview();
        _remove.Click += (_, _) =>
        {
            if (!HasImages) return;
            _images.RemoveAt(_images.Count - 1);
            RefreshState();
        };
        Controls.AddRange([paste, _preview, _remove, _status]);
        RefreshState();
    }

    public IReadOnlyList<byte[]> Snapshot() => _images.ToArray();

    public void Reset()
    {
        _images.Clear();
        RefreshState();
    }

    private bool Paste(bool requireImage)
    {
        try
        {
            if (!requireImage && Clipboard.ContainsText()) return false;
            using var image = Clipboard.GetImage();
            if (image is null)
            {
                if (requireImage) _status.Text = "The clipboard has no screenshot.";
                return false;
            }
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            if (stream.Length + _images.Sum(item => (long)item.Length) > HappyFoxScreenshots.MaximumBytes)
            {
                _status.Text = "Screenshots exceed the 24 MB upload limit.";
                return true;
            }
            _images.Add(stream.ToArray());
            RefreshState();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ArgumentException)
        {
            _status.Text = "The clipboard image could not be read.";
        }
        return true;
    }

    private void RefreshState()
    {
        _preview.Enabled = _remove.Enabled = HasImages;
        _status.Text = HasImages ? $"{_images.Count} screenshot(s)" : "";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Preview()
    {
        if (!HasImages) return;
        using var dialog = new Form { Text = "Ticket screenshots", Icon = AppIcon.Shared, ClientSize = new Size(850, 580),
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false };
        using var roll = new TabControl { Dock = DockStyle.Fill };
        var images = new List<Image>();
        try
        {
            for (var index = 0; index < _images.Count; index++)
            {
                using var imageData = new MemoryStream(_images[index]);
                using var bitmap = Image.FromStream(imageData);
                var display = new Bitmap(bitmap);
                images.Add(display);
                var page = new TabPage($"Screenshot {index + 1}");
                page.Controls.Add(new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Image = display });
                roll.TabPages.Add(page);
            }
            dialog.Controls.Add(roll);
            dialog.ShowDialog(FindForm());
        }
        finally { foreach (var image in images) image.Dispose(); }
    }
}
