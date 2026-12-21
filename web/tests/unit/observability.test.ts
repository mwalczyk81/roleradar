import { describe, it, expect } from "vitest";
import {
  REDACTED,
  formatRecord,
  isSensitiveKey,
  resolveLogFormat,
  scrub,
  scrubProps,
} from "../../app/lib/observability";

// Feature 013 US1: the web half of the shared log contract (specs/013-operability/contracts/log-records.md).
// The rules mirror RoleRadar.Observability's LogScrubber, one case per rule (SC-003).

const JWT = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIwMTkyIn0.c2lnbmF0dXJlLWZpY3Rpb25hbA"; // gitleaks:allow (fictional redaction test vector, not a credential)
const FIXED = new Date(Date.UTC(2026, 10, 9, 14, 3, 22, 418));

describe("formatRecord", () => {
  it("writes one JSON object with the contract fields", () => {
    const line = formatRecord(
      { level: "info", msg: "Request done", event: "RequestCompleted", traceId: "0af7651916cd43dd8448eb211c80319c", props: { method: "GET", status: 200 }, ts: FIXED },
      "json"
    );

    expect(line).not.toContain("\n");
    const record = JSON.parse(line);
    expect(record).toEqual({
      ts: "2026-11-09T14:03:22.418Z",
      level: "info",
      service: "web",
      msg: "Request done",
      event: "RequestCompleted",
      traceId: "0af7651916cd43dd8448eb211c80319c",
      props: { method: "GET", status: 200 },
    });
  });

  it("writes the trace id under the field traceId and never as correlationId", () => {
    const record = JSON.parse(formatRecord({ level: "info", msg: "x", traceId: "0af7651916cd43dd8448eb211c80319c", ts: FIXED }, "json"));

    expect(record.traceId).toBe("0af7651916cd43dd8448eb211c80319c");
    expect("correlationId" in record).toBe(false);
  });

  it("omits optional fields that are absent", () => {
    const record = JSON.parse(formatRecord({ level: "warn", msg: "plain", ts: FIXED }, "json"));

    expect(Object.keys(record).sort()).toEqual(["level", "msg", "service", "ts"]);
  });

  it("writes the error object, scrubbed", () => {
    const error = new Error(`refused Bearer ${JWT}`);
    const record = JSON.parse(formatRecord({ level: "error", msg: "failed", error, ts: FIXED }, "json"));

    expect(record.error.type).toBe("Error");
    expect(record.error.message).not.toContain(JWT);
    expect(typeof record.error.stack).toBe("string");
    expect(record.error.stack).not.toContain(JWT);
  });

  it("writes a non-Error thrown value as a string error", () => {
    const record = JSON.parse(formatRecord({ level: "error", msg: "failed", error: "plain failure", ts: FIXED }, "json"));

    expect(record.error).toEqual({ type: "string", message: "plain failure" });
  });

  it("writes one readable text line", () => {
    const line = formatRecord(
      { level: "warn", msg: "Posting moved", traceId: "0af7651916cd43dd8448eb211c80319c", props: { postingId: "p-1" }, ts: FIXED },
      "text"
    );

    expect(line).toBe("2026-11-09T14:03:22.418Z warn web [0af7651916cd43dd8448eb211c80319c] Posting moved postingId=p-1");
  });

  it("uses a dash in text mode when there is no trace id", () => {
    expect(formatRecord({ level: "info", msg: "started", ts: FIXED }, "text")).toBe("2026-11-09T14:03:22.418Z info web [-] started");
  });

  it("keeps embedded newlines on one line in both modes", () => {
    for (const format of ["json", "text"] as const) {
      const line = formatRecord({ level: "error", msg: "first\r\nsecond", props: { value: "a\nb" }, error: new Error("x\ny"), ts: FIXED }, format);
      expect(line).not.toMatch(/[\r\n]/);
    }
  });

  it("scrubs the message and every property", () => {
    const line = formatRecord(
      {
        level: "warn",
        msg: `header Bearer SENTINEL-TOKEN-7f3a at /auth/callback?code=SENTINEL-CODE&state=SENTINEL-STATE`,
        props: { accessToken: "SENTINEL-ACCESS", note: JWT },
        ts: FIXED,
      },
      "json"
    );

    for (const secret of ["SENTINEL-TOKEN-7f3a", "SENTINEL-CODE", "SENTINEL-STATE", "SENTINEL-ACCESS", JWT]) {
      expect(line).not.toContain(secret);
    }
  });
});

