using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace InventoryManager.Core.Eset;

public enum EsetMoveOutcome
{
    Moved,
    AlreadyInGroup,
    DeviceNotFound,
    AmbiguousDevice,
    GroupNotFound,
    Failed,
}

public sealed record EsetMoveResult(EsetMoveOutcome Outcome, string Message)
{
    public bool IsSuccess => Outcome is EsetMoveOutcome.Moved or EsetMoveOutcome.AlreadyInGroup;
}

public sealed class EsetException(string message) : Exception(message);

/// <summary>
/// Moves a retired computer into a "Retired Devices" group in ESET PROTECT Cloud / Hub through ESET
/// Connect (https://help.eset.com/eset_connect). Deliberately only a MOVE: ESET's documented cloud
/// API has no delete-device or license-release call (checked 2026-10-14: Device Management offers
/// list/get/move/rename/import, Automation offers device tasks), so deleting those computers and
/// freeing their licenses stays a console job on that group.
/// <para>Flow: OAuth password grant (POST /oauth/token on the region's business-account host) ->
/// resolve the group by displayName (GET /v1/device_groups) -> find the device by name (GET
/// /v1/devices?displayNames=, falling back to originalDisplayName) -> POST /v1/devices/{uuid}:move
/// {"newParentUuid"}. Slow answers come back as 202 + a response-id header; the same request is
/// repeated with that header, as the docs describe. Nothing here throws to the caller - every
/// problem is reported as an <see cref="EsetMoveResult"/> so a retirement is never blocked by ESET.</para>
/// <para>Written from ESET's documentation and exercised against a fake server only; the Test
/// connection button in the app is how to confirm it against the real console.</para>
/// </summary>
public sealed class EsetConnectClient
{
    private readonly HttpClient _http;
    private readonly string _region;
    private readonly string _username;
    private readonly string _password;
    private readonly string _groupName;

    private string? _accessToken;
    private string? _refreshToken;
    private DateTime _tokenExpiresUtc = DateTime.MinValue;

    public EsetConnectClient(HttpClient http, string region, string username, string password, string retiredGroupName)
    {
        _http = http;
        _region = EsetSettingsStore.NormalizeRegion(region);
        _username = username;
        _password = password;
        _groupName = retiredGroupName.Trim();
    }

    private string IamHost => $"https://{_region}.business-account.iam.eset.systems";
    private string DeviceHost => $"https://{_region}.device-management.eset.systems";

