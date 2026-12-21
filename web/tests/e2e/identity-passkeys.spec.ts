/**
 * Feature 016 (quickstart section 3): the passkey flows of the Identity pages in a real Chromium with its virtual
 * authenticator, over plain http://localhost. No certificate step and no certificate flag.
 *
 * `IdentityPasskeyBrowserTests` (Integration, lane real-stack) starts one Identity host per test, seeds that test's
 * state, and runs the test by its tag. So each test has its own rate-limit window: 10 page requests (ADR 0017), which
 * every test stays inside. Nothing waits out a window and no limit is changed. The routes under /__test exist only in
 * that test host.
 */
import type { Page } from "@playwright/test";
import { expect, test } from "./support/csp-guard.js";
import { enterPasswordAndCode, type OwnerCredentials } from "./support/identity-signin.js";
import { addVirtualAuthenticator } from "./support/virtual-authenticator.js";

const baseUrl = process.env.E2E_IDENTITY_URL ?? "";
const owner: OwnerCredentials = {
  username: process.env.E2E_USERNAME ?? "",
  password: process.env.E2E_PASSWORD ?? "",
  totpKey: process.env.E2E_TOTP_KEY ?? "",
};

const PASSKEY_FAILED = "Passkey sign-in failed. Try again or sign in another way.";

test.skip(!process.env.E2E_IDENTITY_URL, "Skipped: E2E_IDENTITY_URL not configured (IdentityPasskeyBrowserTests runs this spec)");

let pageRequests: number;
let rateLimited: string[];
let scriptStatuses: number[];

test.beforeEach(({ context }) => {
  pageRequests = 0;
  rateLimited = [];
  scriptStatuses = [];
  context.on("response", (response) => {
    const path = new URL(response.url()).pathname;
    if (path.startsWith("/Account")) pageRequests += 1;
    if (response.status() === 429) rateLimited.push(path);
    if (path === "/js/passkeys.js") scriptStatuses.push(response.status());
  });
});

test.afterEach(() => {
  console.log(`${test.info().title}: ${pageRequests} page requests, passkeys.js statuses [${scriptStatuses.join(", ")}]`);
  expect(rateLimited, "No page may be rate limited (429).").toEqual([]);
  expect(scriptStatuses.length, "The passkey script must have been served.").toBeGreaterThan(0);
  expect(scriptStatuses.filter((status) => status !== 200 && status !== 304)).toEqual([]);
});

const loginUrl = (returnPath: string) => `${baseUrl}/Account/Login?ReturnUrl=${encodeURIComponent(returnPath)}`;

async function signIn(page: Page, returnPath: string): Promise<void> {
  await page.goto(loginUrl(returnPath));
  await enterPasswordAndCode(page, owner);
}

const passkeyRows = (page: Page) => page.locator(".passkey-item");
const addButton = (page: Page) => page.getByRole("button", { name: "Add a passkey" });
const passkeyButton = (page: Page) => page.getByRole("button", { name: "Sign in with a passkey" });
const browserError = (page: Page) => page.locator("[data-passkey-error]");

async function addFromThisPage(page: Page, name: string): Promise<void> {
  await page.getByLabel("Name this passkey").fill(name);
  await addButton(page).click();
}

async function expectSignedOut(page: Page): Promise<void> {
  const names = (await page.context().cookies()).map((cookie) => cookie.name);
  expect(names).not.toContain(".AspNetCore.Identity.Application");
  expect(names).not.toContain("idsrv.session");
}

