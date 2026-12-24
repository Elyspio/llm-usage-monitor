import type { LlmBilledCost, LlmProvider, LlmTokenCounts } from "./types";

/**
 * Pure parsing of the Claude Code, Codex and Copilot CLI session logs into hourly buckets.
 * The state is plain JSON: it is persisted between runs so each file is read only once, from where the previous run stopped.
 */

const HOUR_MS = 3_600_000;
/** GitHub bills in nano AI credits; an AI credit is worth $0.01. */
const NANO_CREDITS_PER_USD = 100 * 1e9;

/** The same amounts as {@link LlmBilledCost}, in whole nano AI credits: adding then removing a response leaves no rounding error. */
type BilledCredits = LlmBilledCost;

/** The credits of a bucket, and how many of its tokens they pay for: see {@link billedCost}. */
type BucketCredits = BilledCredits & { tokens: number };

/** A counted response: kept to ignore its repetitions, in the same file or in a copied session. */
type SeenEntry = [
	hour: number,
	provider: LlmProvider,
	model: string,
	input: number,
	cacheRead: number,
	cacheWrite: number,
	output: number,
	/** Absent when the log has no billing, or when a collector before 0.6 read it. */
	credits?: BilledCredits,
];

/** What a Codex file remembers between two reads. */
export type CodexFileState = {
	/** Model of the last turn_context line. */
	model: string;
	/** The file has token_usage_record lines: its token_count lines repeat them and are ignored. */
	hasRecords: boolean;
	/** total_tokens of the last token_count line, to skip its repetitions in the files without records. */
	lastTotal: number;
};

export type UsageState = {
	/** Absolute totals by bucket key (see {@link bucketKey}). */
	buckets: Record<string, LlmTokenCounts>;
	/** Buckets changed since the last successful upload. */
	dirty: Record<string, true>;
	seen: Record<string, SeenEntry>;
	/**
	 * Billed credits by bucket key. Apart from the buckets, which a collector before 0.6 sharing this state rewrites with
	 * their token counts only. Absent from the state of such a collector: the Copilot logs are then read again.
	 */
	credits?: Record<string, BucketCredits>;
};

export const emptyState = (): UsageState => ({ buckets: {}, dirty: {}, seen: {}, credits: {} });

export const emptyCodexFileState = (): CodexFileState => ({ model: "unknown", hasRecords: false, lastTotal: -1 });

/** `provider|model|2026-09-25T14:00:00.000Z` */
export const bucketKey = (provider: LlmProvider, model: string, hour: number) => `${provider}|${model}|${new Date(hour).toISOString()}`;

export function parseBucketKey(key: string): { provider: LlmProvider; model: string; hour: string } {
	const last = key.lastIndexOf("|");
	const first = key.indexOf("|");
	return { provider: key.slice(0, first) as LlmProvider, model: key.slice(first + 1, last), hour: key.slice(last + 1) };
}

const truncateToHour = (time: number) => time - (((time % HOUR_MS) + HOUR_MS) % HOUR_MS);

const toNumber = (value: unknown) => (typeof value === "number" && Number.isFinite(value) && value > 0 ? Math.round(value) : 0);

const totalTokens = (counts: LlmTokenCounts) => counts.input + counts.cacheRead + counts.cacheWrite + counts.output;

const sameCredits = (left?: BilledCredits, right?: BilledCredits) =>
	left === right ||
	(left !== undefined &&
		right !== undefined &&
		left.input === right.input &&
		left.cacheRead === right.cacheRead &&
		left.cacheWrite === right.cacheWrite &&
		left.output === right.output &&
		left.cacheSavings === right.cacheSavings);

/**
 * Adds the counts of a response to its bucket. A response already seen replaces its previous counts, so a line written
 * twice (streaming, resumed or forked session) is counted once.
 */
