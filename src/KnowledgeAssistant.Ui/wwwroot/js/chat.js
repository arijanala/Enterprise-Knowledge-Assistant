(() => {
    const form = document.getElementById("chat-form");
    const log = document.getElementById("chat-log");
    const input = document.getElementById("question");
    const button = document.getElementById("ask-button");
    const seed = document.getElementById("chat-seed");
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

    // The server restores the last saved turns so a reload keeps the thread.
    try {
        const seeded = JSON.parse((seed && seed.dataset.history) || "[]");
        if (Array.isArray(seeded)) {
            for (const turn of seeded) {
                if (turn && turn.question && turn.answer) {
                    remember(turn.question, turn.answer);
                }
            }
        }
    } catch {
        // A malformed seed simply starts an empty conversation context.
    }

    const antiforgeryToken = () => {
        const field = form.querySelector('input[name="__RequestVerificationToken"]');
        return field ? field.value : "";
    };

    const feedbackUrl = () => {
        const url = new URL(form.action, window.location.origin);
        url.searchParams.set("handler", "Feedback");
        return url.toString();
    };

    const sendFeedback = async (panel, question, answer, rating) => {
        const status = panel.querySelector(".feedback-status");
        const buttons = panel.querySelectorAll("[data-rating]");
        buttons.forEach(btn => { btn.disabled = true; });

        const body = new FormData();
        body.set("question", question);
        body.set("answer", answer);
        body.set("rating", rating);
        body.set("__RequestVerificationToken", antiforgeryToken());

        try {
            const response = await fetch(feedbackUrl(), {
                method: "POST",
                body,
                credentials: "same-origin",
                headers: { "Accept": "application/json" }
            });
            if (!response.ok) {
                throw new Error("feedback failed");
            }
            if (status) {
                status.classList.remove("error-text");
                status.textContent = "Thanks — feedback recorded.";
            }
        } catch {
            buttons.forEach(btn => { btn.disabled = false; });
            if (status) {
                status.classList.add("error-text");
                status.textContent = "Could not save feedback.";
            }
        }
    };

    const bindFeedback = article => {
        const panel = article.querySelector("[data-feedback]");
        if (!panel || panel.dataset.bound === "1") {
            return;
        }
        panel.dataset.bound = "1";
        const question = article.dataset.question || "";
        const answer = article.dataset.answer || "";
        for (const btn of panel.querySelectorAll("[data-rating]")) {
            btn.addEventListener("click", () => sendFeedback(panel, question, answer, btn.dataset.rating));
        }
    };

    const addFeedback = article => {
        const panel = document.createElement("div");
        panel.className = "feedback-actions";
        panel.setAttribute("data-feedback", "");
        for (const [rating, label] of [["up", "👍 Helpful"], ["down", "👎 Not helpful"]]) {
            const btn = document.createElement("button");
            btn.type = "button";
            btn.className = "feedback-btn";
            btn.dataset.rating = rating;
            btn.textContent = label;
            panel.appendChild(btn);
        }
        const status = document.createElement("span");
        status.className = "feedback-status";
        status.setAttribute("aria-live", "polite");
        panel.appendChild(status);
        article.appendChild(panel);
        bindFeedback(article);
    };

    // Restored messages are rendered by Razor; attach the same feedback behaviour.
    for (const article of log.querySelectorAll(".message-assistant[data-answer]")) {
        bindFeedback(article);
    }

    const message = (role, text, tone, meta) => {
        const article = document.createElement("div");
        article.className = "message message-" + role + (tone ? " message-" + tone : "");
        if (meta && typeof meta.question === "string") {
            article.dataset.question = meta.question;
        }
        if (meta && typeof meta.answer === "string") {
            article.dataset.answer = meta.answer;
        }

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

            if (source.snippet) {
                const snippet = document.createElement("p");
                snippet.className = "source-snippet";
                snippet.textContent = source.snippet +
                    (typeof source.chunkIndex === "number" ? " · passage " + (source.chunkIndex + 1) : "");
                item.appendChild(snippet);
            }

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
                data.outcome === "no_evidence" ? "notice" : null,
                { question, answer: data.answer || "" });
            addOutcome(article, data.outcome);
            addSources(article, data.sources);
            if (data.outcome === "answered" && typeof data.answer === "string") {
                addFeedback(article);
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

    for (const chip of document.querySelectorAll(".question-chip[data-question]")) {
        chip.addEventListener("click", () => {
            input.value = chip.dataset.question || "";
            input.focus();
        });
    }
})();
