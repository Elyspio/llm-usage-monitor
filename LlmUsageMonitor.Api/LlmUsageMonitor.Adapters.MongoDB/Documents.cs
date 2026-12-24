using LlmUsageMonitor.Abstractions.Data;
using LlmUsageMonitor.Abstractions.Exceptions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace LlmUsageMonitor.Adapters.MongoDB;

internal sealed class UsageSnapshotDocument
{
	public ObjectId Id { get; set; }
	public DateTime FetchedAt { get; set; }
	public SnapshotMeta Meta { get; set; } = null!;
	public double UsedPercent { get; set; }
	public DateTime? ResetsAt { get; set; }
	public int? WindowDurationMinutes { get; set; }
}

internal sealed class SnapshotMeta
{
	public Provider Provider { get; set; }
	public string WindowId { get; set; } = null!;
}

internal sealed class ResetDocument
{
	public ObjectId Id { get; set; }

	/// <summary>The transition the reset was seen on (provider, window, previous reading), unique; absent on older resets.</summary>
	[BsonIgnoreIfNull] public string? Key { get; set; }

	public Provider Provider { get; set; }
	public string WindowId { get; set; } = null!;
	public DateTime DetectedAt { get; set; }
	public double UsedPercentBefore { get; set; }
	public double UsedPercentAfter { get; set; }
	public DateTime? PreviousResetsAt { get; set; }

	public ResetEvent ToDomain()
	{
		return new(Id.ToString(), Provider, WindowId, DetectedAt.ToOffset(), UsedPercentBefore, UsedPercentAfter, PreviousResetsAt.ToOffset());
	}
}

internal sealed class TriggerRunDocument
{
	public ObjectId Id { get; set; }
	public Provider Provider { get; set; }
	public bool Manual { get; set; }

	[BsonIgnoreIfNull] public string? CycleKey { get; set; }

	public string Model { get; set; } = null!;

	/// <summary>Absent from the runs stored before the effort was configurable.</summary>
	[BsonIgnoreIfNull] public ReasoningEffort? Effort { get; set; }

	public TriggerStatus Status { get; set; }
	public DateTime StartedAt { get; set; }
	public DateTime? EndedAt { get; set; }
	public string? ErrorCode { get; set; }
	public string? Error { get; set; }

	/// <summary>Absent from the runs stored before retries existed: one attempt.</summary>
	public int Attempts { get; set; }

	public DateTime? NextRetryAt { get; set; }

	public TriggerRun ToDomain()
	{
		return new(Id.ToString(), Provider, Manual, CycleKey, Model, Status, StartedAt.ToOffset(), EndedAt.ToOffset(), ErrorCode, Error, Math.Max(1, Attempts), NextRetryAt.ToOffset())
		{
			Effort = Effort
		};
	}
}

internal sealed class ProviderStateDocument
{
	[BsonId] public Provider Provider { get; set; }

	public ReadingDocument? LastReading { get; set; }
	public ResetCreditBalanceDocument? ResetCredits { get; set; }
	[BsonIgnoreIfNull] public MonthlyQuotaDocument? Quota { get; set; }
	public JobDocument? PendingCreditCheck { get; set; }
	public bool CreditResetSuppressesTrigger { get; set; }
	public bool CreditResetRefreshPending { get; set; }
	public DateTime? CreditResetWindowResetsAt { get; set; }
	public DateTime? LastSuccessAt { get; set; }
	public FailureDocument? LastFailure { get; set; }
	public int ConsecutiveFailures { get; set; }
	public int ConsecutiveRateLimits { get; set; }
	public int BackoffLevel { get; set; }
	public DateTime? BackoffUntil { get; set; }
	public List<NotificationKind> ActiveAlerts { get; set; } = [];
	public string? CurrentCycleKey { get; set; }
	public JobDocument? PendingResetCheck { get; set; }
	public JobDocument? KeepAlive { get; set; }
	public DateTime? TokenExpiresAt { get; set; }
	public DateTime? RefreshTokenExpiresAt { get; set; }
	public DateTime? CredentialExpiryAlertedFor { get; set; }

