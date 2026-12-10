using System.Diagnostics;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Security;
namespace InventoryManager.Core.Offboarding;

public sealed record AutomaticOffboardingResult(bool Success, string Message, string ResultPath);
public static class AutomaticOffboardingRunner
{
    public static async Task<AutomaticOffboardingResult> RunAsync(ScheduledTermination entry, string scriptPath, string? credentialFile, CancellationToken cancellation, string? logRoot = null)
    {
        using var scriptLock = new FileStream(scriptPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var signature = ScriptSignatureVerifier.Verify(scriptPath, OffboardingScriptSigning.AllowedSignerThumbprints);
        if (!signature.IsValid) throw new InvalidOperationException("Offboarding script signature refused: " + signature.Detail);
        var folder = OffboardingLogStore.Create(logRoot ?? @"\\fileserver.example.test\IT-Apps\InventoryAppData\Logs", entry.Username);
        var planPath = Path.Combine(folder, "plan.json");
        var resultPath = Path.Combine(folder, "result.json");
        File.WriteAllText(planPath, JsonSerializer.Serialize(entry));
        using var resource = typeof(AutomaticOffboardingRunner).Assembly.GetManifestResourceStream("InventoryManager.Core.Offboarding.AutomaticOffboarding.ps1")!;
        using var reader = new StreamReader(resource);
        var bootstrap = await reader.ReadToEndAsync(cancellation);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(bootstrap)) }) start.ArgumentList.Add(arg);
        start.Environment["INVMGR_PLAN"] = planPath;
        start.Environment["INVMGR_RESULT"] = resultPath;
        start.Environment["INVMGR_CREDENTIAL"] = credentialFile ?? "";
        start.Environment["INVMGR_SCRIPT"] = scriptPath;
        start.Environment["INVMGR_CLOUD"] = CloudOffboardingSettings.FilePath;
        start.Environment["INVMGR_LOGDIR"] = folder;
        using var process = OperatorProcessIdentity.Start(start) ?? throw new IOException("Could not launch scheduled offboarding.");
        using var job = new OffboardingProcessJob(process);
        File.WriteAllText(planPath + ".ready", "ready");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromHours(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await File.WriteAllTextAsync(Path.Combine(folder, "output.log"), await stdout + Environment.NewLine + await stderr);
            try { OffboardingLogStore.Complete(folder); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw new InvalidOperationException("Automatic offboarding stopped or timed out. Inspect its saved results before rescheduling: " + folder);
        }
        var error = await stderr;
        await File.WriteAllTextAsync(Path.Combine(folder, "output.log"), await stdout + Environment.NewLine + error);
        var session = OffboardingOutcomeEvaluator.TryParseSession(File.Exists(resultPath) ? await File.ReadAllTextAsync(resultPath) : null);
        var outcome = OffboardingOutcomeEvaluator.Evaluate(session, entry.Username, entry.AutomaticPlan?.UserSid);
        var run = session?.Runs.LastOrDefault();
        var success = process.ExitCode == 0 && outcome.Kind == OffboardingOutcomeKind.Succeeded && run is not null
            && entry.AutomaticPlan!.Steps.All(id => run.Steps.Any(s => s.Id == id && OffboardingOutcomeEvaluator.IsSatisfied(s)));
        try { OffboardingLogStore.Complete(folder); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return new(success, success ? "All selected account actions completed. Device retirement is separate."
            : (string.IsNullOrWhiteSpace(error) ? "Run did not complete all selected actions. Review results before rescheduling." : error.Trim()), resultPath);
    }
}

