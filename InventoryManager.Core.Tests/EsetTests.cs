using System.Net;
using System.Text;
using System.Text.Json;
using InventoryManager.Core.Eset;

namespace InventoryManager.Core.Tests;

/// <summary>A fake ESET Connect: just enough of the documented endpoints to drive the client.</summary>
internal sealed class FakeEsetHandler : HttpMessageHandler
{
    public sealed record Seen(string Method, Uri Uri, string Body, string? Authorization, string? ResponseId);

    public List<Seen> Requests { get; } = [];
    public string GroupName { get; set; } = "Retired Devices";
    public string GroupUuid { get; set; } = "grp-retired";
    public bool IncludeGroup { get; set; } = true;
    public List<(string Uuid, string Display, string Original, string Parent)> Devices { get; } = [];
    public HttpStatusCode? TokenStatus { get; set; }
    public HttpStatusCode? DevicesStatus { get; set; }
    public int Unauthorized401Remaining { get; set; }
    public int Accepted202Remaining { get; set; }
    public Exception? ThrowOnSend { get; set; }
    public int PageSize { get; set; } = 1000;
    private int _tokenCount;

    public int TokenCalls => Requests.Count(r => r.Uri.AbsolutePath == "/oauth/token");
    public IEnumerable<Seen> Moves => Requests.Where(r => r.Uri.AbsolutePath.EndsWith(":move"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (ThrowOnSend is not null)
        {
            throw ThrowOnSend;
        }
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        request.Headers.TryGetValues("response-id", out var rid);
        Requests.Add(new Seen(request.Method.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString(), rid?.FirstOrDefault()));
        var path = request.RequestUri!.AbsolutePath;

        if (path == "/oauth/token")
        {
            if (TokenStatus is { } ts)
            {
                return Json(ts, "{\"error\":\"invalid_grant\"}");
            }
            _tokenCount++;
            return Json(HttpStatusCode.OK, $"{{\"access_token\":\"tok{_tokenCount}\",\"refresh_token\":\"ref{_tokenCount}\",\"token_type\":\"Bearer\",\"expires_in\":3600}}");
        }

        if (Unauthorized401Remaining > 0)
        {
            Unauthorized401Remaining--;
            return Json(HttpStatusCode.Unauthorized, "{}");
        }
        if (DevicesStatus is { } ds && path.StartsWith("/v1/devices"))
        {
            return Json(ds, "{}");
        }
        if (Accepted202Remaining > 0)
        {
            Accepted202Remaining--;
            var accepted = Json(HttpStatusCode.Accepted, "{}");
            accepted.Headers.Add("response-id", "resp-123");
            return accepted;
        }

        if (path == "/v1/device_groups")
        {
            var groups = IncludeGroup ? $"[{{\"uuid\":\"{GroupUuid}\",\"displayName\":\"{GroupName}\",\"parentGroupUuid\":\"root\"}},{{\"uuid\":\"other\",\"displayName\":\"Servers\"}}]" : "[]";
            return Json(HttpStatusCode.OK, $"{{\"deviceGroups\":{groups},\"nextPageToken\":\"\"}}");
        }
        if (path == "/v1/devices")
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var names = query["displayNames"];
            var token = query["pageToken"] ?? "";
            var pool = Devices.Where(d => names is null || string.Equals(d.Display, names, StringComparison.OrdinalIgnoreCase)).ToList();
            var start = token.Length == 0 ? 0 : int.Parse(token);
            var page = pool.Skip(start).Take(PageSize).ToList();
            var next = start + PageSize < pool.Count ? (start + PageSize).ToString() : "";
            var items = string.Join(",", page.Select(d => $"{{\"uuid\":\"{d.Uuid}\",\"displayName\":\"{d.Display}\",\"originalDisplayName\":\"{d.Original}\",\"parentGroupUuid\":\"{d.Parent}\"}}"));
            return Json(HttpStatusCode.OK, $"{{\"devices\":[{items}],\"nextPageToken\":\"{next}\"}}");
        }
        if (path.EndsWith(":move"))
        {
            return Json(HttpStatusCode.OK, "{\"device\":{}}");
        }
        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

public class EsetConnectClientTests
{
    private static (EsetConnectClient Client, FakeEsetHandler Handler) Make(string region = "us", string group = "Retired Devices", string password = "s3cret!")
    {
        var handler = new FakeEsetHandler();
        var client = new EsetConnectClient(new HttpClient(handler), region, "api.user@example.org", password, group);
        return (client, handler);
    }

    [Fact]
    public async Task MovesTheDeviceIntoTheRetiredGroup_WithTheDocumentedCalls()
    {
        var (client, h) = Make();
        h.Devices.Add(("dev-uuid-1", "DEV-1", "DEV-1", "grp-staff"));

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Moved, r.Outcome);
        var token = h.Requests.First(x => x.Uri.AbsolutePath == "/oauth/token");
        Assert.Equal("us.business-account.iam.eset.systems", token.Uri.Host);
        Assert.Contains("grant_type=password", token.Body);
        Assert.Contains("username=api.user%40example.org", token.Body);
        Assert.Contains("password=s3cret%21", token.Body);

        var move = Assert.Single(h.Moves);
        Assert.Equal("POST", move.Method);
        Assert.Equal("us.device-management.eset.systems", move.Uri.Host);
        Assert.Equal("/v1/devices/dev-uuid-1:move", move.Uri.AbsolutePath);
        using var body = JsonDocument.Parse(move.Body);
        Assert.Equal("grp-retired", body.RootElement.GetProperty("newParentUuid").GetString());
        Assert.StartsWith("Bearer tok1", move.Authorization);
    }

    [Fact]
    public async Task ReusesOneSignIn_AcrossAllTheCallsOfAMove()
    {
        var (client, h) = Make();
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "g"));