	public static ProviderStateDocument FromDomain(ProviderState state)
	{
		return new()
		{
			Provider = state.Provider,
			ResetCredits = ResetCreditBalanceDocument.FromDomain(state.ResetCredits),
			Quota = MonthlyQuotaDocument.FromDomain(state.Quota),
			PendingCreditCheck = JobDocument.FromDomain(state.PendingCreditCheck),
			CreditResetSuppressesTrigger = state.CreditResetSuppressesTrigger,
			CreditResetRefreshPending = state.CreditResetRefreshPending,
			CreditResetWindowResetsAt = state.CreditResetWindowResetsAt.ToUtc(),
			LastReading = state.LastReading is { } reading ? ReadingDocument.FromDomain(reading) : null,
			LastSuccessAt = state.LastSuccessAt.ToUtc(),
			LastFailure = state.LastFailure is { } failure ? new FailureDocument { Code = failure.Code.ToStoredCode(), Message = failure.Message, At = failure.At.ToUtc() } : null,
			ConsecutiveFailures = state.ConsecutiveFailures,
			ConsecutiveRateLimits = state.ConsecutiveRateLimits,
			BackoffLevel = state.BackoffLevel,
			BackoffUntil = state.BackoffUntil.ToUtc(),
			ActiveAlerts = [.. state.ActiveAlerts],
			CurrentCycleKey = state.CurrentCycleKey,
			PendingResetCheck = JobDocument.FromDomain(state.PendingResetCheck),
			KeepAlive = JobDocument.FromDomain(state.KeepAlive),
			TokenExpiresAt = state.TokenExpiresAt.ToUtc(),
			RefreshTokenExpiresAt = state.RefreshTokenExpiresAt.ToUtc(),
			CredentialExpiryAlertedFor = state.CredentialExpiryAlertedFor.ToUtc()
		};
	}

	public ProviderState ToDomain()
	{
		return new(Provider)
		{
			ResetCredits = ResetCredits?.ToDomain(),
			Quota = Quota?.ToDomain(),
			PendingCreditCheck = PendingCreditCheck?.ToDomain(),
			CreditResetSuppressesTrigger = CreditResetSuppressesTrigger,
			CreditResetRefreshPending = CreditResetRefreshPending,
			CreditResetWindowResetsAt = CreditResetWindowResetsAt.ToOffset(),
			LastReading = LastReading?.ToDomain(),
			LastSuccessAt = LastSuccessAt.ToOffset(),
			LastFailure = LastFailure is { } failure ? new ProviderFailure(ProviderErrorCodeStorage.ParseStoredCode(failure.Code), failure.Message, failure.At.ToOffset()) : null,
			ConsecutiveFailures = ConsecutiveFailures,
			ConsecutiveRateLimits = ConsecutiveRateLimits,
			BackoffLevel = BackoffLevel,
			BackoffUntil = BackoffUntil.ToOffset(),
			ActiveAlerts = ActiveAlerts,
			CurrentCycleKey = CurrentCycleKey,
			PendingResetCheck = PendingResetCheck?.ToDomain(),
			KeepAlive = KeepAlive?.ToDomain(),
			TokenExpiresAt = TokenExpiresAt.ToOffset(),
			RefreshTokenExpiresAt = RefreshTokenExpiresAt.ToOffset(),
			CredentialExpiryAlertedFor = CredentialExpiryAlertedFor.ToOffset()
		};
	}
}

internal sealed class MonthlyQuotaDocument
{
	public string? Plan { get; set; }
	public double Entitlement { get; set; }
	public double Remaining { get; set; }
	public double OverageCount { get; set; }
	public bool OveragePermitted { get; set; }
	public bool Unlimited { get; set; }
	public DateTime? ResetsAt { get; set; }

