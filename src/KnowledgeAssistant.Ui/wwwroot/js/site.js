(() => {
    for (const form of document.querySelectorAll("form[data-signout]")) {
        form.addEventListener("submit", () => {
            const button = form.querySelector("[data-signout-button]");
            if (button) {
                button.disabled = true;
                button.textContent = "Signing out…";
                window.setTimeout(() => {
                    // If the browser blocks or loses the OIDC handoff, let the user retry.
                    if (document.visibilityState === "visible" && button.isConnected) {
                        button.disabled = false;
                        button.textContent = "Sign out";
                    }
                }, 15000);
            }
        });
    }

    for (const form of document.querySelectorAll("form[data-confirm]")) {
        form.addEventListener("submit", event => {
            if (!window.confirm(form.dataset.confirm)) {
                event.preventDefault();
            }
        });
    }
})();