function record(state: UsageState, id: string, provider: LlmProvider, model: string, timestamp: unknown, counts: LlmTokenCounts, credits?: BilledCredits): void {
	const time = typeof timestamp === "string" ? Date.parse(timestamp) : Number.NaN;
	if (!Number.isFinite(time)) return;
	if (totalTokens(counts) === 0) return;

	const previous = state.seen[id];
	if (previous) {
		const [, , , input, cacheRead, cacheWrite, output, previousCredits] = previous;
		const sameCounts = input === counts.input && cacheRead === counts.cacheRead && cacheWrite === counts.cacheWrite && output === counts.output;
		if (sameCounts && sameCredits(previousCredits, credits)) return;
		forget(state, id);
	}

	const hour = previous?.[0] ?? truncateToHour(time);
	const entry: SeenEntry = [hour, provider, model, counts.input, counts.cacheRead, counts.cacheWrite, counts.output];
	if (credits) entry.push(credits);
	state.seen[id] = entry;
	apply(state, bucketKey(provider, model, hour), counts, credits, 1);
}

/** Takes a response back out of its bucket. */
function forget(state: UsageState, id: string): void {
	const previous = state.seen[id];
	if (!previous) return;
	const [hour, provider, model, input, cacheRead, cacheWrite, output, credits] = previous;
	delete state.seen[id];
	apply(state, bucketKey(provider, model, hour), { input, cacheRead, cacheWrite, output }, credits, -1);
}

function apply(state: UsageState, key: string, counts: LlmTokenCounts, credits: BilledCredits | undefined, sign: 1 | -1): void {
	const bucket = state.buckets[key] ?? { input: 0, cacheRead: 0, cacheWrite: 0, output: 0 };
	state.buckets[key] = {
		input: Math.max(0, bucket.input + sign * counts.input),
		cacheRead: Math.max(0, bucket.cacheRead + sign * counts.cacheRead),
		cacheWrite: Math.max(0, bucket.cacheWrite + sign * counts.cacheWrite),
		output: Math.max(0, bucket.output + sign * counts.output),
	};
	state.dirty[key] = true;

	if (!credits) return;
	state.credits ??= {};
	const billed = state.credits[key] ?? { input: 0, cacheRead: 0, cacheWrite: 0, output: 0, cacheSavings: 0, tokens: 0 };
	state.credits[key] = {
		input: Math.max(0, billed.input + sign * credits.input),
		cacheRead: Math.max(0, billed.cacheRead + sign * credits.cacheRead),
		cacheWrite: Math.max(0, billed.cacheWrite + sign * credits.cacheWrite),
		output: Math.max(0, billed.output + sign * credits.output),
		cacheSavings: Math.max(0, billed.cacheSavings + sign * credits.cacheSavings),
		tokens: Math.max(0, billed.tokens + sign * totalTokens(counts)),
	};
}

/**
 * What the provider billed for a bucket, in US dollars. `undefined` unless the bill covers every token of the hour: a
 * partial one would pass for the whole cost.
 */
export function billedCost(state: UsageState, key: string): LlmBilledCost | undefined {
	const credits = state.credits?.[key];
	const bucket = state.buckets[key];
	if (!credits || !bucket || credits.tokens !== totalTokens(bucket)) return undefined;
	return {
		input: credits.input / NANO_CREDITS_PER_USD,
		cacheRead: credits.cacheRead / NANO_CREDITS_PER_USD,
		cacheWrite: credits.cacheWrite / NANO_CREDITS_PER_USD,
		output: credits.output / NANO_CREDITS_PER_USD,
		cacheSavings: credits.cacheSavings / NANO_CREDITS_PER_USD,
	};
}

function parse(line: string): any {
	try {
		return JSON.parse(line);
	} catch {
		// A line being written or a corrupted one: the next read starts after the last complete line anyway.
		return null;
	}
}

/**
 * A Claude Code line: an assistant message with its usage. Repeated once per content block, with the same message id
 * and request id.
 */
