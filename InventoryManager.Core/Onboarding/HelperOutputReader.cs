using System.Diagnostics;
using System.Text;
namespace InventoryManager.Core.Onboarding;

public static class HelperOutputReader
{
    public static Task<string> ReadAsync(Process process,Action<string> output,CancellationToken cancellation) =>
        ReadAsync(process.StandardOutput,process.StandardError,process.WaitForExitAsync(cancellation),output,cancellation);

    // Browser sign-in descendants can inherit the pipes after the owned helper has exited.
    // Bound output draining after exit; callers still validate the helper's exit code and result.
    public static async Task<string> ReadAsync(StreamReader stdout,StreamReader stderr,Task exited,Action<string> output,CancellationToken cancellation)
    {
        using var drain=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var errors=new StringBuilder();
        async Task Pump(StreamReader reader,Action<string> line)
        {
            try
            {
                while(await reader.ReadLineAsync(drain.Token).AsTask().WaitAsync(drain.Token) is {} value)line(value);
            }
            catch(OperationCanceledException) when(drain.IsCancellationRequested) { }
        }
        var reads=Task.WhenAll(Pump(stdout,output),Pump(stderr,line=>errors.AppendLine(line)));
        try
        {
            await exited.WaitAsync(cancellation);
            drain.CancelAfter(TimeSpan.FromSeconds(2));
            await reads;
            cancellation.ThrowIfCancellationRequested();
            return errors.ToString();
        }
        finally { drain.Cancel(); }
    }
}
