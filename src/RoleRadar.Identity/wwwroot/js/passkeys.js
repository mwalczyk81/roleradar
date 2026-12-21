// Feature 016: the one script of the passkey ceremonies (research R3). It is a committed static file, served from this origin, so the
// Content-Security-Policy keeps script-src 'self' and needs no connect-src: it makes NO network call. The server renders the ceremony
// options into the form's data-options attribute; this script hands them to the browser, writes the result into a hidden field and submits
// the form. Failures are shown with textContent only.
(() => {
  "use strict";

  const supported = typeof window.PublicKeyCredential !== "undefined" && typeof navigator.credentials !== "undefined";

  const messageFor = (mode, error) => {
    switch (error && error.name) {
      case "NotAllowedError":
        return "The passkey prompt was cancelled or timed out. Try again.";
      case "InvalidStateError":
        return mode === "create"
          ? "This device is already registered. Use another device or sign in with a passkey you already have."
          : "That passkey could not be used. Try again or sign in another way.";
      case "NotSupportedError":
        return "This device cannot be used for a passkey that signs in without a username. Try another device.";
      default:
        return "The passkey step failed. Try again or sign in another way.";
    }
  };

  const show = (form, text) => {
    const target = form.querySelector("[data-passkey-error]");
    if (target) {
      target.textContent = text;
      target.hidden = false;
    }
  };

  const attach = (form) => {
    const mode = form.dataset.passkeyMode;
    if (mode !== "create" && mode !== "get") {
      return;
    }

    form.addEventListener("submit", async (event) => {
      if (form.dataset.passkeyDone === "1") {
        return;
      }

      event.preventDefault();
      const target = form.querySelector("[data-passkey-error]");
      if (target) {
        target.hidden = true;
      }

      if (!supported) {
        show(form, "This browser cannot use passkeys. Use your password instead.");
        return;
      }

      const field = form.querySelector('input[name="PasskeyCredentialJson"]');
      const button = form.querySelector('button[type="submit"]');
      if (!field) {
        return;
      }

      if (button) {
        button.disabled = true;
      }

      try {
        const options = JSON.parse(form.dataset.options || "");
        const credential =
          mode === "create"
            ? await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options) })
            : await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options) });
        if (!credential) {
          throw new Error("No credential");
        }

        field.value = JSON.stringify(credential.toJSON());
        form.dataset.passkeyDone = "1";
        form.submit();
      } catch (error) {
        show(form, messageFor(mode, error));
        if (button) {
          button.disabled = false;
        }
      }
    });
  };

  document.querySelectorAll("form[data-passkey-mode]").forEach(attach);
})();
