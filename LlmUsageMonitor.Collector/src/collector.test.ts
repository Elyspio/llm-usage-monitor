import fs from "node:fs";
import http from "node:http";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { afterEach, beforeEach, describe, expect, it } from "vite-plus/test";
import { LlmUsageCollector } from "./collector";

type Upload = {
	machineId: string;
	machineName: string;
	buckets: { provider: string; model: string; hour: string; tokens: Record<string, number>; cost?: Record<string, number> }[];
};

let root: string;
let server: http.Server;
let baseUrl: string;
let uploads: { authorization?: string; body: Upload }[];
let responseStatus: number;

const now = Date.parse("2026-10-01T12:03:00.000Z");

const claudeLine = (id: string, timestamp: string) =>
	JSON.stringify({ type: "assistant", requestId: `req_${id}`, timestamp, message: { id, model: "claude-opus-5", usage: { input_tokens: 10, output_tokens: 5 } } });

/** A call of 1000 input tokens at $3 per million and 100 output tokens at $15: $0.0045. */
const copilotLine = (id: string, timestamp: string) =>
	JSON.stringify({
		type: "session.usage_record",
		timestamp,
		data: {
			usage: {
				model: "gemini-4-neon",
				inputTokens: 1000,
				outputTokens: 100,
				accounting: { usageId: id },
				copilotUsage: {
					tokenDetails: [
						{ tokenType: "input", tokenCount: 1000, batchSize: 1_000_000, costPerBatch: 3e11 },
						{ tokenType: "output", tokenCount: 100, batchSize: 1_000_000, costPerBatch: 15e11 },
					],
					totalNanoAiu: 45e7,
				},
			},
		},
	});

