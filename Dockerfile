# syntax=docker/dockerfile:1

# ---------- shared runtime with the built-in non-root `app` user ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
EXPOSE 8080

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl bash \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/data/documents \
                /home/app/.local/share/opencode \
                /home/app/.config/opencode \
                /home/app/.aspnet/DataProtection-Keys \
    && chown -R app:app /app /home/app

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    HOME=/home/app \
    XDG_DATA_HOME=/home/app/.local/share \
    XDG_CONFIG_HOME=/home/app/.config

# ---------- OpenCode CLI (pinned npm tarball, verified before install) ----------
FROM runtime AS api-runtime
USER root
ARG TARGETARCH
ARG OPENCODE_TARGET=""
ARG OPENCODE_VERSION=2.4.2
RUN set -eux; \
    version="${OPENCODE_VERSION#v}"; \
    target="${OPENCODE_TARGET}"; \
    if [ -z "$target" ]; then \
        case "$TARGETARCH" in \
            amd64) target=linux-x64 ;; \
            arm64) target=linux-arm64 ;; \
            *) echo "Unsupported TARGETARCH '$TARGETARCH'; set OPENCODE_TARGET explicitly." >&2; exit 1 ;; \
        esac; \
    fi; \
    package="@opencode/cli-${target}"; \
    encoded="$(printf '%s' "$package" | sed 's|/|%2f|')"; \
    metadata="$(curl -fsSL "https://registry.npmjs.org/${encoded}/${version}")"; \
    tarball="$(printf '%s' "$metadata" | grep -o '"tarball":"[^"]*"' | head -n 1 | cut -d'"' -f4)"; \
    integrity="$(printf '%s' "$metadata" | grep -o '"integrity":"[^"]*"' | head -n 1 | cut -d'"' -f4)"; \
    test -n "$tarball"; \
    test -n "$integrity"; \
    curl -fsSL "$tarball" -o /tmp/opencode.tgz; \
    actual="sha512-$(openssl dgst -sha512 -binary /tmp/opencode.tgz | openssl base64 -A)"; \
    test "$actual" = "$integrity"; \
    mkdir -p /tmp/opencode; \
    tar -xzf /tmp/opencode.tgz -C /tmp/opencode; \
    cp /tmp/opencode/package/bin/opencode /usr/local/bin/opencode; \
    chmod 0755 /usr/local/bin/opencode; \
    rm -rf /tmp/opencode /tmp/opencode.tgz
# Run the smoke check as the runtime user so any OpenCode cache/log files in $HOME
# are created with the same ownership that the named data volume will inherit.
USER app
RUN /usr/local/bin/opencode --version

# ---------- publish both hosts from one restore ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/KnowledgeAssistant.Domain/KnowledgeAssistant.Domain.csproj src/KnowledgeAssistant.Domain/
COPY src/KnowledgeAssistant.Application/KnowledgeAssistant.Application.csproj src/KnowledgeAssistant.Application/
COPY src/KnowledgeAssistant.Infrastructure/KnowledgeAssistant.Infrastructure.csproj src/KnowledgeAssistant.Infrastructure/
COPY src/KnowledgeAssistant.Api/KnowledgeAssistant.Api.csproj src/KnowledgeAssistant.Api/
COPY src/KnowledgeAssistant.Worker/KnowledgeAssistant.Worker.csproj src/KnowledgeAssistant.Worker/
COPY src/KnowledgeAssistant.Ui/KnowledgeAssistant.Ui.csproj src/KnowledgeAssistant.Ui/
RUN dotnet restore src/KnowledgeAssistant.Api/KnowledgeAssistant.Api.csproj \
    && dotnet restore src/KnowledgeAssistant.Worker/KnowledgeAssistant.Worker.csproj \
    && dotnet restore src/KnowledgeAssistant.Ui/KnowledgeAssistant.Ui.csproj

COPY src/ src/
RUN dotnet publish src/KnowledgeAssistant.Api/KnowledgeAssistant.Api.csproj \
        --configuration Release --output /out/api --no-restore \
    && dotnet publish src/KnowledgeAssistant.Worker/KnowledgeAssistant.Worker.csproj \
        --configuration Release --output /out/worker --no-restore \
    && dotnet publish src/KnowledgeAssistant.Ui/KnowledgeAssistant.Ui.csproj \
        --configuration Release --output /out/ui --no-restore

# ---------- worker runtime with local OCR tools ----------
# Scanned PDFs with no text layer fall back to pdftoppm + Tesseract. Both tools are optional at
# runtime: when they are missing the worker keeps whatever text PdfPig could extract.
FROM runtime AS worker-runtime
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends poppler-utils tesseract-ocr \
    && rm -rf /var/lib/apt/lists/*
USER app

# ---------- worker image (no LLM/OpenCode dependency) ----------
FROM worker-runtime AS worker
COPY --from=build --chown=app:app /out/worker ./
ENV Worker__MetricsUrl=http://+:8080
USER app
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS http://localhost:8080/health/live >/dev/null || exit 1
ENTRYPOINT ["dotnet", "KnowledgeAssistant.Worker.dll"]

# ---------- UI image ----------
FROM runtime AS ui
COPY --from=build --chown=app:app /out/ui ./
ENV DataProtection__KeysPath=/home/app/.aspnet/DataProtection-Keys
USER app
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS http://localhost:8080/health/live >/dev/null || exit 1
ENTRYPOINT ["dotnet", "KnowledgeAssistant.Ui.dll"]

# ---------- API image (includes the OpenCode CLI) ----------
FROM api-runtime AS api
COPY --from=build --chown=app:app /out/api ./
ENV OpenCode__Executable=/usr/local/bin/opencode
USER app
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS http://localhost:8080/health/live >/dev/null || exit 1
ENTRYPOINT ["dotnet", "KnowledgeAssistant.Api.dll"]
