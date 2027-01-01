using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sudoku.Tests;

// Every assertion here corresponds to a finding from the security review.
// They boot the real pipeline in-process, so a header or cookie policy removed
// during a refactor fails `dotnet test` rather than reaching production - the
// smoke test only runs against something already built and started.
public class SecurityPostureTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public SecurityPostureTests(WebApplicationFactory<Program> factory) => _factory = factory;

    // Production is the configuration that actually faces the internet, so the
    // header and cookie assertions are made against it rather than Development.
    private WebApplicationFactory<Program> Production() =>
        _factory.WithWebHostBuilder(b => b.UseEnvironment("Production"));

    [Fact]
    public async Task Get_AnyResponse_ForbidsContentTypeSniffing()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/");

        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
    }

    [Fact]
    public async Task Get_AnyResponse_CarriesAReferrerAndPermissionsPolicy()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/");

        Assert.Contains("strict-origin", Header(response, "Referrer-Policy"));
        Assert.Contains("camera=()", Header(response, "Permissions-Policy"));
    }

    [Fact]
    public async Task Get_AnyResponse_IsProtectedAgainstFraming()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/");

        Assert.Contains(Header(response, "X-Frame-Options"), new[] { "SAMEORIGIN", "DENY" });
        Assert.Contains("frame-ancestors 'self'", Header(response, "Content-Security-Policy"));
    }

    // The review found a policy consisting only of frame-ancestors: clickjacking
    // was covered, script injection was not.
    [Fact]
    public async Task ContentSecurityPolicy_AnyResponse_RestrictsScriptsAndObjects()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/");
        var csp = Header(response, "Content-Security-Policy");

        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("script-src 'self'", csp);
        Assert.Contains("object-src 'none'", csp);
        Assert.Contains("base-uri 'self'", csp);
    }

    // Inline scripts are the payload of most XSS. Style needs 'unsafe-inline'
    // because the board colour pickers write style attributes, but script must
    // never acquire it by accident.
    [Fact]
    public async Task ContentSecurityPolicy_ScriptDirective_NeverAllowsInlineOrEval()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/");
        var csp = Header(response, "Content-Security-Policy");

        var scriptDirective = csp.Split(';')
            .Select(part => part.Trim())
            .Single(part => part.StartsWith("script-src", StringComparison.Ordinal));

        Assert.DoesNotContain("unsafe-inline", scriptDirective);
        Assert.DoesNotContain("unsafe-eval", scriptDirective);
    }

    // Regression guard: the framework appends its own frame-ancestors policy
    // while rendering. Setting ours too early produced two CSP headers, which
    // browsers intersect - correct by luck, confusing to audit.
    [Fact]
    public async Task ContentSecurityPolicy_AnyResponse_IsSentExactlyOnce()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/");

        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var values));
        Assert.Single(values!);
    }

    // The P1 finding. Behind a TLS-terminating proxy the request looks like
    // plain HTTP, so the SameAsRequest default silently drops Secure.
    [Fact]
    public void AntiforgeryCookie_ProductionEnvironment_IsSecureHttpOnlyAndStrict()
    {
        using var factory = Production();
        var options = factory.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;

        Assert.Equal(CookieSecurePolicy.Always, options.Cookie.SecurePolicy);
        Assert.True(options.Cookie.HttpOnly);
        Assert.Equal(SameSiteMode.Strict, options.Cookie.SameSite);
    }

    // ...but Always THROWS on a genuinely non-SSL request, so development over
    // plain http://localhost must not use it. Setting it unconditionally turned
    // every POST into a 500; this pins the distinction.
    [Fact]
    public void AntiforgeryCookie_DevelopmentEnvironment_UsesSameAsRequestSoPlainHttpWorks()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        var options = factory.Services.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;

        Assert.Equal(CookieSecurePolicy.SameAsRequest, options.Cookie.SecurePolicy);
    }

    // Without this the app cannot see the original scheme or client address
    // behind App Service, which is what dropped the Secure flag in the first
    // place and would make any IP-partitioned rate limiting meaningless.
    [Fact]
    public void ForwardedHeaders_ProductionEnvironment_ProcessesProtoAndFor()
    {
        using var factory = Production();
        var options = factory.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        Assert.True(options.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedProto));
        Assert.True(options.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedFor));
    }

    // ASPNETCORE_FORWARDEDHEADERS_ENABLED reaches configuration as
    // ForwardedHeaders_Enabled and adds the framework's own pass. With the
    // app's pass on top, the second one read the entry the caller wrote, and
    // varying it bought a fresh limit per request.
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("true")]
    [InlineData("TRUE")]
    public async Task RateLimit_CallerVariesTheForwardedForTheyWrote_StillRefusesPast240(string? hostSwitch)
    {
        using var factory = ProductionWithForwardedHeadersSwitch(hostSwitch);
        using var client = factory.CreateClient();

        var refused = await CountRefused(client, 260, i => $"9.9.{i / 250}.{i % 250 + 1}, 198.51.100.9");

        Assert.Equal(20, refused);
    }

    // HSTS is only sent when the app believes the request was HTTPS, which
    // makes it a view of the scheme from outside. The proxy's entry is the
    // rightmost; "http" before it is what a caller could have written.
    [Theory]
    [InlineData(null, "https", true)]
    [InlineData("false", "https", true)]
    [InlineData("true", "https", true)]
    [InlineData(null, "http, https", true)]
    [InlineData("true", "http, https", true)]
    [InlineData(null, "https, http", false)]
    [InlineData("true", "https, http", false)]
    public async Task ForwardedProto_AnyHostSwitch_TheProxysEntryDecidesTheScheme(string? hostSwitch, string proto, bool seenAsHttps)
    {
        using var factory = ProductionWithForwardedHeadersSwitch(hostSwitch);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/app.css");
        request.Headers.Host = "blazor-sudoku-net10.azurewebsites.net"; // HSTS skips localhost
        request.Headers.Add("X-Forwarded-For", "9.9.9.9, 198.51.100.9");
        request.Headers.Add("X-Forwarded-Proto", proto);

        using var response = await client.SendAsync(request);

        Assert.Equal(seenAsHttps, response.Headers.Contains("Strict-Transport-Security"));
    }

    [Fact]
    public async Task RateLimit_Ipv6CallerVariesAddressInsideOneSlash64_IsCountedAsOneClient()
    {
        using var factory = Production();
        using var client = factory.CreateClient();

        var sameNetwork = await CountRefused(client, 260, i => $"2001:db8:0:1::{i + 1:x}");
        var nextNetwork = await CountRefused(client, 1, _ => "2001:db8:0:2::1");

        Assert.Equal(20, sameNetwork);
        Assert.Equal(0, nextNetwork);
    }

    private WebApplicationFactory<Program> ProductionWithForwardedHeadersSwitch(string? value) =>
        _factory.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            if (value is not null) b.UseSetting("ForwardedHeaders_Enabled", value);
        });

    private static async Task<int> CountRefused(HttpClient client, int requests, Func<int, string> forwardedFor)
    {
        var refused = 0;
        for (var i = 0; i < requests; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/app.css");
            request.Headers.Add("X-Forwarded-For", forwardedFor(i));
            using var response = await client.SendAsync(request);
            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests) refused++;
        }
        return refused;
    }

    [Fact]
    public async Task Get_UnknownHostHeader_IsRejected()
    {
        using var client = Production().CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = "evil.example.com";
        var response = await client.SendAsync(request);

        Assert.NotEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Get_ConfiguredHost_IsStillServed()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    // A 404 must not hand an attacker framework versions or stack frames.
    [Fact]
    public async Task Get_UnknownPath_ReturnsNotFoundWithoutLeakingDiagnostics()
    {
        using var client = Production().CreateClient();

        var response = await client.GetAsync("/no-such-page");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Stack trace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Microsoft.AspNetCore", body, StringComparison.Ordinal);
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : string.Empty;
}
