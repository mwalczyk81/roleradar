import { expect, type Page, type Response } from "@playwright/test";
import { nextUnusedTotpCode } from "./totp.js";

const FIRST_PASSKEY_PATH = "/Account/Manage/FirstPasskey";

export interface OwnerCredentials {
  username: string;
  password: string;
  /** The authenticator key, Base32. */
  totpKey: string;
}

/**
 * The one sign-in the specs share: open a page that needs a session, enter the password and a one-time code on the
 * Identity pages, and end on the destination. Feature 016: the first successful web sign-in of an owner with no passkey
 * shows a skippable "Add a passkey" step before the sign-in continues; the helper presses Skip and Continue, which is
 * what a person who does not want a passkey does, so the product has no switch and the database is not edited.
 */
export async function signInThroughIdentity(page: Page, startUrl: string, owner: OwnerCredentials, isDestination: (url: URL) => boolean): Promise<void> {
  await failIfRateLimited(page, () => signInSteps(page, startUrl, owner, isDestination));
}

/**
 * Fails at once, naming the cause, when the auth rate limit (10 page requests a minute from one address, ADR 0017)
 * refuses a page while the steps run. No retry and no waiting out the window: a spec that needs more permits needs
 * its own Identity container.
 */
async function failIfRateLimited(page: Page, steps: () => Promise<void>): Promise<void> {
  let refuse: (error: Error) => void = () => {};
  const refused = new Promise<never>((_resolve, reject) => {
    refuse = reject;
  });
  const watch = (response: Response) => {
    if (response.status() === 429 && response.request().resourceType() === "document") {
      refuse(new Error(`The sign-in was rate limited (429) at ${new URL(response.url()).pathname}.`));
    }
  };

  page.on("response", watch);
  try {
    await Promise.race([steps(), refused]);
  } finally {
    page.off("response", watch);
  }
}

async function signInSteps(page: Page, startUrl: string, owner: OwnerCredentials, isDestination: (url: URL) => boolean): Promise<void> {
  await page.goto(startUrl, { waitUntil: "networkidle" });
  await expect(page.locator("h1")).toContainText("Sign in", { timeout: 15_000 });
  await enterPasswordAndCode(page, owner);

  await skipFirstPasskeyPrompt(page, isDestination);
  await page.waitForURL(isDestination);
}

/** The password step and the code step of the sign-in page that is already open. What follows is the caller's business. */
export async function enterPasswordAndCode(page: Page, owner: OwnerCredentials): Promise<void> {
  await page.fill('input[name="Input.Username"]', owner.username);
  await page.fill('input[name="Input.Password"]', owner.password);
  // exact: a case-insensitive substring match would also hit "Sign in with a passkey".
  await page.getByRole("button", { name: "Sign In", exact: true }).click();

  await expect(page.getByText("6-Digit Authenticator Code")).toBeVisible({ timeout: 10_000 });
  // The identity host rejects a code it already accepted, so take one that was not handed out before (ADR 0042).
  await page.fill('input[name="TwoFactorInput.Code"]', await nextUnusedTotpCode(owner.totpKey));
  await page.getByRole("button", { name: "Verify Code" }).click();
}

async function skipFirstPasskeyPrompt(page: Page, isDestination: (url: URL) => boolean): Promise<void> {
  await page.waitForURL((url) => isDestination(url) || url.pathname === FIRST_PASSKEY_PATH);
  if (new URL(page.url()).pathname !== FIRST_PASSKEY_PATH) {
    return;
  }

  await page.getByRole("button", { name: "Skip for now" }).click();
  await page.getByRole("link", { name: "Continue" }).click();
}
