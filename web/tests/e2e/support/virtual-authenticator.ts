import type { Page } from "@playwright/test";

/**
 * Feature 016: Chromium's own virtual authenticator, through the DevTools protocol's WebAuthn domain, so a passkey is
 * created and asserted with no device. It belongs to one page and survives that page's navigations. Test-only.
 */
export interface VirtualAuthenticatorOptions {
  /** False: the authenticator cannot store a discoverable credential (US1 scenario 6). */
  hasResidentKey?: boolean;
}

export interface VirtualAuthenticator {
  /** False: the user fails verification, which the browser reports as it reports a cancelled prompt. */
  setUserVerified(isUserVerified: boolean): Promise<void>;
  /** Forget every credential, leaving an authenticator that holds none. */
  clearCredentials(): Promise<void>;
  remove(): Promise<void>;
}

export async function addVirtualAuthenticator(page: Page, options: VirtualAuthenticatorOptions = {}): Promise<VirtualAuthenticator> {
  const cdp = await page.context().newCDPSession(page);
  await cdp.send("WebAuthn.enable");
  const { authenticatorId } = await cdp.send("WebAuthn.addVirtualAuthenticator", {
    options: {
      protocol: "ctap2",
      transport: "internal",
      hasResidentKey: options.hasResidentKey ?? true,
      hasUserVerification: true,
      isUserVerified: true,
      automaticPresenceSimulation: true,
    },
  });

  return {
    async setUserVerified(isUserVerified) {
      await cdp.send("WebAuthn.setUserVerified", { authenticatorId, isUserVerified });
    },
    async clearCredentials() {
      await cdp.send("WebAuthn.clearCredentials", { authenticatorId });
    },
    async remove() {
      await cdp.send("WebAuthn.removeVirtualAuthenticator", { authenticatorId });
    },
  };
}
