import { createHash } from "node:crypto";
import type { Bundle } from "sigstore";

const WORKFLOW = "https://github.com/Elyspio/llm-usage-monitor/.github/workflows/release.yml";
const ISSUER = "https://token.actions.githubusercontent.com";
const PAYLOAD_TYPE = "application/vnd.in-toto+json";

type Statement = { subject?: { name?: string; digest?: { sha256?: string } }[] };

/** Fails unless <bundle> is signed, through Sigstore, by a GitHub workflow whose identity matches <identity> (a pattern). */
export type VerifySignature = (bundle: Bundle, identity: string, issuer: string) => Promise<void>;

/**
 * Checks that <content> is the asset <name> built by the release workflow of this repository for <tag>. The checksums only
 * tell that the download is intact: whoever can replace the assets of a release replaces them too, but cannot sign as the workflow.
 */
export async function verifyProvenance(content: Uint8Array, name: string, tag: string, attestation: string, verifySignature: VerifySignature = verifyWithSigstore): Promise<void> {
	let bundle: Bundle;
	try {
		bundle = JSON.parse(attestation) as Bundle;
	} catch {
		throw new Error(`The attestation of ${tag} is not readable`);
	}
	try {
		await verifySignature(bundle, identityPattern(tag), ISSUER);
	} catch (error) {
		throw new Error(`The attestation of ${tag} is not valid: ${(error as Error).message}`, { cause: error });
	}

	const digest = createHash("sha256").update(content).digest("hex");
	const subjects = readStatement(bundle)?.subject ?? [];
	if (!subjects.some((subject) => subject.name === name && subject.digest?.sha256 === digest)) throw new Error(`The attestation of ${tag} does not cover this ${name}`);
}

/** The identity GitHub gives to the workflow run of <tag>. Sigstore takes a pattern: escaped and anchored, it matches this one only. */
export function identityPattern(tag: string): string {
	return `^${RegExp.escape(`${WORKFLOW}@refs/tags/${tag}`)}$`;
}

function readStatement(bundle: Bundle): Statement | undefined {
	const envelope = bundle.dsseEnvelope;
	if (envelope?.payloadType !== PAYLOAD_TYPE) return undefined;
	return JSON.parse(Buffer.from(envelope.payload, "base64").toString("utf8")) as Statement;
}

async function verifyWithSigstore(bundle: Bundle, identity: string, issuer: string): Promise<void> {
	// Loaded here: `sync`, run every 5 minutes, does not need it.
	const { verify } = await import("sigstore");
	await verify(bundle, { certificateIdentityURI: identity, certificateIssuer: issuer });
}