describe("scrub, one case per rule", () => {
  it("redacts Bearer credentials", () => {
    expect(scrub("Authorization: Bearer abc.def-ghi_123")).not.toContain("abc.def-ghi_123");
    expect(scrub("bearer SENTINEL-TOKEN-7f3a")).toContain(REDACTED);
  });

  it("redacts Basic credentials", () => {
    expect(scrub("Authorization: Basic cnItdXNlcjpTRU5USU5FTA==")).not.toContain("cnItdXNlcjpTRU5USU5FTA==");
  });

  it("redacts bare JWT shapes", () => {
    const output = scrub(`token issued ${JWT} for client`);
    expect(output).not.toContain(JWT);
    expect(output.startsWith("token issued ")).toBe(true);
    expect(output.endsWith(" for client")).toBe(true);
  });

  it("redacts mongodb user info", () => {
    for (const input of [
      "mongodb://rr-fictional-user:SENTINEL-PW-7f3a@mongo.test:27017/?replicaSet=rs0",
      "mongodb+srv://rr-fictional-user:SENTINEL-PW-7f3a@cluster0.example.test/roleradar",
    ]) {
      const output = scrub(input);
      expect(output).not.toContain("SENTINEL-PW-7f3a");
      expect(output).not.toContain("rr-fictional-user");
    }
  });

  it("strips query strings from URL-shaped values", () => {
    expect(scrub("GET https://identity.test/auth/callback?code=abc&state=xyz done")).toBe("GET https://identity.test/auth/callback done");
    expect(scrub("/auth/callback?code=abc&state=xyz")).toBe("/auth/callback");
  });

  it("redacts sensitive key=value pairs in free text", () => {
    for (const [input, secret] of [
      ["invalid_grant refresh_token=SENTINEL-REFRESH-7f3a rejected", "SENTINEL-REFRESH-7f3a"],
      ["client_secret=SENTINEL-CS-7f3a&grant_type=x", "SENTINEL-CS-7f3a"],
      ["login failed password=SENTINEL-PW-7f3a", "SENTINEL-PW-7f3a"], // gitleaks:allow (fictional redaction test vector, not a credential)
      ["otp=123456 rejected", "123456"],
    ] as const) {
      const output = scrub(input);
      expect(output).not.toContain(secret);
      expect(output).toContain(REDACTED);
    }
  });

  it("redacts JSON pairs whose key is sensitive and keeps the others", () => {
    const input = `{"State": "SENTINEL-STATE", "Raw": { "code_challenge": "SENTINEL-CHALLENGE", "scope": "openid" }, "client_secret":"SENTINEL-CS", "ClientId": "roleradar-web"}`;
    const output = scrub(input);
    for (const secret of ["SENTINEL-STATE", "SENTINEL-CHALLENGE", "SENTINEL-CS"]) {
      expect(output).not.toContain(secret);
    }
    expect(output).toContain("openid");
    expect(output).toContain("roleradar-web");
  });

  it("leaves values without secrets byte-identical", () => {
    for (const input of ["Now listening on port 5003", "Ready?", "Is the store ready? yes", ""]) {
      expect(scrub(input)).toBe(input);
    }
  });
});

