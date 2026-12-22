using System.Security.Cryptography;
using LlmUsageMonitor.Abstractions.Data;
using LlmUsageMonitor.Abstractions.Interfaces.Adapters;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Driver;
using Testcontainers.MongoDb;
using Xunit;

namespace LlmUsageMonitor.WebApi.Tests;

/// <summary>
///     Hosts the API on a real MongoDB, without Hangfire unless a derived factory enables it (jobs are recorded, never run) and
///     with a local signing key in place of Keycloak, so tests issue their own access tokens.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
	public const string Issuer = "https://auth.test/realms/llm-usage-monitor";
	public const string ClientId = "i-llm-usage-monitor";
	public const string AdminRole = "llm-usage-monitor:admin";

	public const string AssetPath = "/assets/index-test.js";
	public const string IndexMarker = "<!doctype html><html lang=\"fr\"><body>spa</body></html>";

	private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test" };

	private readonly MongoDbContainer _mongo = new MongoDbBuilder("mongo:8.0").Build();

	public RecordingScheduler Scheduler { get; } = new();

	public StubNotificationSender NotificationSender { get; } = new();

	public StubJobServerMonitor JobServer { get; } = new();

	/// <summary>The hosting environment: anything but Production exposes Swagger UI and the OpenAPI document.</summary>
	protected virtual string EnvironmentName => "Testing";

	/// <summary>Whether the real Hangfire storage and job server run; otherwise jobs are recorded by <see cref="Scheduler" />.</summary>
	protected virtual bool HangfireEnabled => false;

	/// <summary>Stands in for the published SPA: one index.html and one asset, as the front-end build produces them.</summary>
	private string WebRoot { get; } = Path.Combine(Path.GetTempPath(), $"llm-usage-monitor-webroot-{Guid.NewGuid():N}");

	public async ValueTask InitializeAsync()
	{
		Directory.CreateDirectory(Path.Combine(WebRoot, "assets"));
		await File.WriteAllTextAsync(Path.Combine(WebRoot, "index.html"), IndexMarker);
		await File.WriteAllTextAsync(Path.Combine(WebRoot, AssetPath.TrimStart('/')), "export const marker = 1;");
		await _mongo.StartAsync();
	}

	public override async ValueTask DisposeAsync()
	{
		await base.DisposeAsync();
		await _mongo.DisposeAsync();
		if (Directory.Exists(WebRoot))
		{
			Directory.Delete(WebRoot, true);
		}
	}

	protected override void ConfigureWebHost(IWebHostBuilder builder)
	{
		var connectionString = new MongoUrlBuilder(_mongo.GetConnectionString()) { DatabaseName = "llm-usage-monitor", AuthenticationSource = "admin" }.ToMongoUrl().Url;

		builder.UseEnvironment(EnvironmentName);
		builder.UseWebRoot(WebRoot);
		builder.UseSetting("ConnectionStrings:MongoDB", connectionString);
		builder.UseSetting("Hangfire:Enabled", HangfireEnabled ? "true" : "false");
		builder.UseSetting("Oidc:Authority", Issuer);
		builder.UseSetting("Oidc:ClientId", ClientId);
		builder.ConfigureTestServices(services =>
		{
			if (!HangfireEnabled)
			{
				services.RemoveAll<IJobScheduler>();
				services.AddSingleton<IJobScheduler>(Scheduler);
				services.RemoveAll<IJobServerMonitor>();
				services.AddSingleton<IJobServerMonitor>(JobServer);
			}

			services.RemoveAll<INotificationSender>();
			services.AddSingleton<INotificationSender>(NotificationSender);
			// UnprotectedProbeController: an endpoint without authorization data, guarded by the fallback policy only.
			services.AddControllers().AddApplicationPart(typeof(ApiFactory).Assembly);
			services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
			{
				// Set before the JwtBearer post-configuration, a static configuration keeps the handler from fetching Keycloak metadata.
				options.Configuration = new() { Issuer = Issuer };
				options.TokenValidationParameters.IssuerSigningKey = SigningKey;
			});
		});
	}

	/// <summary>
	///     Creates a client authenticated with an access token carrying the given client roles.
	/// </summary>
	public HttpClient CreateClientWithRoles(params string[] clientRoles)
	{
		return CreateClientWithToken(CreateToken(clientRoles));
	}

	public HttpClient CreateClientWithToken(string accessToken)
	{
		var client = CreateClient();
		client.DefaultRequestHeaders.Authorization = new("Bearer", accessToken);
		return client;
	}

	/// <summary>
	///     An access token as Keycloak issues it to the SPA client; <paramref name="configure" /> alters it for the negative cases.
	/// </summary>
	public static string CreateToken(string[] clientRoles, Action<SecurityTokenDescriptor>? configure = null)
	{
		var descriptor = new SecurityTokenDescriptor
		{
			Issuer = Issuer,
			Audience = ClientId,
			Expires = DateTime.UtcNow.AddMinutes(5),
			Claims = new Dictionary<string, object>
			{
				["sub"] = "test-user",
				["azp"] = ClientId,
				["resource_access"] = new Dictionary<string, object> { [ClientId] = new Dictionary<string, object> { ["roles"] = clientRoles } }
			},
			SigningCredentials = new(SigningKey, SecurityAlgorithms.RsaSha256)
		};
		configure?.Invoke(descriptor);
		return new JsonWebTokenHandler().CreateToken(descriptor);
	}
}

