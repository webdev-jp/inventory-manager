using System.Net;
using System.Text;
using InventoryManager.Core.RemoteSupport;

namespace InventoryManager.Core.Tests;

public class SplashtopApiTests
{
    private const string Uuid = "44444444444444448444444444444444";
    private const string User = """{"result":20200,"data":{"email":"support@example.org","scopes":{"team_computers":{"stb_team_id":123}}}}""";
    private const string Computers = """{"result":20200,"data":[{"id":456,"uuid":"44444444444444448444444444444444","name":"Reception","host_name":"LAB-DEVICE-81","online_status":true}]}""";
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method); Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("offline-test-token", request.Headers.Authorization?.Parameter);
            Requests.Add(request.RequestUri!.AbsoluteUri); return Task.FromResult(reply(request));
        }
    }
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task DiscoversTeamAndLoadsComputersUsingReadOnlyCalls()
    {
        var handler = new Handler(request => Json(request.RequestUri!.AbsolutePath.EndsWith("basic_info") ? User : Computers));
        using var http = new HttpClient(handler);
        var catalog = await new SplashtopApi(http).Load("US", "offline-test-token");
        Assert.Equal(123, catalog.TeamId); Assert.Single(catalog.Computers); Assert.True(catalog.Computers[0].Online);
        Assert.Equal("https://webapi.splashtop.com/api/open/v1/teams/123/computers", handler.Requests[1]);
        Assert.Equal(Uuid, SplashtopApi.Matches("lab-device-81", catalog.Computers).Single().Uuid);
        var uri = SplashtopApi.ConnectionUri(catalog.Computers[0].Uuid);
        Assert.Equal("st-business://com.splashtop.business/?uuid=" + Uuid, uri.AbsoluteUri);
        Assert.DoesNotContain("account=", uri.AbsoluteUri); Assert.DoesNotContain("token", uri.AbsoluteUri);
    }

    [Fact]
    public void DuplicateNamesRequireSelectionAndSubstringDoesNotMatch()
    {
        var devices = new[] { new SplashtopComputer("1", Uuid, "LAB-DEVICE-81", "OTHER", true), new SplashtopComputer("2", "11111111111111111111111111111111", "Other label", "LAB-DEVICE-81.example.org", true) };
        Assert.Equal(2, SplashtopApi.Matches("LAB-DEVICE-81", devices).Count);
        Assert.Empty(SplashtopApi.Matches("LAB-DEVICE-8", devices)); Assert.Empty(SplashtopApi.Matches("", devices));
    }

    [Theory]
    [InlineData(401)] [InlineData(403)] [InlineData(429)] [InlineData(302)]
    public async Task AuthFailureRateLimitAndRedirectNeverBecomeAComputerList(int status)
    {
        var handler = new Handler(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("offline-test-token") });
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new SplashtopApi(http).Load("US", "offline-test-token"));
        Assert.DoesNotContain("offline-test-token", error.ToString()); Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("{\"result\":20200,\"data\":{}}")] // Missing computer scope.
    [InlineData("{\"result\":20403,\"data\":{}}")] // Application error in HTTP 200.
    public async Task MissingScopeOrApiErrorFailsClosed(string body)
    {
        using var http = new HttpClient(new Handler(_ => Json(body)));
        await Assert.ThrowsAnyAsync<Exception>(() => new SplashtopApi(http).Load("US", "offline-test-token"));
    }

    [Theory]
    [InlineData("{\"result\":20200,\"data\":{\"computers\":[]}}")]
    [InlineData("{\"result\":20200,\"data\":[{\"uuid\":\"https://wrong.example\"}]}")]
    [InlineData("{\"result\":20200,\"data\":[{\"uuid\":\"44444444444444448444444444444444\"},{\"uuid\":\"44444444444444448444444444444444\"}]}")]
    public async Task InvalidListOrDuplicateTargetCannotLaunch(string body)
    {
        using var http = new HttpClient(new Handler(request => Json(request.RequestUri!.AbsolutePath.EndsWith("basic_info") ? User : body)));
        await Assert.ThrowsAsync<InvalidDataException>(() => new SplashtopApi(http).Load("US", "offline-test-token"));
    }

    [Fact]
    public async Task InvalidRegionOrTokenCannotSendCredentialsToAnotherHost()
    {
        var handler = new Handler(_ => throw new Exception("Must not send")); using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => new SplashtopApi(http).Load("https://wrong.example", "offline-test-token"));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => new SplashtopApi(http).Load("US", "secret\r\nAuthorization:bad"));
        Assert.DoesNotContain("secret", error.Message); Assert.Empty(handler.Requests);
    }

    [Fact]
    public void SavedTokenIsEncryptedBoundToOperatorAndCanBeForgotten()
    {
        var folder = Path.Combine(Path.GetTempPath(), "splashtop-account-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SplashtopAccountStore(folder, "su-test"); store.Save("US", "offline-test-token");
            Assert.DoesNotContain("offline-test-token", File.ReadAllText(Directory.GetFiles(folder).Single()));
            Assert.Equal("offline-test-token", store.Load()!.Value.Token);
            Assert.Null(new SplashtopAccountStore(folder, "other-admin").Load());
            store.Clear(); Assert.Null(store.Load());
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
}
