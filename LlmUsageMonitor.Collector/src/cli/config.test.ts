import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { afterEach, beforeEach, describe, expect, it } from "vite-plus/test";
import { DEFAULT_CONFIG, loadConfig, setConfigValue } from "./config";

let dataDir: string;

beforeEach(async () => {
	dataDir = await fs.promises.mkdtemp(path.join(os.tmpdir(), "llm-usage-config-"));
});

afterEach(async () => {
	await fs.promises.rm(dataDir, { recursive: true, force: true });
});

describe("config", () => {
	it("uses the built-in defaults without a config file", async () => {
		expect(await loadConfig(dataDir)).toEqual({ config: DEFAULT_CONFIG, overrides: {} });
	});

	it("overrides a value and resets it", async () => {
		await setConfigValue(dataDir, "machineName", " laptop ");
		expect((await loadConfig(dataDir)).config.machineName).toBe("laptop");

		await setConfigValue(dataDir, "machineName", undefined);
		expect(await loadConfig(dataDir)).toEqual({ config: DEFAULT_CONFIG, overrides: {} });
	});

	it.each(["monitor.local", "http://monitor.local", "http://localhost.monitor.local", "ftp://localhost"])("refuses to send the tokens to %s", async (url) => {
		await expect(setConfigValue(dataDir, "apiBaseUrl", url)).rejects.toThrow("apiBaseUrl must be an https URL");
		await expect(setConfigValue(dataDir, "issuer", url)).rejects.toThrow("issuer must be an https URL");
	});

	it.each(["https://monitor.local", "http://localhost:5000", "http://127.0.0.1:5000", "http://[::1]:5000"])("accepts %s", async (url) => {
		await setConfigValue(dataDir, "apiBaseUrl", url);
		expect((await loadConfig(dataDir)).config.apiBaseUrl).toBe(url);
	});

	it("ignores unknown keys of the file", async () => {
		await fs.promises.writeFile(path.join(dataDir, "config.json"), JSON.stringify({ issuer: "https://idp/realms/x", other: "x" }));

		expect((await loadConfig(dataDir)).overrides).toEqual({ issuer: "https://idp/realms/x" });
	});
});
