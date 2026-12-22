using System.Security.Claims;
using System.Text.Json;
using LlmUsageMonitor.Abstractions.Configurations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;

namespace LlmUsageMonitor.Authorization;

/// <summary>
///     The policies of the API. The Keycloak client role <see cref="OidcConfig.AdminRole" /> is required everywhere, and only
///     the tokens of the application itself reach more than the upload of the token usage.
/// </summary>
public static class AdminPolicy
{
	public const string Name = "Admin";

	/// <summary>The upload of the token usage, open to the <see cref="OidcConfig.AuthorizedParties" />.</summary>
	public const string UploadName = "TokenUsageUpload";

	/// <summary>
	///     A bearer token of the application (<see cref="OidcConfig.ClientId" />) carrying the admin role; also the fallback policy
	///     of the endpoints without authorization data.
	/// </summary>
	public static AuthorizationPolicy Policy { get; } = new AuthorizationPolicyBuilder()
		.RequireAuthenticatedUser()
		.AddRequirements(new AdminRoleRequirement(), new ApplicationClientRequirement())
		.Build();

	/// <summary>
	///     A bearer token carrying the admin role, issued to any accepted client. The collectors keep an offline token on each
	///     workstation, valid until revoked: a stolen one must not reach the settings nor the triggers.
	/// </summary>
	private static AuthorizationPolicy UploadPolicy { get; } = new AuthorizationPolicyBuilder()
		.RequireAuthenticatedUser()
		.AddRequirements(new AdminRoleRequirement())
		.Build();

	public static AuthorizationBuilder AddAdminPolicy(this AuthorizationBuilder builder)
	{
		builder.Services.AddSingleton<IAuthorizationHandler, AdminRoleHandler>();
		builder.Services.AddSingleton<IAuthorizationHandler, ApplicationClientHandler>();
		return builder.AddPolicy(Name, Policy).AddPolicy(UploadName, UploadPolicy);
	}

	/// <summary>
	///     Reads the client roles from the Keycloak <c>resource_access</c> claim, a JSON object keyed by client identifier.
	///     Any other shape grants nothing: a malformed claim is a 403, never a 500.
	/// </summary>
	public static bool HasClientRole(ClaimsPrincipal user, string clientId, string role)
	{
		foreach (var claim in user.FindAll("resource_access"))
			try
			{
				using var document = JsonDocument.Parse(claim.Value);
				if (document.RootElement.ValueKind == JsonValueKind.Object
				    && document.RootElement.TryGetProperty(clientId, out var client)
				    && client.ValueKind == JsonValueKind.Object
				    && client.TryGetProperty("roles", out var roles)
				    && roles.ValueKind == JsonValueKind.Array
				    && roles.EnumerateArray().Any(candidate => candidate.ValueKind == JsonValueKind.String && candidate.GetString() == role))
				{
					return true;
				}
			}
			catch (JsonException)
			{
				// Not JSON: the other resource_access claims are still checked.
			}

		return false;
	}
}

public sealed class AdminRoleRequirement : IAuthorizationRequirement;

/// <summary>The access token was issued to the application itself, not to another accepted client.</summary>
public sealed class ApplicationClientRequirement : IAuthorizationRequirement;

public sealed class ApplicationClientHandler(IOptions<OidcConfig> oidc) : AuthorizationHandler<ApplicationClientRequirement>
{
	protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ApplicationClientRequirement requirement)
	{
		if (context.User.HasClaim(JwtRegisteredClaimNames.Azp, oidc.Value.ClientId))
		{
			context.Succeed(requirement);
		}

		return Task.CompletedTask;
	}
}

public sealed class AdminRoleHandler(IOptions<OidcConfig> oidc) : AuthorizationHandler<AdminRoleRequirement>
{
	protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminRoleRequirement requirement)
	{
		if (AdminPolicy.HasClientRole(context.User, oidc.Value.ClientId, oidc.Value.AdminRole))
		{
			context.Succeed(requirement);
		}

		return Task.CompletedTask;
	}
}