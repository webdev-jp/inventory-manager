using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InventoryManager.Core.Tickets;

public sealed record HappyFoxApiCredentials(string ApiKey, string AuthCode, bool PostReplies = false);

public sealed class HappyFoxApiCredentialStore(string path)
{
    public HappyFoxApiCredentials? Load()
    {
        if (!File.Exists(path)) return null;
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<HappyFoxApiCredentials>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Enable(HappyFoxApiCredentials credentials)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var plain = JsonSerializer.SerializeToUtf8Bytes(credentials);
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public void Disable() => File.Delete(path);
}

/// <summary>Ticket import and staff replies for the Contoso HappyFox tenant.</summary>
public static partial class HappyFoxTicketApi
{
    private static readonly Uri Endpoint = new("https://support.contoso.example/api/1.1/json/");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(20) };

    public static async Task ValidateAsync(HappyFoxApiCredentials credentials)
    {
        _ = await ReadPageAsync(credentials, DateTimeOffset.UtcNow.AddDays(-1), 1, 1, CancellationToken.None);
        _ = await ReadOwnerAgentAsync(Client, credentials, CancellationToken.None);
    }

    public static async Task<IReadOnlyList<ImportedHappyFoxTicket>> ReadAsync(HappyFoxApiCredentials credentials, DateTimeOffset since)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var tickets = new List<ImportedHappyFoxTicket>();
        for (var page = 1; page <= 100; page++)
        {
            var (items, pageCount) = await ReadPageAsync(credentials, since, page, 50, timeout.Token);
            tickets.AddRange(items);
            if (page >= pageCount) return tickets;
        }
        throw new InvalidOperationException("The HappyFox API returned more than 100 pages for this scan.");
    }

    private static async Task<(IReadOnlyList<ImportedHappyFoxTicket> Tickets, int PageCount)> ReadPageAsync(
        HappyFoxApiCredentials credentials, DateTimeOffset since, int page, int size, CancellationToken cancellationToken)
    {
        var date = since.UtcDateTime.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
        var query = Uri.EscapeDataString($"last-modified-on-or-after:\"{date}\"");
        var uri = new UriBuilder(new Uri(Endpoint, "tickets/")) { Query = $"status=_all&size={size}&page={page}&q={query}" }.Uri;
        using var request = CreateRequest(credentials, HttpMethod.Get, uri);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("HappyFox denied API access. Check the API key and auth code in HappyFox API settings.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("HappyFox rate-limited the import. Wait for the next scheduled check.");
        response.EnsureSuccessStatusCode();
        using var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var stream = await response.Content.ReadAsStreamAsync(bodyTimeout.Token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: bodyTimeout.Token);
        return ParsePage(json.RootElement);
    }

    private static HttpRequestMessage CreateRequest(HappyFoxApiCredentials credentials, HttpMethod method, Uri uri)
    {
        if (string.IsNullOrWhiteSpace(credentials.ApiKey) || string.IsNullOrWhiteSpace(credentials.AuthCode)
            || credentials.ApiKey.Contains(':') || (credentials.ApiKey + credentials.AuthCode).Any(char.IsControl))
            throw new ArgumentException("Enter a HappyFox API key and auth code.");

        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.ApiKey + ":" + credentials.AuthCode)));
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    public static (IReadOnlyList<ImportedHappyFoxTicket> Tickets, int PageCount) ParsePage(JsonElement json)
    {
        if (!json.TryGetProperty("page_info", out var info) || !info.TryGetProperty("page_count", out var pages)
            || !pages.TryGetInt32(out var count) || count < 0 || !json.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The HappyFox API returned an unrecognized ticket list.");

        return (data.EnumerateArray().Select(ParseTicket).ToArray(), count);
    }

    private static ImportedHappyFoxTicket ParseTicket(JsonElement row)
    {
        var number = HappyFoxTicketImport.Normalize(Text(row, "display_id"));
        if (AssetTicketEditsStore.StaffTicketUrl(number) is null || Time(row, "created_at") is not { } created)
            throw new InvalidDataException("A HappyFox API ticket was missing its number or creation date.");

        var modified = Time(row, "last_modified") ?? Time(row, "last_updated_at") ?? created;
        return new(number, HappyFoxTicketImport.Title(Text(row, "subject")), NestedName(row, "user"), created,
            HappyFoxTicketImport.Limit(Text(row, "first_message"), 12000), "HappyFox API", NestedName(row, "category"),
            NestedName(row, "status"), NestedName(row, "assigned_to"), modified);
    }

    private static string Text(JsonElement row, string field) => row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string NestedName(JsonElement row, string field) => row.TryGetProperty(field, out var value) ? Text(value, "name") : "";

    private static DateTimeOffset? Time(JsonElement row, string field) => DateTimeOffset.TryParse(Text(row, field),
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;
}
