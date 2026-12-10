(() => {
    const form = document.getElementById("chat-form");
    const log = document.getElementById("chat-log");
    const input = document.getElementById("question");
    const button = document.getElementById("ask-button");
    if (!form || !log || !input || !button) {
        return;
    }

    const scrollToBottom = () => {
        log.scrollTop = log.scrollHeight;
    };

    // Prior turns let follow-up questions resolve references. Only answered turns are kept, and
    // the API re-validates the turn count and size server-side.
    const history = [];
    const maxHistoryTurns = 3;

    const remember = (question, answer) => {
        history.push({ question, answer });
        while (history.length > maxHistoryTurns) {
            history.shift();
        }
    };

    const message = (role, text, tone) => {
        const article = document.createElement("div");
        article.className = "message message-" + role + (tone ? " message-" + tone : "");

        const label = document.createElement("div");
        label.className = "message-role";
        label.textContent = role === "user" ? "You" : "Assistant";

        const body = document.createElement("div");
        body.className = "message-body";
        body.textContent = text;

        article.appendChild(label);
        article.appendChild(body);
        log.appendChild(article);
        scrollToBottom();
        return article;
    };

    const addOutcome = (article, outcome) => {
        if (!outcome) {
            return;
        }

        const badge = document.createElement("span");
        badge.className = "badge " + (outcome === "answered" ? "badge-ready" : "badge-pending");
        badge.textContent = outcome === "answered" ? "answered" : outcome.replaceAll("_", " ");
        article.appendChild(badge);
    };

    const addSources = (article, sources) => {
        if (!Array.isArray(sources) || sources.length === 0) {
            return;
        }

        const title = document.createElement("div");
        title.className = "source-title";
        title.textContent = "Sources";

        const list = document.createElement("ul");
        list.className = "source-list";
        for (const source of sources) {
            const item = document.createElement("li");
            const link = document.createElement("a");
            link.href = "/Documents#document-" + encodeURIComponent(source.documentId);
            link.textContent = source.name;
            item.appendChild(link);
            list.appendChild(item);
        }

        article.appendChild(title);
        article.appendChild(list);
    };

    const addSignInLink = (article, target) => {
        const link = document.createElement("a");
        link.className = "btn btn-small btn-primary";
        link.href = target || "/SignIn";
        link.textContent = "Sign in again";
        article.appendChild(link);
    };

    const ask = async () => {
        const question = input.value.trim();
        if (!question) {
            input.focus();
            return;
        }

        const body = new FormData(form);
        body.set("Question", question);
        history.forEach((turn, index) => {
            body.set("History[" + index + "].Question", turn.question);
            body.set("History[" + index + "].Answer", turn.answer);
        });

        message("user", question);
        input.value = "";
        button.disabled = true;
        button.textContent = "Asking…";
        const pending = message("assistant", "Searching authorized documents…", "pending");

        try {
            const response = await fetch(form.action, {
                method: "POST",
                body,
                credentials: "same-origin",
                headers: { "Accept": "application/json" }
            });

            let data = null;
            try {
                data = await response.json();
            } catch {
                data = null;
            }

            pending.remove();

            if (!response.ok) {
                const article = message("assistant",
                    data && data.error ? data.error : "The request failed with status " + response.status + ".",
                    "error");
                if (data && data.signIn) {
                    addSignInLink(article, data.signIn);
                }
                return;
            }

            const article = message("assistant",
                data.answer || "The API returned an empty answer.",
                data.outcome === "no_evidence" ? "notice" : null);
            addOutcome(article, data.outcome);
            addSources(article, data.sources);
            if (data.outcome === "answered" && typeof data.answer === "string") {
                remember(question, data.answer);
            }
        } catch {
            pending.remove();
            message("assistant", "Could not reach the UI server. Check that the stack is still running.", "error");
        } finally {
            button.disabled = false;
            button.textContent = "Ask";
            input.focus();
            scrollToBottom();
        }
    };

    form.addEventListener("submit", event => {
        event.preventDefault();
        ask();
    });

    input.addEventListener("keydown", event => {
        if (event.key === "Enter" && !event.shiftKey) {
            event.preventDefault();
            ask();
        }
    });

    for (const chip of document.querySelectorAll("[data-question]")) {
        chip.addEventListener("click", () => {
            input.value = chip.dataset.question || "";
            input.focus();
        });
    }
})();
