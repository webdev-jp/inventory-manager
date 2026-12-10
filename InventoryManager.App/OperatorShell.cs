using System.Diagnostics;
using InventoryManager.Core.Security;

namespace InventoryManager.App;

internal static class OperatorShell
{
    public static void OpenDocument(string path)
    {
        var edge = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }
            .Select(root => Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Microsoft Edge is required to open documents under the Windows session identity.");
        var start = new ProcessStartInfo(edge) { UseShellExecute = false };
        start.ArgumentList.Add("--user-data-dir=" + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InventoryManagerNet", "Browser"));
        start.ArgumentList.Add("--no-first-run"); start.ArgumentList.Add(new Uri(Path.GetFullPath(path)).AbsoluteUri);
        using var process = OperatorProcessIdentity.Start(start);
    }
    public static void ShowFolder(IWin32Window owner, string path)
    {
        OperatorProcessIdentity.AssertCurrent();
        using var form = new Form { Text = "Inventory files — Windows session", Size = new Size(860, 520), StartPosition = FormStartPosition.CenterParent };
        var location = new TextBox { Dock = DockStyle.Top, ReadOnly = true };
        var list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
        var up = new Button { Dock = DockStyle.Bottom, Text = "Up one folder" };
        void Show(string folder)
        {
            location.Text = Path.GetFullPath(folder); list.Items.Clear();
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) list.Items.Add(entry);
        }
        list.DoubleClick += (_, _) => { if (list.SelectedItem is string entry && Directory.Exists(entry)) { try { Show(entry); } catch (Exception ex) { MessageBox.Show(form, ex.Message); } } };
        up.Click += (_, _) => { if (Directory.GetParent(location.Text) is { } parent) { try { Show(parent.FullName); } catch (Exception ex) { MessageBox.Show(form, ex.Message); } } };
        form.Controls.Add(list); form.Controls.Add(location); form.Controls.Add(up); Show(path); form.ShowDialog(owner);
    }
}
