using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Xml.Linq;
using LlmUsageMonitor.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;
using Xunit;

namespace LlmUsageMonitor.WebApi.Tests;

/// <summary>
///     The tokens of the collectors live on the workstations, valid until revoked: they upload the token usage and nothing else.
/// </summary>
public sealed class UploadOnlyClientTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
	private static CancellationToken Token => TestContext.Current.CancellationToken;

	[Theory]
	[InlineData("i-llm-usage-collector")]
	[InlineData("i-elytools")]
	public async Task A_collector_token_uploads_the_token_usage(string authorizedParty)
	{
		using var client = CreateClient(authorizedParty);

		var response = await client.PostAsJsonAsync("/api/token-usage", new { machineId = "machine", machineName = "Machine", buckets = Array.Empty<object>() }, Token);

		response.StatusCode.ShouldBe(HttpStatusCode.OK);
	}

	[Theory]
	[InlineData("GET", "/api/dashboard")]
	[InlineData("GET", "/api/history?range=24h")]
	[InlineData("GET", "/api/token-usage?range=24h")]
	[InlineData("GET", "/api/settings/notifications")]
	[InlineData("GET", "/api/tests/unprotected")]
	[InlineData("PUT", "/api/settings/polling")]
	[InlineData("PUT", "/api/settings/notifications")]
	[InlineData("POST", "/api/settings/notifications/test")]
	[InlineData("POST", "/api/providers/codex/trigger")]
	[InlineData("POST", "/api/providers/claude/reset-credits/consume")]
	public async Task A_collector_token_reaches_nothing_else(string method, string path)
	{
		using var client = CreateClient("i-llm-usage-collector");
		using var request = new HttpRequestMessage(new(method), path);
		if (method != "GET") request.Content = JsonContent.Create(new { });

		var response = await client.SendAsync(request, Token);

		response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
	}

	[Fact]
	public async Task A_collector_token_without_the_admin_role_uploads_nothing()
	{
		var token = ApiFactory.CreateToken([], descriptor => descriptor.Claims["azp"] = "i-llm-usage-collector");
		using var client = factory.CreateClientWithToken(token);

		var response = await client.PostAsJsonAsync("/api/token-usage", new { machineId = "machine", machineName = "Machine", buckets = Array.Empty<object>() }, Token);

		response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
	}

	private HttpClient CreateClient(string authorizedParty)
	{
		return factory.CreateClientWithToken(ApiFactory.CreateToken([ApiFactory.AdminRole], descriptor => descriptor.Claims["azp"] = authorizedParty));
	}
}

public sealed class SecurityHeadersTests(ProductionApiFactory factory) : IClassFixture<ProductionApiFactory>
{
	[Theory]
	[InlineData("/")]
	[InlineData(ApiFactory.AssetPath)]
	[InlineData("/conf.js")]
	[InlineData("/api/dashboard")]
	[InlineData("/hangfire")]
	public async Task In_production_every_response_is_protected_against_framing_sniffing_and_downgrade(string path)
	{
		using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new("https://monitor.test"), AllowAutoRedirect = false });

		var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

		Header(response, "Content-Security-Policy").ShouldContain("frame-ancestors 'none'");
		Header(response, "X-Frame-Options").ShouldBe("DENY");
		Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
		Header(response, "Referrer-Policy").ShouldBe("same-origin");
		Header(response, "Strict-Transport-Security").ShouldBe("max-age=31536000");
	}

	/// <summary>The probes of the host reach the application over http, without HAProxy.</summary>
	[Fact]
	public async Task Over_http_no_strict_transport_security_is_sent()
	{
		using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new("http://monitor.test") });

		var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

		Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
		Header(response, "Strict-Transport-Security").ShouldBeEmpty();
	}

	/// <summary>The exception handler clears the response, headers included, before it writes the problem.</summary>
	[Fact]
	public async Task In_production_an_unhandled_error_keeps_the_security_headers()
	{
		using var client = factory.CreateClientWithRoles(ApiFactory.AdminRole);

		var response = await client.GetAsync("/api/tests/failure", TestContext.Current.CancellationToken);

		response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
		Header(response, "Content-Security-Policy").ShouldContain("frame-ancestors 'none'");
		Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
	}

	private static string Header(HttpResponseMessage response, string name)
	{
		return response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : "";
	}
}

[Collection(HangfireCollection.Name)]
public sealed class HangfireCookieForgeryTests(HangfireDashboardApiFactory factory) : IClassFixture<HangfireDashboardApiFactory>
{
	/// <summary>
	///     The Data Protection keys are stored in clear in MongoDB: whoever reads the database, or a dump, must not be able to
	///     write itself an administrator cookie.
	/// </summary>
	[Fact]
	public async Task The_keys_stored_in_the_database_do_not_open_the_dashboard()
	{
		var token = TestContext.Current.CancellationToken;
		// The key ring is created on the first use.
		factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("warm-up").Protect("x");
		var keys = await factory.Services.GetRequiredService<IMongoDatabase>().GetCollection<BsonDocument>("dataProtectionKeys").Find(new BsonDocument()).ToListAsync(token);
		keys.ShouldNotBeEmpty();

		using var client = factory.CreateDashboardClient(null);
		client.DefaultRequestHeaders.Add("Cookie", $"{HangfireDashboardAuthentication.CookieName}={ForgeCookie(keys.Select(key => XElement.Parse(key["xml"].AsString)).ToList())}");
		var response = await client.GetAsync("/hangfire", token);

		response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
	}

	private static string ForgeCookie(IReadOnlyCollection<XElement> keys)
	{
		var services = new ServiceCollection();
		services.AddDataProtection().SetApplicationName("llm-usage-monitor").DisableAutomaticKeyGeneration();
		services.Configure<KeyManagementOptions>(options => options.XmlRepository = new StolenKeys(keys));
		using var provider = services.BuildServiceProvider();
		var protector = provider.GetRequiredService<IDataProtectionProvider>()
			.CreateProtector("Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware", HangfireDashboardAuthentication.CookieScheme, "v2");

		var resourceAccess = JsonSerializer.Serialize(new Dictionary<string, object> { [ApiFactory.ClientId] = new Dictionary<string, object> { ["roles"] = new[] { ApiFactory.AdminRole } } });
		var identity = new ClaimsIdentity([new("sub", "intruder"), new("resource_access", resourceAccess, "JSON")], HangfireDashboardAuthentication.CookieScheme);
		var now = DateTimeOffset.UtcNow;
		return new TicketDataFormat(protector).Protect(new(new(identity), new() { IssuedUtc = now, ExpiresUtc = now.AddHours(1) }, HangfireDashboardAuthentication.CookieScheme));
	}

	private sealed class StolenKeys(IReadOnlyCollection<XElement> keys) : IXmlRepository
	{
		public IReadOnlyCollection<XElement> GetAllElements()
		{
			return keys;
		}

		public void StoreElement(XElement element, string friendlyName)
		{
		}
	}
}