        await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(1, h.TokenCalls);
        Assert.True(h.Requests.Count(x => x.Uri.AbsolutePath != "/oauth/token") >= 3);
    }

    [Fact]
    public async Task UsesTheConfiguredRegionsHosts()
    {
        var (client, h) = Make(region: "eu");
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "g"));

        await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.All(h.Requests, x => Assert.StartsWith("eu.", x.Uri.Host));
    }

    [Fact]
    public async Task DeviceNotInEset_IsReported_AndNothingIsMoved()
    {
        var (client, h) = Make();
        h.Devices.Add(("d9", "OTHER-PC", "OTHER-PC", "g"));

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.DeviceNotFound, r.Outcome);
        Assert.Empty(h.Moves);
    }

    [Fact]
    public async Task ARenamedDevice_IsFoundByItsOriginalName_ViaFullScan()
    {
        var (client, h) = Make();
        h.Devices.Add(("d1", "Reception laptop", "DEV-1", "g"));   // renamed in the console

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Moved, r.Outcome);
        Assert.Equal("/v1/devices/d1:move", Assert.Single(h.Moves).Uri.AbsolutePath);
    }

    [Fact]
    public async Task AFullyQualifiedNameInEset_MatchesTheShortComputerName()
    {
        var (client, h) = Make();
        h.Devices.Add(("d1", "dev-1.contoso.local", "dev-1.contoso.local", "g"));

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Moved, r.Outcome);
    }

    [Fact]
    public async Task DEV1_DoesNotMatchDEV10()
    {
        var (client, h) = Make();
        h.Devices.Add(("d10", "DEV-10", "DEV-10", "g"));

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.DeviceNotFound, r.Outcome);
        Assert.Empty(h.Moves);
    }

    [Fact]
    public async Task TwoMatchingDevices_AreNeverGuessed()
    {
        var (client, h) = Make();
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "g"));
        h.Devices.Add(("d2", "DEV-1", "DEV-1", "g"));

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.AmbiguousDevice, r.Outcome);
        Assert.Empty(h.Moves);
    }

    [Fact]
    public async Task AlreadyInTheRetiredGroup_IsASuccess_WithoutAMove()
    {
        var (client, h) = Make();
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "grp-retired"));

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.AlreadyInGroup, r.Outcome);
        Assert.True(r.IsSuccess);
        Assert.Empty(h.Moves);
    }

    [Fact]
    public async Task MissingRetiredGroup_IsReported_BeforeAnyDeviceLookup()
    {
        var (client, h) = Make();
        h.IncludeGroup = false;
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "g"));

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.GroupNotFound, r.Outcome);
        Assert.Contains("Retired Devices", r.Message);
        Assert.DoesNotContain(h.Requests, x => x.Uri.AbsolutePath == "/v1/devices");
    }

    [Fact]
    public async Task GroupNameMatchIsCaseInsensitive()
    {
        var (client, h) = Make(group: "retired devices");
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "g"));

        Assert.Equal(EsetMoveOutcome.Moved, (await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task BadSignIn_FailsCleanly_AndNeverLeaksThePassword()
    {
        var (client, h) = Make(password: "very-secret-pw");
        h.TokenStatus = HttpStatusCode.BadRequest;

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Failed, r.Outcome);
        Assert.Contains("sign-in", r.Message);
        Assert.DoesNotContain("very-secret-pw", r.Message);
    }

    [Fact]
    public async Task AnExpiredToken_IsRefreshedOnce_AndTheCallRetried()
    {
        var (client, h) = Make();
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "g"));
        h.Unauthorized401Remaining = 1;

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Moved, r.Outcome);
        Assert.True(h.TokenCalls >= 2);
    }

    [Fact]
    public async Task ASlow202Answer_IsRetriedWithItsResponseId()
    {
        var (client, h) = Make();
        h.Devices.Add(("d1", "DEV-1", "DEV-1", "g"));
        h.Accepted202Remaining = 1;

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Moved, r.Outcome);
        Assert.Contains(h.Requests, x => x.ResponseId == "resp-123");
    }

    [Fact]
    public async Task Forbidden_ExplainsThePermissionProblem()
    {
        var (client, h) = Make();
        h.DevicesStatus = HttpStatusCode.Forbidden;

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Failed, r.Outcome);
        Assert.Contains("permission", r.Message);
    }

    [Fact]
    public async Task ANetworkFailure_IsAResult_NotAnException()
    {
        var (client, h) = Make();
        h.ThrowOnSend = new HttpRequestException("name resolution failed");

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Failed, r.Outcome);
        Assert.Contains("Couldn't reach ESET", r.Message);
    }

    [Fact]
    public async Task DevicesPastTheFirstPage_AreStillFound()
    {
        var (client, h) = Make();
        h.PageSize = 2;
        h.Devices.Add(("a", "A-1", "A-1", "g"));
        h.Devices.Add(("b", "B-1", "B-1", "g"));
        h.Devices.Add(("c", "DEV-1", "Renamed", "g"));   // forces the unfiltered scan, which needs page 2

        var r = await client.MoveToRetiredGroupAsync("DEV-1", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Moved, r.Outcome);
        Assert.Equal("/v1/devices/c:move", Assert.Single(h.Moves).Uri.AbsolutePath);
    }

    [Fact]
    public async Task TestConnection_ChangesNothing_AndReportsTheGroup()
    {
        var (client, h) = Make();

        var ok = await client.TestConnectionAsync(CancellationToken.None);
        Assert.Equal(EsetMoveOutcome.Moved, ok.Outcome);
        Assert.Contains("Retired Devices", ok.Message);
        Assert.Empty(h.Moves);

        h.IncludeGroup = false;
        var missing = await client.TestConnectionAsync(CancellationToken.None);
        Assert.Equal(EsetMoveOutcome.GroupNotFound, missing.Outcome);
    }

    [Fact]
    public async Task ABlankComputerName_IsRefusedWithoutAnyCall()
    {
        var (client, h) = Make();

        var r = await client.MoveToRetiredGroupAsync("  ", CancellationToken.None);

        Assert.Equal(EsetMoveOutcome.Failed, r.Outcome);
        Assert.Empty(h.Requests);
    }
}