describe("sensitive keys", () => {
  it.each([
    "password", "Password", "passphrase", "secret", "client_secret", "token", "accessToken", "refresh_token",
    "authorization", "Authorization", "cookie", "set-cookie", "otp", "totp", "TOTP", "code", "body", "content",
    "appendedText", "noteBody", "state", "nonce", "code_challenge", "code_verifier", "id_token_hint",
  ])("treats %s as sensitive", (key) => {
    expect(isSensitiveKey(key)).toBe(true);
    expect(scrubProps({ [key]: "SENTINEL-VALUE-7f3a" })).toEqual({ [key]: REDACTED });
  });

  it.each(["statusCode", "method", "path", "durationMs", "subject", "traceId"])("leaves %s alone", (key) => {
    expect(isSensitiveKey(key)).toBe(false);
    expect(scrubProps({ [key]: "ordinary" })).toEqual({ [key]: "ordinary" });
  });

  it("keeps numbers and booleans as they are", () => {
    expect(scrubProps({ status: 404, ok: false })).toEqual({ status: 404, ok: false });
  });
});

// Feature 016 (T008): the mirror of the passkey additions in LogScrubber. Fragments anywhere in the key, challenge and
// signature exact, and no base64url blob rule.
describe("passkey keys", () => {
  it.each([
    "credential", "credentialId", "credential_id", "passkey", "passkeyName", "assertion", "attestation", "attestationObject",
    "publicKey", "public-key", "clientData", "clientDataJSON", "authenticatorData", "rawId", "raw_id", "challenge", "Challenge",
    "signature", "Signature",
  ])("treats %s as sensitive", (key) => {
    expect(isSensitiveKey(key)).toBe(true);
    expect(scrubProps({ [key]: "SENTINEL-VALUE-7f3a" })).toEqual({ [key]: REDACTED });
  });

  it.each(["subject", "reason", "action", "sign", "challengeTimeoutMs"])("leaves %s alone", (key) => {
    expect(isSensitiveKey(key)).toBe(false);
  });

  it("redacts JSON pairs with a passkey key and keeps the others", () => {
    const input = `{"rawId":"SENTINEL-RAWID","type":"public-key","challenge":"SENTINEL-CHAL","rpId":"localhost","signature":"SENTINEL-SIG","userVerification":"required"}`;
    const output = scrub(input);
    for (const secret of ["SENTINEL-RAWID", "SENTINEL-CHAL", "SENTINEL-SIG"]) {
      expect(output).not.toContain(secret);
    }
    for (const kept of ["public-key", "localhost", "required"]) {
      expect(output).toContain(kept);
    }
  });

  it("redacts passkey key=value pairs in free text", () => {
    for (const [input, secret] of [
      ["assertion rejected credentialId=SENTINEL-CRED-7f3a for owner", "SENTINEL-CRED-7f3a"],
      ["rawId=SENTINEL-RAW-7f3a malformed", "SENTINEL-RAW-7f3a"],
      ["passkey=SENTINEL-PK-7f3a refused", "SENTINEL-PK-7f3a"], // gitleaks:allow (fictional redaction test vector, not a credential)
    ] as const) {
      const output = scrub(input);
      expect(output).not.toContain(secret);
      expect(output).toContain(REDACTED);
    }
  });

  it("has no blob rule: a long id-like value under a harmless key is untouched", () => {
    const blob = "q83vEjRWVd0b1pYk2w3J-AbCdEfGhIjKlMnOpQrStU";
    expect(scrub(`{"entityId":"${blob}"}`)).toBe(`{"entityId":"${blob}"}`);
    expect(scrubProps({ entityId: blob })).toEqual({ entityId: blob });
    expect(scrub(`lookup of ${blob} took 4 ms`)).toBe(`lookup of ${blob} took 4 ms`);
  });
});

describe("resolveLogFormat", () => {
  it.each([
    [undefined, "text"],
    ["", "text"],
    ["text", "text"],
    ["json", "json"],
    ["JSON", "json"],
    [" json ", "json"],
    ["production", "text"],
  ] as const)("%s resolves to %s", (value, expected) => {
    expect(resolveLogFormat(value)).toBe(expected);
  });
});