test("add a passkey after sign-in, then sign in with it by one gesture @add-and-sign-in", async ({ page, context }) => {
  await addVirtualAuthenticator(page);
  await signIn(page, "/Account/Manage");

  await expect(page.getByRole("heading", { name: "Add a passkey" })).toBeVisible();
  await addFromThisPage(page, "Fictional laptop");
  await page.waitForURL(`${baseUrl}/Account/Manage`);
  await expect(page.getByText("1 passkey.")).toBeVisible();

  // Sign out of this browser; the authenticator keeps the passkey.
  await context.clearCookies();
  await page.goto(loginUrl("/Account/Manage"));
  const submitted = page.waitForRequest((request) => request.method() === "POST" && request.url().includes("handler=Passkey"));
  await passkeyButton(page).click();

  // SC-001: one gesture reaches the destination, and no username, password or code was sent or asked for.
  const fields = [...new URLSearchParams((await submitted).postData() ?? "").keys()].sort();
  expect(fields).toEqual(["PasskeyCredentialJson", "Reauth", "ReturnUrl", "__RequestVerificationToken"]);
  await page.waitForURL(`${baseUrl}/Account/Manage`);
  await expect(page.getByRole("heading", { name: "Account" })).toBeVisible();

  await page.goto(`${baseUrl}/Account/Manage/Passkeys`);
  await expect(passkeyRows(page)).toHaveCount(1);
  await expect(passkeyRows(page)).toContainText("Fictional laptop");
  await expect(passkeyRows(page)).not.toContainText("Last used: never");
});

test("a refused assertion creates no session @rejected-assertion", async ({ page, context }) => {
  const authenticator = await addVirtualAuthenticator(page);
  await signIn(page, "/Account/Manage");
  await addFromThisPage(page, "Fictional laptop");
  await page.waitForURL(`${baseUrl}/Account/Manage`);
  await context.clearCookies();
  await page.goto(loginUrl("/Account/Manage"));
  let posts = 0;
  page.on("request", (request) => {
    if (request.method() === "POST") posts += 1;
  });

  // The user fails verification: the browser makes no assertion, so nothing reaches the server.
  await authenticator.setUserVerified(false);
  await passkeyButton(page).click();
  await expect(browserError(page)).toBeVisible();
  expect(posts).toBe(0);
  await expectSignedOut(page);

  // A client that asks for no verification gets an assertion, and the server refuses it with the one generic message.
  await page.locator('form[data-passkey-mode="get"]').evaluate((form: HTMLFormElement) => {
    const options: Record<string, unknown> = JSON.parse(form.dataset.options ?? "{}");
    form.dataset.options = JSON.stringify({ ...options, userVerification: "discouraged" });
  });
  await passkeyButton(page).click();
  await expect(page.getByRole("alert").filter({ hasText: PASSKEY_FAILED })).toBeVisible();
  expect(posts).toBe(1);
  await expectSignedOut(page);

  // An authenticator that holds no credential has nothing to assert.
  await authenticator.setUserVerified(true);
  await authenticator.clearCredentials();
  await passkeyButton(page).click();
  await expect(browserError(page)).toBeVisible();
  expect(posts).toBe(1);
  await expectSignedOut(page);
});

test("a cancelled prompt and a device that cannot store a passkey save nothing @cancel-and-no-storage", async ({ page }) => {
  const authenticator = await addVirtualAuthenticator(page);
  await signIn(page, "/Account/Manage");
  await expect(page.getByRole("heading", { name: "Add a passkey" })).toBeVisible();

  await authenticator.setUserVerified(false);
  await addButton(page).click();
  await expect(browserError(page)).toContainText("Try again");
  await expect(addButton(page)).toBeEnabled();

  await authenticator.remove();
  await addVirtualAuthenticator(page, { hasResidentKey: false });
  await addButton(page).click();
  await expect(browserError(page)).toContainText(/Try again|Try another device/);

  // Skip is still there, and the sign-in carries on.
  await page.getByRole("button", { name: "Skip for now" }).click();
  await page.getByRole("link", { name: "Continue" }).click();
  await page.waitForURL(`${baseUrl}/Account/Manage`);
  await expect(page.getByText("No passkeys yet.")).toBeVisible();
});

test("skipping leads to the account area, where a passkey can be added @skip-path", async ({ page }) => {
  await addVirtualAuthenticator(page);
  await signIn(page, "/Account/Manage");

  await page.getByRole("button", { name: "Skip for now" }).click();
  await page.getByRole("link", { name: "Open the account area" }).click();
  await page.getByRole("link", { name: "Passkeys" }).first().click();
  await addFromThisPage(page, "Fictional phone");

  await expect(page.getByRole("status")).toHaveText("Passkey added.");
  await expect(passkeyRows(page)).toHaveCount(1);
});

