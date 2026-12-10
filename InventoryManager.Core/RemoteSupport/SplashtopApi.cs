using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InventoryManager.Core.RemoteSupport;

public sealed record SplashtopComputer(string Id, string Uuid, string Name, string HostName, bool? Online);
public sealed record SplashtopCatalog(long TeamId, string Account, IReadOnlyList<SplashtopComputer> Computers);

public sealed class SplashtopApi(HttpClient http)
{
    public static Uri BaseUrl(string region) => new(region switch
    {
        "US" => "https://webapi.splashtop.com/api/open/v1/",
        "EU" => "https://webapi.splashtop.eu/api/open/v1/",
        "OC" => "https://webapi.splashtop.nr/api/open/v1/",
        _ => throw new ArgumentException("Choose a Splashtop region."),
    });

    private async Task<JsonElement> Get(string region, string token, string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Enter a Splashtop API token.");
        if (!Regex.IsMatch(token.Trim(), @"\A[A-Za-z0-9._~+/=-]{1,16384}\z"))
            throw new ArgumentException("The API token contains invalid characters. Copy only the token value from Splashtop.");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUrl(region), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Splashtop returned HTTP {(int)response.StatusCode}. Check the region, token expiration and API permissions. The token was not logged.");
        // Bound the response, including servers that do not send Content-Length.
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream(); var buffer = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (bytes.Length + count > 16 * 1024 * 1024) throw new InvalidDataException("Splashtop response exceeded the supported size.");
            bytes.Write(buffer, 0, count);
        }
        using var document = JsonDocument.Parse(bytes.ToArray());
        var root = document.RootElement;
        if (!root.TryGetProperty("result", out var result) || !result.TryGetInt32(out var code) || code != 20200
            || !root.TryGetProperty("data", out var data))
            throw new InvalidDataException("Splashtop did not return a successful API result. Check token permissions and subscription API access.");
        return data.Clone();
    }

    public async Task<SplashtopCatalog> Load(string region, string token, CancellationToken ct = default)
    {
        var user = await Get(region, token, "users/basic_info", ct);
        if (!user.TryGetProperty("scopes", out var scopes) || !scopes.TryGetProperty("team_computers", out var scope)
            || !scope.TryGetProperty("stb_team_id", out var team) || !team.TryGetInt64(out var teamId) || teamId <= 0)
            throw new InvalidOperationException("The token needs Basic User Info (users) and Computer Info (team_computers) access for your Splashtop team.");
        var data = await Get(region, token, $"teams/{teamId}/computers", ct);
        if (data.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Splashtop returned an unexpected computer list; no computer was selected.");
        var computers = new List<SplashtopComputer>();
        static string Text(JsonElement obj, string key) => obj.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : "";
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Splashtop returned an invalid computer entry.");
            var uuid = Text(row, "uuid");
            if (!ValidUuid(uuid)) throw new InvalidDataException("Splashtop returned a computer without a valid connection ID; refresh or contact Splashtop support.");
            bool? online = row.TryGetProperty("online_status", out var state) ? state.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Number when state.TryGetInt32(out var number) && number is 0 or 1 => number == 1, _ => null } : null;
            computers.Add(new(Text(row, "id"), uuid, Text(row, "name"), Text(row, "host_name"), online));
        }
        if (computers.Select(c => c.Uuid).Distinct(StringComparer.OrdinalIgnoreCase).Count() != computers.Count)
            throw new InvalidDataException("Splashtop returned duplicate connection IDs; no computer was selected.");
        return new(teamId, Text(user, "email"), computers);
    }

    public static bool ValidUuid(string value) => Regex.IsMatch(value, @"\A(?:[a-fA-F0-9]{32}|[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12})\z");

    public static Uri ConnectionUri(string uuid)
    {
        if (!ValidUuid(uuid)) throw new ArgumentException("Invalid Splashtop computer ID.");
        // Omitting account intentionally reuses the identity remembered by Splashtop Business.
        return new("st-business://com.splashtop.business/?uuid=" + Uri.EscapeDataString(uuid));
    }

    public static IReadOnlyList<SplashtopComputer> Matches(string deviceName, IEnumerable<SplashtopComputer> computers)
    {
        static string Normalize(string value) => value.Trim().TrimEnd('.').Split('.')[0].ToUpperInvariant();
        var key = Normalize(deviceName);
        if (string.IsNullOrWhiteSpace(key)) return [];
        // Consider both labels. Never pick an arbitrary device when two names match.
        return computers.Where(c => Normalize(c.Name) == key || Normalize(c.HostName) == key).ToArray();
    }
}
