using Elyspio.Utils.Results.AspNetCore;
using Elyspio.Utils.Results;
using LlmUsageMonitor.Abstractions.Data;
using LlmUsageMonitor.Abstractions.Exceptions;
using LlmUsageMonitor.Abstractions.Interfaces.Services;
using LlmUsageMonitor.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LlmUsageMonitor.Controllers;

[ApiController]
[Route("api/token-usage")]
public sealed class TokenUsageController(ITokenUsageService tokenUsage) : ControllerBase
{
	/// <summary>
	///     Tokens and cost of the last 24 hours (<c>24h</c>, by hour), of the last 7, 30 or 90 days (<c>7d</c>, <c>30d</c>,
	///     <c>90d</c>) or since the first upload (<c>all</c>), by day of <paramref name="timeZone" />, for every workstation or one.
	/// </summary>
	[HttpGet(Name = "GetTokenUsage")]
	[Authorize(Policy = AdminPolicy.Name)]
	[ProducesResponseType<TokenUsageReport>(StatusCodes.Status200OK)]
	[ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
	public async Task<ActionResult<TokenUsageReport>> Get([FromQuery] string range, [FromQuery] string? machineId, [FromQuery] string? timeZone, CancellationToken cancellationToken)
	{
		TokenUsageRange? period = range switch
		{
			"24h" => TokenUsageRange.Last24Hours,
			"7d" => TokenUsageRange.Last7Days,
			"30d" => TokenUsageRange.Last30Days,
			"90d" => TokenUsageRange.Last90Days,
			"all" => TokenUsageRange.All,
			_ => null
		};
		if (period is not { } value) return new RequestInvalid("range", "Possible values: 24h, 7d, 30d, 90d, all.").ToActionResult();

		return (await tokenUsage.Get(value, machineId, timeZone, cancellationToken)).ToActionResult();
	}

	/// <summary>
	///     Stores the hourly totals of a workstation; each bucket replaces the stored one, so a repeated upload changes nothing.
	/// </summary>
	[HttpPost(Name = "UploadTokenUsage")]
	[Authorize(Policy = AdminPolicy.UploadName)]
	[ProducesResponseType<TokenUsageUploadResult>(StatusCodes.Status200OK)]
	[ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
	public async Task<ActionResult<TokenUsageUploadResult>> Upload(TokenUsageUpload upload, CancellationToken cancellationToken)
	{
		return (await tokenUsage.Upload(upload, cancellationToken)).ToActionResult();
	}
}