/// <summary>Stands in for ntfy: records the messages, or fails with the configured exception.</summary>
public sealed class StubNotificationSender : INotificationSender
{
	public Exception? Failure { get; set; }

	public Task Send(NotificationMessage message, string serverUrl, string topic, string? token, CancellationToken cancellationToken)
	{
		return Failure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
	}
}

/// <summary>Stands in for the Hangfire heartbeats; a live server by default.</summary>
public sealed class StubJobServerMonitor : IJobServerMonitor
{
	public Func<DateTimeOffset?> LastHeartbeat { get; set; } = () => DateTimeOffset.UtcNow;

	public Task<DateTimeOffset?> GetLastHeartbeat(CancellationToken cancellationToken)
	{
		return Task.FromResult(LastHeartbeat());
	}
}

public sealed class RecordingScheduler : IJobScheduler
{
	private int _nextId;

	public List<string> EnqueuedTriggers { get; } = [];

	public void SetPollInterval(Provider provider, int minutes)
	{
	}

	public void EnqueuePoll(Provider provider)
	{
	}

	public string SchedulePostResetCheck(Provider provider, DateTimeOffset runAt)
	{
		return $"job-{Interlocked.Increment(ref _nextId)}";
	}

	public string ScheduleTriggerRetry(Provider provider, DateTimeOffset runAt)
	{
		return $"job-{Interlocked.Increment(ref _nextId)}";
	}

	public string ScheduleKeepAlive(DateTimeOffset runAt)
	{
		return $"job-{Interlocked.Increment(ref _nextId)}";
	}

	public void EnqueueTrigger(string runId)
	{
		lock (EnqueuedTriggers)
		{
			EnqueuedTriggers.Add(runId);
		}
	}

	public void SchedulePriceRefresh()
	{
	}

	public void ScheduleJobPurge()
	{
	}

	public void EnqueuePriceRefresh()
	{
	}

	public void Delete(string jobId)
	{
	}
}

/// <summary>Hosts the API as on the LXC (Production environment).</summary>
public sealed class ProductionApiFactory : ApiFactory
{
	protected override string EnvironmentName => "Production";
}

/// <summary>An endpoint added without any authorization attribute, as a new controller would be.</summary>
[ApiController]
[Route("api/tests/unprotected")]
public sealed class UnprotectedProbeController : ControllerBase
{
	[HttpGet]
	public string Get()
	{
		return "reached";
	}
}