export function readClaudeLine(state: UsageState, line: string): void {
	if (!line.includes('"usage"') || !line.includes('"assistant"')) return;
	const entry = parse(line);
	const message = entry?.message;
	const usage = message?.usage;
	if (entry?.type !== "assistant" || !usage || typeof message.model !== "string") return;

	const id = `claude:${message.id ?? entry.uuid}:${entry.requestId ?? ""}`;
	record(state, id, "claude", message.model, entry.timestamp, {
		input: toNumber(usage.input_tokens),
		cacheRead: toNumber(usage.cache_read_input_tokens),
		cacheWrite: toNumber(usage.cache_creation_input_tokens),
		output: toNumber(usage.output_tokens),
	});
}

type CodexUsage = { input_tokens?: number; cached_input_tokens?: number; cache_write_input_tokens?: number; output_tokens?: number; total_tokens?: number };

/** Codex counts the cached input inside input_tokens, and the reasoning inside output_tokens. */
function codexCounts(usage: CodexUsage): LlmTokenCounts {
	const cacheRead = toNumber(usage.cached_input_tokens);
	const cacheWrite = toNumber(usage.cache_write_input_tokens);
	return {
		input: Math.max(0, toNumber(usage.input_tokens) - cacheRead - cacheWrite),
		cacheRead,
		cacheWrite,
		output: toNumber(usage.output_tokens),
	};
}

/**
 * A Codex line. Recent sessions write one token_usage_record per response, before its token_count; older ones only
 * write token_count events, whose last_token_usage is the usage of the response.
 */
export function readCodexLine(state: UsageState, file: CodexFileState, fileId: string, line: string): void {
	if (!line.includes('"turn_context"') && !line.includes('"token_usage_record"') && !line.includes('"token_count"')) return;
	const entry = parse(line);
	const payload = entry?.payload;
	if (!payload) return;

	if (entry.type === "turn_context") {
		if (typeof payload.model === "string" && payload.model) file.model = payload.model;
		return;
	}

	if (entry.type === "token_usage_record") {
		file.hasRecords = true;
		if (!payload.usage) return;
		record(state, `codex:${payload.response_id ?? `${fileId}:${entry.timestamp}`}`, "codex", file.model, entry.timestamp, codexCounts(payload.usage));
		return;
	}

	if (entry.type === "event_msg" && payload.type === "token_count" && !file.hasRecords) {
		const info = payload.info;
		const total = toNumber(info?.total_token_usage?.total_tokens);
		if (!info?.last_token_usage || total === file.lastTotal) return;
		file.lastTotal = total;
		record(state, `codex:${fileId}:${total}`, "codex", file.model, entry.timestamp, codexCounts(info.last_token_usage));
	}
}

const isAmount = (value: unknown): value is number => typeof value === "number" && Number.isFinite(value) && value >= 0;

/**
 * What GitHub billed for a call: the price of each token type, discounts and long context included, and the total. No
 * model or price is known here, so a new model needs no update. `undefined` when the line has no usable bill.
 */
function copilotCredits(bill: any): BilledCredits | undefined {
	if (!isAmount(bill?.totalNanoAiu) || !Array.isArray(bill.tokenDetails)) return undefined;

	const read = (type: string) => {
		const billed = { rate: 0, count: 0, credits: 0 };
		for (const detail of bill.tokenDetails) {
			const rate = detail?.costPerBatch / detail?.batchSize;
			if (detail?.tokenType !== type || !isAmount(rate) || !isAmount(detail.tokenCount)) continue;
			billed.rate = rate;
			billed.count += detail.tokenCount;
			billed.credits += rate * detail.tokenCount;
		}
		return billed;
	};
	const input = read("input");
	const cacheRead = read("cache_read");
	const cacheWrite = read("cache_write");
	const output = read("output");

	const known = input.credits + cacheRead.credits + cacheWrite.credits + output.credits;
	if (known === 0 && bill.totalNanoAiu > 0) return undefined;
	// The total is what GitHub bills: a token type unknown here is spread over the others instead of being lost.
	const scale = known > 0 ? bill.totalNanoAiu / known : 0;

	return {
		input: Math.round(input.credits * scale),
		cacheRead: Math.round(cacheRead.credits * scale),
		cacheWrite: Math.round(cacheWrite.credits * scale),
		output: Math.round(output.credits * scale),
		cacheSavings: Math.round(Math.max(0, input.rate * cacheRead.count - cacheRead.credits)),
	};
}