beforeEach(async () => {
	root = await fs.promises.mkdtemp(path.join(os.tmpdir(), "llm-usage-collector-"));
	await fs.promises.mkdir(path.join(root, "claude", "project-a"), { recursive: true });
	uploads = [];
	responseStatus = 204;
	server = http.createServer((request, response) => {
		let body = "";
		request.on("data", (chunk: Buffer) => (body += chunk.toString()));
		request.on("end", () => {
			uploads.push({ authorization: request.headers.authorization, body: JSON.parse(body) as Upload });
			response.writeHead(responseStatus).end(responseStatus === 204 ? undefined : "nope");
		});
	});
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
	baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}/`;
});

afterEach(async () => {
	await new Promise((resolve) => server.close(resolve));
	await fs.promises.rm(root, { recursive: true, force: true });
});

const collector = (holder = "cli") =>
	new LlmUsageCollector({
		holder,
		dataDir: path.join(root, "data"),
		sources: [
			{ kind: "claude", root: path.join(root, "claude") },
			{ kind: "copilot", root: path.join(root, "copilot") },
		],
		getAccessToken: async () => "token-1",
		getSettings: () => ({ apiBaseUrl: baseUrl, machineName: "workstation" }),
		now: () => now,
	});

const writeLog = (lines: string[]) => fs.promises.appendFile(path.join(root, "claude", "project-a", "session.jsonl"), lines.map((line) => `${line}\n`).join(""));

describe("collector", () => {
	it("uploads the hours and keeps the one started less than 5 minutes ago for later", async () => {
		await writeLog([claudeLine("m1", "2026-10-01T10:10:00.000Z"), claudeLine("m2", "2026-10-01T12:01:00.000Z")]);

		expect(await collector().sync()).toEqual({ outcome: "uploaded" });

		expect(uploads).toHaveLength(1);
		expect(uploads[0].authorization).toBe("Bearer token-1");
		expect(uploads[0].body.machineName).toBe("workstation");
		expect(uploads[0].body.buckets).toEqual([
			{ provider: "claude", model: "claude-opus-5", hour: "2026-10-01T10:00:00.000Z", tokens: { input: 10, cacheRead: 0, cacheWrite: 0, output: 5 } },
		]);
		expect(await collector().getStatus()).toMatchObject({ lastRunBy: "cli", lastError: null, trackedFiles: 1, pendingHours: 1, running: false });
	});

	it("shares the machine id and the state between the collectors of the workstation", async () => {
		await writeLog([claudeLine("m1", "2026-10-01T10:10:00.000Z")]);
		await collector("cli").sync();
		await writeLog([claudeLine("m3", "2026-10-01T10:40:00.000Z")]);

		await collector("elytools").sync();

		expect(uploads[1].body.machineId).toBe(uploads[0].body.machineId);
		// Absolute total of the hour, read from where the CLI stopped.
		expect(uploads[1].body.buckets[0].tokens).toEqual({ input: 20, cacheRead: 0, cacheWrite: 0, output: 10 });
	});

	describe("Copilot costs", () => {
		const session = () => path.join(root, "copilot", "session-1", "events.jsonl");
		const stateFile = () => path.join(root, "data", "state.json");
		const readState = async () => JSON.parse(await fs.promises.readFile(stateFile(), "utf-8"));
		const appendCall = async (id: string) => {
			await fs.promises.mkdir(path.dirname(session()), { recursive: true });
			await fs.promises.appendFile(session(), `${copilotLine(id, "2026-10-01T10:10:00.000Z")}\n`);
		};

		/** What a collector before 0.6 leaves after reading the calls: their counts, without their bills. */
		const readAsOldCollector = async (ids: string[]) => {
			const state = await readState();
			const key = "copilot|gemini-4-neon|2026-10-01T10:00:00.000Z";
			for (const id of ids) state.usage.seen[`copilot:${id}`] = [Date.parse("2026-10-01T10:00:00.000Z"), "copilot", "gemini-4-neon", 1000, 0, 0, 100];
			const calls = Object.keys(state.usage.seen).length;
			state.usage.buckets[key] = { input: 1000 * calls, cacheRead: 0, cacheWrite: 0, output: 100 * calls };
			state.files[session()] = { ...state.files[session()], offset: (await fs.promises.stat(session())).size };
			await fs.promises.writeFile(stateFile(), JSON.stringify(state));
		};

		it("uploads what GitHub billed, only with the hours that have a bill", async () => {
			await writeLog([claudeLine("m1", "2026-10-01T10:10:00.000Z")]);
			await appendCall("call_1");

			await collector().sync();

			const [claude, copilot] = uploads[0].body.buckets;
			expect(claude).not.toHaveProperty("cost");
			expect(copilot).toMatchObject({ provider: "copilot", model: "gemini-4-neon", tokens: { input: 1000, output: 100 } });
			expect(copilot.cost).toEqual({ input: 0.003, cacheRead: 0, cacheWrite: 0, output: 0.0015, cacheSavings: 0 });
		});

		it("reads the logs of an older collector again once, and sends their hours with the bill", async () => {
			await collector().sync();
			await appendCall("call_1");
			await readAsOldCollector(["call_1"]);
			uploads = [];

			await collector().sync();
			await collector().sync();

			expect(uploads[0].body.buckets).toHaveLength(1);
			expect(uploads[0].body.buckets[0].tokens).toEqual({ input: 1000, cacheRead: 0, cacheWrite: 0, output: 100 });
			expect(uploads[0].body.buckets[0].cost).toMatchObject({ input: 0.003, output: 0.0015 });
			expect(uploads[1].body.buckets).toEqual([]);
		});

		it("counts once an hour left pending by an older collector for longer than the retention", async () => {
			const old = (id: string) => copilotLine(id, "2026-07-01T10:10:00.000Z");
			await fs.promises.mkdir(path.dirname(session()), { recursive: true });
			await fs.promises.writeFile(session(), `${old("call_1")}\n`);
			const tokens = { input: 1000, cacheRead: 0, cacheWrite: 0, output: 100 };
			const [read, deleted] = ["copilot|gemini-4-neon|2026-07-01T10:00:00.000Z", "copilot|gemini-4-neon|2026-07-02T10:00:00.000Z"];
			await fs.promises.mkdir(path.dirname(stateFile()), { recursive: true });
			await fs.promises.writeFile(
				stateFile(),
				JSON.stringify({
					version: 1,
					files: { [session()]: { offset: (await fs.promises.stat(session())).size } },
					// The responses are pruned, the hours wait for their upload; the log of the second one is gone.
					usage: { buckets: { [read]: tokens, [deleted]: tokens }, dirty: { [read]: true, [deleted]: true }, seen: {} },
				})
			);

			await collector().sync();

			const [first, second] = uploads[0].body.buckets;
			expect(first).toMatchObject({ tokens, cost: { input: 0.003, output: 0.0015 } });
			expect(second.tokens).toEqual(tokens);
			expect(second).not.toHaveProperty("cost");
		});

		it("completes the bill of an hour that an older collector sharing the state went on reading", async () => {
			await appendCall("call_1");
			await collector().sync();
			await appendCall("call_2");
			await readAsOldCollector(["call_2"]);
			uploads = [];

			await collector().sync();

			expect(uploads[0].body.buckets[0].tokens).toMatchObject({ input: 2000, output: 200 });
			expect(uploads[0].body.buckets[0].cost).toMatchObject({ input: 0.006, output: 0.003 });
		});
	});

	it("skips the run while another collector holds the lock", async () => {
		const dataDir = path.join(root, "data");
		await fs.promises.mkdir(dataDir, { recursive: true });
		await fs.promises.writeFile(path.join(dataDir, "sync.lock"), JSON.stringify({ pid: process.pid, holder: "elytools", startedAt: new Date().toISOString() }));

		expect(await collector().sync()).toEqual({ outcome: "locked" });
		expect(uploads).toHaveLength(0);
	});

	it("keeps the hours pending and records the error when the monitor refuses the upload", async () => {
		await writeLog([claudeLine("m1", "2026-10-01T10:10:00.000Z")]);
		responseStatus = 403;

		const result = await collector().sync();

		expect(result.outcome).toBe("failed");
		expect(result.error).toContain("Upload refused (403)");
		const status = await collector().getStatus();
		expect(status.lastError).toContain("403");
		expect(status.pendingHours).toBe(1);
		expect(fs.existsSync(path.join(root, "data", "sync.lock"))).toBe(false);
	});
});