test("the add-a-passkey step is offered once @prompt-once", async ({ page, context }) => {
  await addVirtualAuthenticator(page);
  await signIn(page, "/Account/Manage");
  await expect(page.getByRole("heading", { name: "Add a passkey" })).toBeVisible();
  await page.getByRole("button", { name: "Skip for now" }).click();
  await expect(page.getByRole("heading", { name: "No passkey added" })).toBeVisible();

  await context.clearCookies();
  await signIn(page, "/Account/Manage");

  await page.waitForURL(`${baseUrl}/Account/Manage`);
  await expect(page.getByRole("heading", { name: "Account" })).toBeVisible();
});

test("the same device cannot be registered twice @same-device-twice", async ({ page }) => {
  await addVirtualAuthenticator(page);
  await signIn(page, "/Account/Manage/Passkeys");
  await addFromThisPage(page, "Fictional laptop");
  await expect(passkeyRows(page)).toHaveCount(1);

  await addFromThisPage(page, "Fictional laptop again");

  const alert = page.getByRole("alert").filter({ hasText: "This device is already registered." });
  await expect(alert).toBeVisible();
  await expect(passkeyRows(page)).toHaveCount(1);
});

test("the last way to sign in cannot be removed @last-method", async ({ page }) => {
  await signIn(page, "/Account/Manage/Passkeys");
  await expect(passkeyRows(page)).toHaveCount(1);
  // The owner has no authenticator any more, so this passkey is the only method left.
  expect((await page.request.post(`${baseUrl}/__test/clear-authenticator-key`)).ok()).toBe(true);

  await page.getByRole("button", { name: "Remove" }).click();

  await expect(page.getByRole("alert").filter({ hasText: "only way to sign in" })).toBeVisible();
  await expect(passkeyRows(page)).toHaveCount(1);
});

test("a change after the recent sign-in window asks to sign in again @gate", async ({ page }) => {
  // The host's window is shortened to 10 seconds for this test.
  test.setTimeout(90_000);
  await signIn(page, "/Account/Manage/Passkeys");
  await expect(passkeyRows(page)).toHaveCount(1);
  await page.waitForTimeout(11_000);

  await page.getByLabel("New name for Seeded passkey 1").fill("Renamed too late");
  await page.getByRole("button", { name: "Rename" }).click();

  await expect(page.getByRole("heading", { name: "Confirm it is you" })).toBeVisible();
  await enterPasswordAndCode(page, owner);
  await page.waitForURL(`${baseUrl}/Account/Manage/Passkeys`);
  await expect(passkeyRows(page)).toContainText("Seeded passkey 1");
  await expect(page.getByText("Renamed too late")).toHaveCount(0);
});

test("the tenth passkey is added and the eleventh is refused @cap", async ({ page }) => {
  const first = await addVirtualAuthenticator(page);
  await signIn(page, "/Account/Manage/Passkeys");
  await expect(passkeyRows(page)).toHaveCount(9);

  await addFromThisPage(page, "Fictional tenth");
  await expect(passkeyRows(page)).toHaveCount(10);
  await expect(page.getByText("Remove one to add another.")).toBeVisible();
  await expect(addButton(page)).toHaveCount(0);

  // A form rendered while there was room, submitted after there is none: the server refuses it.
  expect((await page.request.post(`${baseUrl}/__test/remove-seeded-passkey`)).ok()).toBe(true);
  await page.reload();
  await expect(addButton(page)).toBeVisible();
  expect((await page.request.post(`${baseUrl}/__test/seed-passkey`)).ok()).toBe(true);
  await first.remove(); // it holds the tenth, which the browser would exclude
  await addVirtualAuthenticator(page);
  await addFromThisPage(page, "Fictional eleventh");

  await expect(page.getByRole("alert").filter({ hasText: "the most passkeys allowed" })).toBeVisible();
  await expect(passkeyRows(page)).toHaveCount(10);
  await expect(page.getByText("Fictional eleventh")).toHaveCount(0);
});