    /// <summary>Signs in and finds the Retired group, changing nothing. For the Test connection button.</summary>
    public async Task<EsetMoveResult> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            var (_, groupFailure) = await FindGroupAsync(ct);
            return groupFailure ?? new EsetMoveResult(EsetMoveOutcome.Moved, $"Connected to ESET ({_region.ToUpperInvariant()}). The group \"{_groupName}\" was found.");
        }
        catch (Exception ex) when (ex is EsetException or HttpRequestException or TaskCanceledException or JsonException)
        {
            return new EsetMoveResult(EsetMoveOutcome.Failed, Describe(ex));
        }
    }

    public async Task<EsetMoveResult> MoveToRetiredGroupAsync(string computerName, CancellationToken ct)
    {
        var name = computerName.Trim();
        if (name.Length == 0)
        {
            return new EsetMoveResult(EsetMoveOutcome.Failed, "No computer name to look up in ESET.");
        }
        try
        {
            var (groupUuid, groupFailure) = await FindGroupAsync(ct);
            if (groupFailure is not null)
            {
                return groupFailure;
            }

            var matches = await FindDevicesAsync(name, ct);
            if (matches.Count == 0)
            {
                return new EsetMoveResult(EsetMoveOutcome.DeviceNotFound, $"'{name}' isn't in ESET (it may never have been managed, or was already removed).");
            }
            if (matches.Count > 1)
            {
                return new EsetMoveResult(EsetMoveOutcome.AmbiguousDevice, $"{matches.Count} ESET devices match '{name}', so none was moved. Move the right one in the ESET console.");
            }
            var device = matches[0];
            if (string.Equals(device.ParentGroupUuid, groupUuid, StringComparison.OrdinalIgnoreCase))
            {
                return new EsetMoveResult(EsetMoveOutcome.AlreadyInGroup, $"'{name}' is already in the \"{_groupName}\" group in ESET.");
            }

            var body = JsonSerializer.Serialize(new { newParentUuid = groupUuid });
            using var response = await SendAsync(() =>
                new HttpRequestMessage(HttpMethod.Post, $"{DeviceHost}/v1/devices/{Uri.EscapeDataString(device.Uuid)}:move")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }, ct);
            return new EsetMoveResult(EsetMoveOutcome.Moved, $"Moved '{name}' to the \"{_groupName}\" group in ESET.");
        }
        catch (Exception ex) when (ex is EsetException or HttpRequestException or TaskCanceledException or JsonException)
        {
            return new EsetMoveResult(EsetMoveOutcome.Failed, Describe(ex));
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => "ESET didn't answer in time.",
        HttpRequestException h => $"Couldn't reach ESET: {h.Message}",
        _ => ex.Message,
    };

    private sealed record DeviceRef(string Uuid, string DisplayName, string OriginalDisplayName, string ParentGroupUuid);

    /// <summary>The Retired group's uuid, or a ready-made failure result explaining why not.</summary>
    private async Task<(string Uuid, EsetMoveResult? Failure)> FindGroupAsync(CancellationToken ct)
    {
        var found = new List<string>();
        var pageToken = "";
        do
        {
            var token = pageToken;
            using var response = await SendAsync(() =>
                new HttpRequestMessage(HttpMethod.Get, $"{DeviceHost}/v1/device_groups?pageSize=1000&pageToken={Uri.EscapeDataString(token)}"), ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("deviceGroups", out var groups))
            {
                foreach (var g in groups.EnumerateArray())
                {
                    if (string.Equals(Str(g, "displayName").Trim(), _groupName, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(Str(g, "uuid"));
                    }
                }
            }
            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() ?? "" : "";
        }
        while (pageToken.Length > 0);

        return found.Count switch
        {
            0 => ("", new EsetMoveResult(EsetMoveOutcome.GroupNotFound, $"There's no group named \"{_groupName}\" in ESET. Create it in the ESET console (or change the name in File → ESET Connection).")),
            1 => (found[0], null),
            _ => ("", new EsetMoveResult(EsetMoveOutcome.Failed, $"{found.Count} ESET groups are named \"{_groupName}\" - rename one so the app can tell which to use.")),
        };
    }

    private async Task<List<DeviceRef>> FindDevicesAsync(string name, CancellationToken ct)
    {
        // Exact display-name filter first (cheap, one call). A renamed device keeps its original
        // name in originalDisplayName, which the filter doesn't search - then scan everything.
        var byName = await ListDevicesAsync(name, ct);
        var hits = byName.Where(d => NameMatches(d.DisplayName, name) || NameMatches(d.OriginalDisplayName, name)).DistinctBy(d => d.Uuid).ToList();
        if (hits.Count > 0)
        {
            return hits;
        }
        var all = await ListDevicesAsync(null, ct);
        return all.Where(d => NameMatches(d.DisplayName, name) || NameMatches(d.OriginalDisplayName, name)).DistinctBy(d => d.Uuid).ToList();
    }

    /// <summary>Equal, case-insensitive - or the same host written as a fully qualified name.</summary>
    private static bool NameMatches(string candidate, string name) =>
        candidate.Length > 0
        && (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase));

    private async Task<List<DeviceRef>> ListDevicesAsync(string? displayName, CancellationToken ct)
    {
        var result = new List<DeviceRef>();
        var pageToken = "";
        do
        {
            var token = pageToken;
            var query = (displayName is null ? "" : $"displayNames={Uri.EscapeDataString(displayName)}&") + $"pageSize=1000&pageToken={Uri.EscapeDataString(token)}";
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{DeviceHost}/v1/devices?{query}"), ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("devices", out var devices))
            {
                foreach (var d in devices.EnumerateArray())
                {
                    result.Add(new DeviceRef(Str(d, "uuid"), Str(d, "displayName"), Str(d, "originalDisplayName"), Str(d, "parentGroupUuid")));
                }
            }
            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() ?? "" : "";
        }
        while (pageToken.Length > 0);
        return result;
    }

    private static string Str(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // ---- transport ----

    /// <summary>Sends an authorized request, handling an expired token (401, retried once with a
    /// fresh sign-in) and ESET's "202 + response-id" slow-answer protocol. Throws
    /// <see cref="EsetException"/> for any other non-success status.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var reauthenticated = false;
        string? responseId = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var request = build();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(ct));
            if (responseId is not null)
            {
                request.Headers.TryAddWithoutValidation("response-id", responseId);
            }
            var response = await _http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Accepted && response.Headers.TryGetValues("response-id", out var ids))
            {
                responseId = ids.First();
                response.Dispose();
                await Task.Delay(attempt == 0 ? 500 : 1500, ct);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && !reauthenticated)
            {
                reauthenticated = true;
                response.Dispose();
                _accessToken = null;
                _tokenExpiresUtc = DateTime.MinValue;
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                response.Dispose();
                throw new EsetException(ErrorText(response.StatusCode, text));
            }
            return response;
        }
        throw new EsetException("ESET kept answering \"still working\" - try again in a few minutes.");
    }

    private static string ErrorText(HttpStatusCode status, string body)
    {
        var snippet = body.Length > 200 ? body[..200] : body;
        return status switch
        {
            HttpStatusCode.Unauthorized => "ESET rejected the sign-in (401). Check the API user name and password in File → ESET Connection.",
            HttpStatusCode.Forbidden => "ESET says access is denied (403). The API user needs permission to read and move devices.",
            (HttpStatusCode)429 => "ESET's rate limit was reached (429) - try again shortly.",
            _ => $"ESET returned {(int)status} {status}. {snippet}".Trim(),
        };
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_accessToken is not null && DateTime.UtcNow < _tokenExpiresUtc - TimeSpan.FromSeconds(60))
        {
            return _accessToken;
        }

        if (_refreshToken is not null)
        {
            try
            {
                await RequestTokenAsync([new("grant_type", "refresh_token"), new("refresh_token", _refreshToken)], ct);
                return _accessToken!;
            }
            catch (EsetException)
            {
                _refreshToken = null;   // fall through to a fresh password sign-in
            }
        }
        await RequestTokenAsync([new("grant_type", "password"), new("username", _username), new("password", _password)], ct);
        return _accessToken!;
    }

    private async Task RequestTokenAsync(IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{IamHost}/oauth/token") { Content = new FormUrlEncodedContent(form) };
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                await Task.Delay(1000, ct);
                continue;
            }
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new EsetException(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                    ? "ESET rejected the sign-in. Check the API user name and password in File → ESET Connection."
                    : ErrorText(response.StatusCode, text));
            }
            using var doc = JsonDocument.Parse(text);
            _accessToken = Str(doc.RootElement, "access_token");
            _refreshToken = Str(doc.RootElement, "refresh_token") is { Length: > 0 } r ? r : _refreshToken;
            var seconds = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 300;
            _tokenExpiresUtc = DateTime.UtcNow.AddSeconds(seconds);
            if (string.IsNullOrEmpty(_accessToken))
            {
                throw new EsetException("ESET's sign-in reply didn't contain an access token.");
            }
            return;
        }
        throw new EsetException("ESET's sign-in is taking too long - try again shortly.");
    }
}