/**
 * A call to the user's own model (BYOK, local model), which never touches the Copilot quota. Some CLI versions leave
 * isByok out: such a call has no Copilot provider and no credits.
 */
const isOwnModel = (usage: any) => usage.isByok === true || (usage.provider?.kind !== "copilot" && usage.aiCreditsStatus === "unavailable");

/**
 * A Copilot CLI line (`session-state/<session>/events.jsonl`): one session.usage_record per model call, with what GitHub
 * billed. Its inputTokens include the cached input. The calls to the user's own models are left out.
 */
export function readCopilotLine(state: UsageState, fileId: string, line: string): void {
	if (!line.includes('"session.usage_record"')) return;
	const entry = parse(line);
	const usage = entry?.data?.usage;
	if (entry?.type !== "session.usage_record" || !usage || typeof usage.model !== "string" || !usage.model) return;

	const id = `copilot:${usage.accounting?.usageId ?? usage.apiCallId ?? `${fileId}:${entry.id ?? entry.timestamp}`}`;
	if (isOwnModel(usage)) {
		// Counted by a collector before 0.6 when the line has no isByok.
		forget(state, id);
		return;
	}

	const cacheRead = toNumber(usage.cacheReadTokens);
	const cacheWrite = toNumber(usage.cacheWriteTokens);
	const counts = {
		input: Math.max(0, toNumber(usage.inputTokens) - cacheRead - cacheWrite),
		cacheRead,
		cacheWrite,
		output: toNumber(usage.outputTokens),
	};
	record(state, id, "copilot", usage.model, entry.timestamp, counts, copilotCredits(usage.copilotUsage));
}

/**
 * Takes out the Copilot hours whose responses are forgotten: pending for longer than the retention, they would be counted
 * twice when their logs are read again.
 */
export function takeForgottenCopilotHours(state: UsageState): Record<string, LlmTokenCounts> {
	const known = new Set(Object.values(state.seen).map(([hour, provider, model]) => bucketKey(provider, model, hour)));
	const forgotten: Record<string, LlmTokenCounts> = {};
	for (const [key, bucket] of Object.entries(state.buckets)) {
		if (parseBucketKey(key).provider !== "copilot" || known.has(key)) continue;
		forgotten[key] = bucket;
		delete state.buckets[key];
	}
	return forgotten;
}

/** Forgets the responses older than the retention: their session files are gone, so they cannot come back. */
export function prune(state: UsageState, now: number, retentionDays: number): void {
	const limit = now - retentionDays * 24 * HOUR_MS;
	for (const [id, entry] of Object.entries(state.seen)) {
		if (entry[0] < limit) delete state.seen[id];
	}
	for (const key of Object.keys(state.buckets)) {
		if (Date.parse(parseBucketKey(key).hour) < limit && !state.dirty[key]) delete state.buckets[key];
	}
	for (const key of Object.keys(state.credits ?? {})) {
		if (!state.buckets[key]) delete state.credits![key];
	}
}

/**
 * Splits a chunk of a file into complete lines. The bytes after the last line break are left for the next read: the
 * CLI may still be writing that line.
 */
export function splitLines(chunk: Buffer): { lines: string[]; consumed: number } {
	const end = chunk.lastIndexOf(0x0a);
	if (end < 0) return { lines: [], consumed: 0 };
	return { lines: chunk.subarray(0, end).toString("utf8").split("\n"), consumed: end + 1 };
}
