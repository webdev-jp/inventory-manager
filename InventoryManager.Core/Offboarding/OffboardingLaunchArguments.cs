namespace InventoryManager.Core.Offboarding;

/// <summary>The command-line arguments Inventory Manager passes to Offboarding2026.ps1 for a normal
/// (non-undo) offboarding window. Kept in one place so the queued and ordinary launches can't drift and
/// the argument shape can be unit-tested.</summary>
public static class OffboardingLaunchArguments
{
    /// <summary>
    /// <paramref name="prefillTicket"/> is the queued ticket for a queue launch and empty for every other
    /// window - the script always receives the parameter (an empty value leaves the Ticket box blank, so
    /// ordinary windows behave exactly as before). The user to load and the AD identity to verify
    /// (<paramref name="expectedSid"/>) are always passed, and nothing here turns Test Mode off.
    /// </summary>
    public static IReadOnlyList<string> Build(string username, string expectedSid, string? prefillTicket, string resultFile, string accessReportDirectory) =>
    [
        "-PrefillSearch", username,
        "-ExpectedSid", expectedSid,
        "-PrefillTicket", InventoryManager.Core.Tickets.TicketReference.Normalize(prefillTicket),
        "-ResultFile", resultFile,
        "-AccessReportDirectory", accessReportDirectory,
    ];
}
