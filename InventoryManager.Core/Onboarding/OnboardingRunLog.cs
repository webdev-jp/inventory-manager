using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InventoryManager.Core.Onboarding;

/// <summary>One shared run folder; explicit safe fields only, never serialize OnboardingRequest.Password.</summary>
public sealed class OnboardingRunLog
{
    private readonly object _gate = new();
    public string SharedFolder { get; }
    public string Folder { get; }
    public string LogPath => Path.Combine(Folder, "Onboarding.log");
    public string Username { get; }
    public string Actor { get; }
    public OnboardingRunLog(string dataFilePath, string username, string actor)
    {
        Username = username; Actor = actor;
        var account = username.Trim().ToLowerInvariant();
        var safe = Regex.Replace(account, "[^a-z0-9_.-]", "_");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..12];
        var run = $"{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Guid.NewGuid():N}";
        SharedFolder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dataFilePath))!, "Logs", "Onboarding", $"user-{safe}-{hash}", run);
        Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InventoryManager", "OnboardingRuns", $"user-{safe}-{hash}", run);
        Directory.CreateDirectory(Folder);
        Write("Run", "Started", "Onboarding attempt started.");
    }
    public void Write(string step, string outcome, string detail)
    {
        var line = JsonSerializer.Serialize(new { AtUtc = DateTimeOffset.UtcNow.ToString("o"), Actor, Machine = Environment.MachineName,
            Username, Step = step, Outcome = outcome, Detail = Sanitize(detail) });
        lock (_gate)
        {
            using var file = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(file, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine(line); writer.Flush(); file.Flush(flushToDisk: true);
        }
        FlushShared();
    }

    public void FlushShared()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(SharedFolder);
                foreach (var source in Directory.EnumerateFiles(Folder).Where(p => p.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".result.json", StringComparison.OrdinalIgnoreCase)))
                    File.Copy(source, Path.Combine(SharedFolder, Path.GetFileName(source)), true);
            }
            catch (IOException) { /* The durable local copy is mirrored on the next update. */ }
            catch (UnauthorizedAccessException) { /* Continue with the operator's local diagnostic log. */ }
        }
    }
    public static string SafeError(Exception error) => $"{error.GetBaseException().GetType().Name}, code 0x{unchecked((uint)error.GetBaseException().HResult):X8}";
    public static string Sanitize(string text)
    {
        text = Regex.Replace(text, @"(?i)Bearer\s+[^\s\""']+", "Bearer [redacted]");
        text = Regex.Replace(text, @"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+", "[token redacted]");
        return Regex.Replace(text, @"(?i)(access_token|refresh_token|client_secret|password)\s*[:=]\s*[^\s,;]+", "$1=[redacted]");
    }
}
