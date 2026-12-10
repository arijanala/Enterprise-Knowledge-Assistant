(() => {
    const TYPES = ["User", "Group", "Role"];
    const PLACEHOLDERS = { User: "Keycloak sub UUID", Group: "Group name", Role: "Role name" };

    const rowElement = (type, id) => {
        const row = document.createElement("div");
        row.className = "grant-row";
        row.setAttribute("data-grant-row", "");

        const select = document.createElement("select");
        select.setAttribute("aria-label", "Principal type");
        for (const candidate of TYPES) {
            const option = document.createElement("option");
            option.value = candidate;
            option.textContent = candidate;
            if (candidate === type) {
                option.selected = true;
            }
            select.appendChild(option);
        }

        const input = document.createElement("input");
        input.type = "text";
        input.value = id || "";
        input.maxLength = 256;
        input.placeholder = PLACEHOLDERS[type] || "";
        input.setAttribute("aria-label", "Principal");
        input.setAttribute("list", "grant-" + type.toLowerCase() + "-options");

        select.addEventListener("change", () => {
            input.placeholder = PLACEHOLDERS[select.value] || "";
            input.setAttribute("list", "grant-" + select.value.toLowerCase() + "-options");
        });

        const remove = document.createElement("button");
        remove.type = "button";
        remove.className = "btn btn-small btn-quiet";
        remove.textContent = "Remove";
        remove.addEventListener("click", () => row.remove());

        row.appendChild(select);
        row.appendChild(input);
        row.appendChild(remove);
        return row;
    };

    const parse = value => value
        .split(/\r?\n/)
        .map(line => line.trim())
        .filter(line => line.length > 0 && !line.startsWith("#"))
        .map(line => {
            const separator = line.indexOf(":");
            if (separator <= 0) {
                return null;
            }
            const rawType = line.slice(0, separator).trim().toLowerCase();
            const type = TYPES.find(candidate => candidate.toLowerCase() === rawType);
            const id = line.slice(separator + 1).trim();
            return type && id ? { type, id } : null;
        })
        .filter(Boolean);

    for (const form of document.querySelectorAll("form[data-grant-editor]")) {
        const textarea = form.querySelector("[data-grants-source]");
        const rows = form.querySelector("[data-grant-rows]");
        const add = form.querySelector("[data-add-grant]");
        if (!textarea || !rows || !add) {
            continue;
        }

        const existing = parse(textarea.value);
        for (const grant of existing) {
            rows.appendChild(rowElement(grant.type, grant.id));
        }
        if (existing.length === 0) {
            rows.appendChild(rowElement("Group", ""));
        }
        textarea.hidden = true;

        add.addEventListener("click", () => {
            rows.appendChild(rowElement("Group", ""));
            const inputs = rows.querySelectorAll("[data-grant-row] input");
            if (inputs.length > 0) {
                inputs[inputs.length - 1].focus();
            }
        });

        form.addEventListener("submit", () => {
            const lines = [];
            for (const row of rows.querySelectorAll("[data-grant-row]")) {
                const type = row.querySelector("select").value;
                const id = row.querySelector("input").value.trim();
                if (id) {
                    lines.push(type + ":" + id);
                }
            }
            textarea.value = lines.join("\n");
        });
    }
})();