public class EsetSettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"esetset_{Guid.NewGuid():N}");
    private readonly EsetSettingsStore _store;

    public EsetSettingsStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new EsetSettingsStore(Path.Combine(_dir, "eset-settings.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void NothingSaved_GivesDefaults_AndIsNotConfigured()
    {
        var s = _store.Load();
        Assert.Equal("us", s.Region);
        Assert.Equal("Retired Devices", s.RetiredGroupName);
        Assert.Equal("", s.Username);
        Assert.Null(_store.LoadPassword());
        Assert.False(_store.IsConfigured());
    }

    [Fact]
    public void SaveAndLoad_RoundTrips_AndThePasswordIsNotStoredInTheClear()
    {
        _store.Save(new EsetSettings { Region = "eu", RetiredGroupName = "Retired", Username = "api.user" }, "My-Secret-Pw-123");

        Assert.Equal("My-Secret-Pw-123", _store.LoadPassword());
        var s = _store.Load();
        Assert.Equal(("eu", "Retired", "api.user"), (s.Region, s.RetiredGroupName, s.Username));
        Assert.True(_store.IsConfigured());
        var onDisk = File.ReadAllText(_store.FilePath);
        Assert.DoesNotContain("My-Secret-Pw-123", onDisk);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("My-Secret-Pw-123")), onDisk);
    }

    [Fact]
    public void SavingWithoutANewPassword_KeepsTheOldOne()
    {
        _store.Save(new EsetSettings { Username = "api.user" }, "pw-one");
        _store.Save(new EsetSettings { Region = "ca", Username = "api.user", RetiredGroupName = "Gone" }, null);

        Assert.Equal("pw-one", _store.LoadPassword());
        Assert.Equal("ca", _store.Load().Region);
    }

    [Fact]
    public void AnEmptyNewPassword_RemovesTheSavedOne()
    {
        _store.Save(new EsetSettings { Username = "api.user" }, "pw-one");
        _store.Save(new EsetSettings { Username = "api.user" }, "");

        Assert.Null(_store.LoadPassword());
        Assert.False(_store.IsConfigured());
    }

    [Fact]
    public void Clear_RemovesEverything()
    {
        _store.Save(new EsetSettings { Username = "api.user" }, "pw");
        _store.Clear();

        Assert.False(File.Exists(_store.FilePath));
        Assert.False(_store.IsConfigured());
        _store.Clear();   // clearing nothing is fine
    }

    [Fact]
    public void ACorruptFile_FallsBackToDefaults_InsteadOfThrowing()
    {
        File.WriteAllText(_store.FilePath, "{ not json");

        Assert.Equal("us", _store.Load().Region);
        Assert.Null(_store.LoadPassword());
    }

    [Fact]
    public void GarbageCiphertext_IsTreatedAsNoPassword()
    {
        File.WriteAllText(_store.FilePath, "{\"Username\":\"u\",\"ProtectedPassword\":\"AAAA\"}");

        Assert.Null(_store.LoadPassword());
        Assert.False(_store.IsConfigured());
    }

    [Theory]
    [InlineData("US", "us")]
    [InlineData(" eu ", "eu")]
    [InlineData("mars", "us")]
    [InlineData(null, "us")]
    public void RegionIsNormalized_AndUnknownFallsBackToUs(string? input, string expected) =>
        Assert.Equal(expected, EsetSettingsStore.NormalizeRegion(input));
}