	public static MonthlyQuotaDocument? FromDomain(MonthlyQuota? quota)
	{
		return quota is null
			? null
			: new()
			{
				Plan = quota.Plan,
				Entitlement = quota.Entitlement,
				Remaining = quota.Remaining,
				OverageCount = quota.OverageCount,
				OveragePermitted = quota.OveragePermitted,
				Unlimited = quota.Unlimited,
				ResetsAt = quota.ResetsAt.ToUtc()
			};
	}

	public MonthlyQuota ToDomain()
	{
		return new(Plan, Entitlement, Remaining, OverageCount, OveragePermitted, Unlimited, ResetsAt.ToOffset());
	}
}

internal sealed class ReadingDocument
{
	public DateTime FetchedAt { get; set; }
	public List<WindowDocument> Windows { get; set; } = [];

	public static ReadingDocument FromDomain(UsageReading reading)
	{
		return new()
		{
			FetchedAt = reading.FetchedAt.ToUtc(),
			Windows = reading.Windows.Select(window => new WindowDocument
			{
				WindowId = window.Id,
				UsedPercent = window.UsedPercent,
				ResetsAt = window.ResetsAt.ToUtc(),
				WindowDurationMinutes = window.WindowDurationMinutes
			}).ToList()
		};
	}

	public UsageReading ToDomain()
	{
		return new(
			FetchedAt.ToOffset(),
			Windows.Select(window => new UsageWindow(window.WindowId, window.UsedPercent, window.ResetsAt.ToOffset(), window.WindowDurationMinutes)).ToList());
	}
}

internal sealed class WindowDocument
{
	public static WindowDocument FromDomain(UsageWindow window) => new() { WindowId = window.Id, UsedPercent = window.UsedPercent, ResetsAt = window.ResetsAt.ToUtc(), WindowDurationMinutes = window.WindowDurationMinutes };
	public UsageWindow ToDomain() => new(WindowId, UsedPercent, ResetsAt.ToOffset(), WindowDurationMinutes);
	// Not "Id": the driver maps such a member to _id.
	public string WindowId { get; set; } = null!;
	public double UsedPercent { get; set; }
	public DateTime? ResetsAt { get; set; }
	public int? WindowDurationMinutes { get; set; }
}

internal sealed class FailureDocument
{
	public string Code { get; set; } = null!;
	public string Message { get; set; } = null!;
	public DateTime At { get; set; }
}

internal sealed class JobDocument
{
	public string JobId { get; set; } = null!;
	public DateTime RunAt { get; set; }

	public static JobDocument? FromDomain(ScheduledJob? job)
	{
		return job is null ? null : new JobDocument { JobId = job.JobId, RunAt = job.RunAt.ToUtc() };
	}

	public ScheduledJob ToDomain()
	{
		return new(JobId, RunAt.ToOffset());
	}
}

internal sealed class SettingsDocument
{
	public const string GlobalId = "global";

	public string Id { get; set; } = GlobalId;
	public int ClaudeIntervalMinutes { get; set; }
	public int CodexIntervalMinutes { get; set; }

	/// <summary>Absent from the settings saved before Copilot: the default applies.</summary>
	public int? CopilotIntervalMinutes { get; set; }

	public ProviderTriggerDocument ClaudeTrigger { get; set; } = null!;
	public ProviderTriggerDocument CodexTrigger { get; set; } = null!;
	public NotificationsDocument Notifications { get; set; } = null!;
	public ProviderResetCreditSettingsDocument? ClaudeResetCredits { get; set; }
	public ProviderResetCreditSettingsDocument? CodexResetCredits { get; set; }

