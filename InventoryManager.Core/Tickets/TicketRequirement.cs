using System.Text.RegularExpressions;

namespace InventoryManager.Core.Tickets;

public sealed class TicketRequiredException(string message="Enter a ticket number or select Create ticket before making this change.") : InvalidOperationException(message);

public static class TicketRequirement
{
    private static readonly AsyncLocal<string?> Scoped=new();
    private static readonly AsyncLocal<bool> RoutineInventoryAudit=new();
    private static readonly AsyncLocal<bool> DeviceImport=new();
    private static readonly AsyncLocal<bool> AdReconciliation=new();
    private static readonly AsyncLocal<Func<string>?> TestResolver=new();
    private static readonly AsyncLocal<Func<string>?> TestPeek=new();
    private static readonly AsyncLocal<Action<string>?> TestConfirmed=new();
    private static readonly AsyncLocal<string?> TestActor=new();
    private static readonly AsyncLocal<Action<string>?> TestBypassAudit=new();
    private static Func<string>? _resolver,_peek;
    private static Action<string>? _confirmed;
    private static Func<string>? _actor;
    private static Action<string>? _bypassAudit;
    private static readonly object BypassGate=new();
    private static readonly HashSet<string> AuditedBypasses=new(StringComparer.OrdinalIgnoreCase);
    public static bool IsBypassOwner(string actor)=>actor.Equals("suexampleowner",StringComparison.OrdinalIgnoreCase);
    public static bool CanBypass=>IsBypassOwner(TestActor.Value??_actor?.Invoke()??"");
    public static bool IsBypass(string? ticket)=>Regex.IsMatch(ticket??"",@"\ABYPASS-[A-Fa-f0-9]{32}\z");
    public static string NewBypass()=>CanBypass?"BYPASS-"+Guid.NewGuid().ToString("N"):throw new UnauthorizedAccessException("Only suexampleowner can skip a required ticket.");
    public static void RefuseBypassEmail(string? ticket)
    {if(IsBypass(ticket))throw new InvalidOperationException("This action used Skip ticket. Ticket creation and ticket replies are disabled for it.");}
    public static bool IsConfigured=>_resolver is not null||TestResolver.Value is not null;
    public static string Current=>RoutineInventoryAudit.Value||DeviceImport.Value?"":Scoped.Value??(TestPeek.Value??_peek)?.Invoke()??"";
    public static bool HasScopedBypass => !RoutineInventoryAudit.Value && !DeviceImport.Value && IsBypass(Scoped.Value);
    public static bool IsDeviceImport=>DeviceImport.Value;
    public static bool IsAdReconciliation=>AdReconciliation.Value;
    // Automatic inventory reconciliation is logged, but is not a helpdesk task.
    // Keep the exemption scoped to the synchronous reconciliation/save callback.
    public static IDisposable BeginAdReconciliation()
    {
        var previous=AdReconciliation.Value;
        var routine=BeginRoutineInventoryAudit();AdReconciliation.Value=true;
        return new Restore(()=>{AdReconciliation.Value=previous;routine.Dispose();});
    }
    public static IDisposable BeginDeviceImport()
    {
        var previous=DeviceImport.Value;DeviceImport.Value=true;
        return new Restore(()=>DeviceImport.Value=previous);
    }
    public static bool IsRoutineInventoryAudit=>RoutineInventoryAudit.Value;
    // Limited to mirrors of already-saved, non-assignment inventory details (AD Notes/description).
    public static IDisposable BeginRoutineInventoryAudit()
    {
        var previous=RoutineInventoryAudit.Value;RoutineInventoryAudit.Value=true;
        return new Restore(()=>RoutineInventoryAudit.Value=previous);
    }
    public static void Configure(Func<string> resolver,Func<string> peek,Action<string>? confirmed=null,Func<string>? actor=null,Action<string>? bypassAudit=null)
    {_resolver=resolver;_peek=peek;_confirmed=confirmed;_actor=actor;_bypassAudit=bypassAudit;lock(BypassGate)AuditedBypasses.Clear();}
    public static void Clear(){_resolver=null;_peek=null;_confirmed=null;_actor=null;_bypassAudit=null;lock(BypassGate)AuditedBypasses.Clear();}
    public static string ConfirmChoice(string ticket){var value=Validate(ticket);(TestConfirmed.Value??_confirmed)?.Invoke(value);return value;}
    public static bool IsCreate(string? ticket)=>Regex.IsMatch(ticket??"",@"\ANEW-[A-Fa-f0-9]{32}\z");
    public static string NewRequest()=>"NEW-"+Guid.NewGuid().ToString("N");
    public static string Display(string? ticket)=>IsBypass(ticket)?"Ticket skipped by suexampleowner":IsCreate(ticket)?"New helpdesk ticket requested":TicketReference.Normalize(ticket);
    public static string Validate(string? value)
    {
        var ticket=TicketReference.Normalize(value);
        if(ticket.StartsWith("BYPASS-",StringComparison.OrdinalIgnoreCase))
        {
            if(!IsBypass(ticket)||!CanBypass)throw new TicketRequiredException("Only the signed-in suexampleowner account can skip a required ticket. Enter a ticket or select Create ticket.");
            return ticket;
        }
        if(IsCreate(ticket))return ticket;
        if(!Regex.IsMatch(ticket,@"\A[A-Za-z0-9&/#-]{1,64}\z")||!Regex.IsMatch(ticket,"[0-9]"))throw new TicketRequiredException();
        return ticket;
    }
    public static string Require(string? supplied=null)
    {
        if(RoutineInventoryAudit.Value||DeviceImport.Value)return "";
        var value=TicketReference.Normalize(supplied);
        if(value.Length==0)value=Scoped.Value??"";
        if(value.Length==0)value=(TestPeek.Value??_peek)?.Invoke()??"";
        if(value.Length==0&&(TestResolver.Value??_resolver) is {} resolve)value=resolve();
        value=IsConfigured||value.StartsWith("BYPASS-",StringComparison.OrdinalIgnoreCase)?Validate(value):TicketReference.Normalize(value);
        if(IsBypass(value))lock(BypassGate)
        {
            var key=(TestActor.Value??_actor?.Invoke()??"")+":"+value;
            if(!AuditedBypasses.Contains(key))
            {
                var record=TestBypassAudit.Value??_bypassAudit??throw new InvalidOperationException("Shared audit logging must be available before skipping a ticket.");
                record(value);AuditedBypasses.Add(key);
            }
        }
        return value;
    }
    public static IDisposable Begin(string? ticket=null)
    {
        var previous=Scoped.Value;Scoped.Value=Require(ticket);return new Restore(()=>Scoped.Value=previous);
    }
    public static IDisposable TestConfiguration(Func<string> resolver,Func<string>? peek=null,Action<string>? confirmed=null,string? actor=null,Action<string>? bypassAudit=null)
    {
        var previous=TestResolver.Value;var previousPeek=TestPeek.Value;var previousConfirmed=TestConfirmed.Value;
        var previousActor=TestActor.Value;var previousAudit=TestBypassAudit.Value;
        TestResolver.Value=resolver;TestPeek.Value=peek;TestConfirmed.Value=confirmed;
        TestActor.Value=actor;TestBypassAudit.Value=bypassAudit;
        return new Restore(()=>{TestResolver.Value=previous;TestPeek.Value=previousPeek;TestConfirmed.Value=previousConfirmed;TestActor.Value=previousActor;TestBypassAudit.Value=previousAudit;});
    }
    private sealed class Restore(Action restore):IDisposable{public void Dispose()=>restore();}
}
