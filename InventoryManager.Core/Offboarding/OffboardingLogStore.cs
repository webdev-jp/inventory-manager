using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace InventoryManager.Core.Offboarding;

/// <summary>Five completed run folders per employee. In-flight sessions are never pruned.</summary>
public static class OffboardingLogStore
{
    public static string Create(string logRoot, string username)
    {
        var folder = Reserve(logRoot, username);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "employee.txt"), username);
        return folder;
    }

    /// <summary>Reserves a unique location without creating files merely for opening a window.</summary>
    public static string Reserve(string logRoot, string username)
    {
        if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("An employee account is required.");
        var account = username.Trim().ToLowerInvariant();
        var name = Regex.Replace(account, "[^a-z0-9_.-]", "_");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..12];
        var parent = Path.GetFullPath(Path.Combine(logRoot, "Offboarding", $"user-{name}-{hash}"));
        var folder = Path.Combine(parent, $"{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Guid.NewGuid():N}");
        return folder;
    }

    public static void Complete(string folder)
    {
        var run = Path.GetFullPath(folder);
        var parent = Directory.GetParent(run) ?? throw new IOException("Missing employee log folder.");
        if (!parent.Name.StartsWith("user-", StringComparison.Ordinal) || parent.Parent?.Name != "Offboarding")
            throw new IOException("Refusing log retention outside the employee offboarding folder.");
        for (DirectoryInfo? ancestor = parent; ancestor is not null; ancestor = ancestor.Parent)
            if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Log retention refused a junction/symlink ancestor.");
        File.WriteAllText(Path.Combine(run, ".completed"), DateTimeOffset.UtcNow.ToString("o"));
        // One retention writer across PCs; a busy writer can defer cleanup until the next completion.
        using var guard = new FileStream(Path.Combine(parent.FullName, ".retention.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var completed = parent.GetDirectories().Where(d => File.Exists(Path.Combine(d.FullName, ".completed")))
            .OrderByDescending(d => d.Name, StringComparer.Ordinal).ToArray();
        foreach (var old in completed.Skip(5))
        {
            var path = Path.GetFullPath(old.FullName);
            if (!path.StartsWith(parent.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || Directory.GetParent(path)?.FullName != parent.FullName) throw new IOException("Log retention target escaped its employee folder.");
            // Do not traverse any junctions/symlinks, including ones added below a run directory.
            if ((old.Attributes & FileAttributes.ReparsePoint) != 0 || HasReparsePoint(old)) continue;
            Directory.Delete(path, recursive: true);
        }
    }

    private static bool HasReparsePoint(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            if (entry is DirectoryInfo child && HasReparsePoint(child)) return true;
        }
        return false;
    }
}