	public static SettingsDocument FromDomain(AppSettings settings)
	{
		return new()
		{
			ClaudeIntervalMinutes = settings.Polling.ClaudeIntervalMinutes,
			CodexIntervalMinutes = settings.Polling.CodexIntervalMinutes,
			CopilotIntervalMinutes = settings.Polling.CopilotIntervalMinutes,
			ClaudeTrigger = ProviderTriggerDocument.FromDomain(settings.Triggers.Claude),
			CodexTrigger = ProviderTriggerDocument.FromDomain(settings.Triggers.Codex),
			Notifications = NotificationsDocument.FromDomain(settings.Notifications),
			ClaudeResetCredits = ProviderResetCreditSettingsDocument.FromDomain(settings.ResetCredits.Claude),
			CodexResetCredits = ProviderResetCreditSettingsDocument.FromDomain(settings.ResetCredits.Codex)
		};
	}

	public AppSettings ToDomain()
	{
		return new(
			new(ClaudeIntervalMinutes, CodexIntervalMinutes, CopilotIntervalMinutes ?? PollingSettings.DefaultCopilotIntervalMinutes),
			new(ClaudeTrigger.ToDomain(), CodexTrigger.ToDomain()),
			Notifications.ToDomain())
		{
			ResetCredits = new(ClaudeResetCredits?.ToDomain() ?? ResetCreditSettings.Default.Claude, CodexResetCredits?.ToDomain() ?? ResetCreditSettings.Default.Codex)
		};
	}
}

internal sealed class ProviderTriggerDocument
{
	public bool AutoEnabled { get; set; }
	public string Model { get; set; } = null!;

	/// <summary>Absent from the settings stored before the effort was configurable: no reasoning.</summary>
	public ReasoningEffort Effort { get; set; } = ReasoningEffort.None;

	public static ProviderTriggerDocument FromDomain(ProviderTriggerSettings settings)
	{
		return new() { AutoEnabled = settings.AutoEnabled, Model = settings.Model, Effort = settings.Effort };
	}

	public ProviderTriggerSettings ToDomain()
	{
		return new(AutoEnabled, Model, Effort);
	}
}

internal sealed class NotificationsDocument
{
	public string Url { get; set; } = null!;
	public string? Topic { get; set; }
	public string? ProtectedToken { get; set; }
	/// <summary>Flat event settings written before provider-specific notification settings existed.</summary>
	[BsonElement("events"), BsonIgnoreIfNull]
	public NotificationEvents? LegacyEvents { get; set; }
	[BsonIgnoreIfNull] public NotificationEventsByProvider? ProviderEvents { get; set; }
	public int ReadFailureThreshold { get; set; }
	public FailureDocument? LastSendFailure { get; set; }

	/// <summary>Absent from the settings saved before the early warning existed: the default applies.</summary>
	public int? CredentialExpiryAlertDays { get; set; }

	public static NotificationsDocument FromDomain(NotificationSettings settings)
	{
		return new()
		{
			Url = settings.Url,
			Topic = settings.Topic,
			ProtectedToken = settings.ProtectedToken,
			ProviderEvents = settings.Events,
			ReadFailureThreshold = settings.ReadFailureThreshold,
			LastSendFailure = FailureFromDomain(settings.LastSendFailure),
			CredentialExpiryAlertDays = settings.CredentialExpiryAlertDays
		};
	}

	public static FailureDocument? FailureFromDomain(NotificationSendFailure? failure)
	{
		return failure is null ? null : new FailureDocument { Code = "SEND_FAILED", Message = failure.Message, At = failure.At.ToUtc() };
	}

	public NotificationSettings ToDomain()
	{
		return new(
			Url,
			Topic,
			ProtectedToken,
			ProviderEvents ?? new(LegacyEvents ?? NotificationEvents.Default, LegacyEvents ?? NotificationEvents.Default),
			ReadFailureThreshold,
			LastSendFailure is { } failure ? new NotificationSendFailure(failure.At.ToOffset(), failure.Message) : null,
			CredentialExpiryAlertDays ?? NotificationSettings.DefaultCredentialExpiryAlertDays);
	}
}

internal sealed class TokenUsageDocument
{
	/// <summary>The bucket key, so an upload replaces the stored bucket without a lookup.</summary>
	public string Id { get; set; } = null!;

