using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using ModelContextProtocol.Client;

namespace McpGateway.Tests;

/// <summary>The browser sign-in, with the same request Claude Code sends to the pre-registered client.</summary>
public sealed partial class SignInTests(Stack stack)
{
    private const string Realm = "http://localhost:8080/realms/mcp-gateway/protocol/openid-connect";
    private const string Redirect = "http://localhost:8090/callback";

    [Fact]
    public async Task Authorization_code_with_pkce_yields_a_token_the_gateway_accepts()
    {
        using var browser = new HttpClient(new LocalhostCookies());
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        using var page = await browser.GetAsync(AuthorizeUrl($"&code_challenge={challenge}&code_challenge_method=S256"), Token);
        var html = await page.Content.ReadAsStringAsync(Token);
        Assert.True(page.StatusCode == HttpStatusCode.OK, $"{page.StatusCode} {page.Headers.Location}");

        var response = await SubmitAsync(browser, html, new() { ["username"] = "alice", ["password"] = "alice" });
        // prompt=consent adds one more page.
        for (var hop = 0; hop < 3 && response.Headers.Location?.OriginalString.StartsWith(Redirect) != true; hop++)
        {
            if (response.Headers.Location is { } next) response = await browser.GetAsync(next, Token);
            else response = await SubmitAsync(browser, await response.Content.ReadAsStringAsync(Token), new() { ["accept"] = "Yes" });
        }

        var callback = HttpUtility.ParseQueryString(response.Headers.Location!.Query);
        Assert.Equal("http://localhost:8080/realms/mcp-gateway", callback["iss"]);

        using var tokens = await browser.PostAsync($"{Realm}/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = "claude-code", ["code"] = callback["code"]!,
            ["redirect_uri"] = Redirect, ["code_verifier"] = verifier, ["resource"] = Stack.Mcp,
        }), Token);
        var body = await tokens.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True(tokens.IsSuccessStatusCode, body.ToString());

        // Listing the tool also proves this client's token carries the role, not only the audience.
        await using var client = await stack.ConnectAsync(body.GetProperty("access_token").GetString()!);
        var tools = await client.ListToolsAsync(cancellationToken: Token);
        Assert.Contains("query_database", tools.Select(tool => tool.Name));
    }

    [Fact]
    public async Task Sign_in_without_pkce_is_refused()
    {
        using var browser = new HttpClient(new LocalhostCookies());
        using var response = await browser.GetAsync(AuthorizeUrl(""), Token);

        Assert.Contains("error=invalid_request", response.Headers.Location?.Query);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string AuthorizeUrl(string extra) =>
        $"{Realm}/auth?response_type=code&client_id=claude-code&state=s&prompt=consent&scope=mcp%3Atools+offline_access" +
        $"&redirect_uri={Uri.EscapeDataString(Redirect)}&resource={Uri.EscapeDataString(Stack.Mcp)}{extra}";

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient browser, string html, Dictionary<string, string> form)
    {
        var action = FormAction().Match(html);
        Assert.True(action.Success, html);
        return browser.PostAsync(new Uri(new Uri(Realm), WebUtility.HtmlDecode(action.Groups[1].Value)), new FormUrlEncodedContent(form), Token);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex("<form[^>]*action=\"([^\"]+)\"")]
    private static partial Regex FormAction();

    // Keycloak's cookies are Secure. Browsers send those to http://localhost; CookieContainer does not.
    private sealed class LocalhostCookies() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        private readonly Dictionary<string, string> _cookies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var pair in values.Select(value => value.Split(';')[0].Split('=', 2)))
                    _cookies[pair[0]] = pair[1];
            return response;
        }
    }
}
