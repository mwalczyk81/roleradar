import http from "node:http";
import type net from "node:net";
import { test, expect } from "@playwright/test";
import { signInThroughIdentity } from "./support/identity-signin.js";

/**
 * Feature 016 (research R9). The shared sign-in helper says plainly when the auth rate limit refused a page, so a lane that
 * runs out of permits is not read as a broken page. No retry and no waiting out the window. A tiny local server stands in
 * for Identity, so this runs without Docker or .NET.
 */

const OWNER = { username: "fictional-owner", password: "Fictional-Password-1!", totpKey: "JBSWY3DPEHPK3PXP" }; // gitleaks:allow (the RFC 6238 style example key, fictional)

const LOGIN = `<!doctype html><h1>Sign in</h1><form method="post" action="/password">
<input name="Input.Username"><input name="Input.Password" type="password"><button type="submit">Sign In</button></form>`;

let origin = "";
let server: http.Server;
const requests: string[] = [];

test.beforeAll(async () => {
  server = http.createServer((request, response) => {
    requests.push(`${request.method} ${request.url}`);
    if (request.url === "/login") {
      response.writeHead(200, { "content-type": "text/html" }).end(LOGIN);
    } else if (request.url === "/favicon.ico") {
      response.writeHead(404).end();
    } else {
      response.writeHead(429, { "content-type": "text/plain", "retry-after": "60" }).end("Too many requests. Wait a minute and try again.");
    }
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  origin = `http://127.0.0.1:${(server.address() as net.AddressInfo).port}`;
});

test.afterAll(async () => {
  await new Promise((resolve) => server.close(resolve));
});

test("a refused first page fails the sign-in as rate limited (429)", async ({ page }) => {
  requests.length = 0;
  await expect(signInThroughIdentity(page, `${origin}/limited`, OWNER, () => false)).rejects.toThrow("rate limited (429)");
  expect(requests.filter((r) => r === "GET /limited")).toHaveLength(1); // no retry
});

test("a refused password post fails the sign-in as rate limited (429)", async ({ page }) => {
  requests.length = 0;
  await expect(signInThroughIdentity(page, `${origin}/login`, OWNER, () => false)).rejects.toThrow("rate limited (429)");
  expect(requests.filter((r) => r === "POST /password")).toHaveLength(1);
});