	public string MachineId { get; set; } = null!;
	public Provider Provider { get; set; }
	public string Model { get; set; } = null!;
	public DateTime Hour { get; set; }
	public TokenCountsDocument Tokens { get; set; } = null!;
	public double? CostUsd { get; set; }
	public double? CacheSavingsUsd { get; set; }

	/// <summary>Only for a cost billed by the provider.</summary>
	public TokenCostByTypeDocument? CostByType { get; set; }

	public static string Key(string machineId, Provider provider, string model, DateTimeOffset hour)
	{
		return $"{machineId}|{provider}|{model}|{hour.UtcDateTime:yyyy-MM-ddTHH}";
	}

	public static TokenUsageDocument FromDomain(TokenUsageBucket bucket)
	{
		return new()
		{
			Id = Key(bucket.MachineId, bucket.Provider, bucket.Model, bucket.Hour),
			MachineId = bucket.MachineId,
			Provider = bucket.Provider,
			Model = bucket.Model,
			Hour = bucket.Hour.ToUtc(),
			Tokens = TokenCountsDocument.FromDomain(bucket.Tokens),
			CostUsd = bucket.Cost?.Usd,
			CacheSavingsUsd = bucket.Cost?.CacheSavingsUsd,
			CostByType = bucket.Cost?.ByType is { } byType ? TokenCostByTypeDocument.FromDomain(byType) : null
		};
	}

	public TokenUsageBucket ToDomain()
	{
		return new(
			MachineId,
			Provider,
			Model,
			Hour.ToOffset(),
			Tokens.ToDomain(),
			CostUsd is { } usd ? new TokenCost(usd, CacheSavingsUsd ?? 0, CostByType?.ToDomain()) : null);
	}
}

internal sealed class TokenCostByTypeDocument
{
	public double Input { get; set; }
	public double CacheRead { get; set; }
	public double CacheWrite { get; set; }
	public double Output { get; set; }

	public static TokenCostByTypeDocument FromDomain(TokenCostByType cost)
	{
		return new() { Input = cost.Input, CacheRead = cost.CacheRead, CacheWrite = cost.CacheWrite, Output = cost.Output };
	}

	public TokenCostByType ToDomain()
	{
		return new(Input, CacheRead, CacheWrite, Output);
	}
}

internal sealed class TokenCountsDocument
{
	public long Input { get; set; }
	public long CacheRead { get; set; }
	public long CacheWrite { get; set; }
	public long Output { get; set; }

	public static TokenCountsDocument FromDomain(TokenCounts tokens)
	{
		return new() { Input = tokens.Input, CacheRead = tokens.CacheRead, CacheWrite = tokens.CacheWrite, Output = tokens.Output };
	}

	public TokenCounts ToDomain()
	{
		return new(Input, CacheRead, CacheWrite, Output);
	}
}

internal sealed class UsageMachineDocument
{
	public string Id { get; set; } = null!;
	public string Name { get; set; } = null!;
	public DateTime LastUploadAt { get; set; }
}

internal sealed class ModelPriceDocument
{
	/// <summary>The model name.</summary>
	public string Id { get; set; } = null!;

	public double InputPerToken { get; set; }
	public double OutputPerToken { get; set; }
	public double? CacheReadPerToken { get; set; }
	public double? CacheWritePerToken { get; set; }

	public static ModelPriceDocument FromDomain(ModelPrice price)
	{
		return new()
		{
			Id = price.Model,
			InputPerToken = price.InputPerToken,
			OutputPerToken = price.OutputPerToken,
			CacheReadPerToken = price.CacheReadPerToken,
			CacheWritePerToken = price.CacheWritePerToken
		};
	}

	public ModelPrice ToDomain()
	{
		return new(Id, InputPerToken, OutputPerToken, CacheReadPerToken, CacheWritePerToken);
	}
}

internal sealed class DataProtectionKeyDocument
{
	public ObjectId Id { get; set; }
	public string? FriendlyName { get; set; }
	public string Xml { get; set; } = null!;
}
