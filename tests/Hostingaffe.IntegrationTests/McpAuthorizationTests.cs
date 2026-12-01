using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hostingaffe.Api.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class McpAuthorizationTests(PostgresFixture postgres)
{
    [Fact]
    public async Task The_browser_signs_in_at_this_instance_and_only_registered_callbacks_receive_responses()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var ct = TestContext.Current.CancellationToken;
        var fields = Request(instance);
        var url = QueryHelpers.AddQueryString(McpAuthorization.Path, fields);
        using var signIn = await instance.Client.GetAsync(url, ct);
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Equal("/mcp-sign-in" + url[McpAuthorization.Path.Length..], signIn.Headers.Location!.OriginalString);

        fields["redirect_uri"] = "https://other.example.test/callback";
        using var invalid = await instance.Browser.GetAsync(QueryHelpers.AddQueryString(McpAuthorization.Path, fields), ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Null(invalid.Headers.Location);
        Assert.Equal("invalid_request", (await invalid.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("code_challenge_method", "plain", "invalid_request")]
    [InlineData("code_challenge", "", "invalid_request")]
    [InlineData("resource", "https://different.example.test/api/mcp", "invalid_target")]
    [InlineData("scope", "unrecognized", "invalid_scope")]
    [InlineData("response_type", "token", "unsupported_response_type")]
    public async Task A_registered_client_gets_a_bound_OAuth_error_for_invalid_parameters(
        string key, string value, string error)
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var fields = Request(instance);
        fields[key] = value;
        using var response = await instance.Browser.GetAsync(QueryHelpers.AddQueryString(McpAuthorization.Path, fields),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var callback = response.Headers.Location!;
        Assert.Equal(McpTestInstance.Redirect, callback.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(callback.Query);
        Assert.Equal(error, query["error"].ToString());
        Assert.Equal(McpTestInstance.Issuer, query["iss"].ToString());
        Assert.Equal("client-state", query["state"].ToString());
        Assert.False(query.ContainsKey("code"));
    }

    [Fact]
    public async Task Consent_requires_a_same_origin_form_from_the_signed_in_browser()
    {
        await using var instance = await McpTestInstance.StartAsync(postgres);
        var ct = TestContext.Current.CancellationToken;
        var fields = Request(instance);
        fields["scope"] = McpOAuth.Scope + " " + McpOAuth.CredentialScope;
        using var page = await instance.Browser.GetAsync(QueryHelpers.AddQueryString(McpAuthorization.Path, fields), ct);
        var html = await page.Content.ReadAsStringAsync(ct);
        Assert.Contains("Test client", html);
        Assert.Contains(McpTestInstance.Redirect, html);
        Assert.Contains("long-lived credentials", html);
        Assert.Contains("up to 30 days", html);
        Assert.True(page.Headers.CacheControl?.NoStore);
        Assert.Contains("frame-ancestors 'none'", Assert.Single(page.Headers.GetValues("Content-Security-Policy")));

        using var contents = new FormUrlEncodedContent(new Dictionary<string, string> { ["decision"] = "allow" });
        using var wrongOrigin = await instance.Browser.PostAsync(McpAuthorization.Path, contents, ct);
        Assert.Equal(HttpStatusCode.Forbidden, wrongOrigin.StatusCode);
        Assert.Null(wrongOrigin.Headers.Location);

        using var unsigned = new HttpRequestMessage(HttpMethod.Post, McpAuthorization.Path)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["ticket"] = "expired", ["decision"] = "allow" })
        };
        unsigned.Headers.Add("Origin", McpTestInstance.Origin);
        using var badTicket = await instance.Browser.SendAsync(unsigned, ct);
        Assert.Equal(HttpStatusCode.BadRequest, badTicket.StatusCode);
        Assert.Null(badTicket.Headers.Location);
    }

    private static Dictionary<string, string?> Request(McpTestInstance instance) => new()
    {
        ["client_id"] = instance.ClientId,
        ["redirect_uri"] = McpTestInstance.Redirect,
        ["resource"] = McpTestInstance.Audience,
        ["response_type"] = "code",
        ["code_challenge"] = new string('A', 43),
        ["code_challenge_method"] = "S256",
        ["state"] = "client-state"
    };
}
