# Operations

## Container stack

`run.ps1` builds the application images and starts the full stack. The API image includes the
pinned OpenCode CLI; the worker and UI images do not. All application images run as the non-root
`app` user with dropped capabilities.

```powershell
.\run.ps1
```

| Service | URL | Notes |
| --- | --- | --- |
| UI | `http://localhost:3001` | Keycloak sign-in, documents, admin and chat; container port `8080` |
| API | `http://localhost:5224` | Swagger at `/swagger` when `ASPNETCORE_ENVIRONMENT=Development` |
| Worker | `http://localhost:5225` | operational health and `/metrics` only |
| PostgreSQL | `localhost:5432` | `knowledge` / `knowledge` / `local-development-only` |
| Qdrant | `http://localhost:6333` | collection `knowledge-chunks` bootstrapped at API startup |
| Redis | internal Compose service | UI ticket/cache store; not published on a host port |
| Keycloak | `http://localhost:8080` | realm `aegis`; master admin `admin` / `local-development-only` |
| Embeddings (TEI) | `http://localhost:7997` | `BAAI/bge-small-en-v1.5` |
| Prometheus | `http://localhost:9090` | scrapes the `api:8080` and `worker:8080` services |
| Grafana | `http://localhost:3000` | `admin` / `local-development-only` |

All host ports bind to `127.0.0.1`. Copy `infrastructure/.env.example` to `infrastructure/.env` to
override ports, passwords or the OpenCode model. The Keycloak issuer is configured separately from
the internal metadata address so tokens issued through the host URL validate inside the Compose
network.

## Local dependencies (host mode)

```powershell
docker compose -f infrastructure/docker-compose.yml up -d
```

The `api`, `worker` and `ui` services are behind the `app` profile, so this command starts
dependencies only. Use `.\run.ps1 -Local` or `--profile app` to include the application containers.
In host mode, Prometheus cannot scrape the container service names; start the application containers
or add the host targets to `infrastructure/prometheus/prometheus.yml` if local metrics are required.

## Migrations

```powershell
dotnet tool install --global dotnet-ef --version 10.0.4
dotnet ef database update --project src/KnowledgeAssistant.Infrastructure `
  --startup-project src/KnowledgeAssistant.Infrastructure
```

`Database:AutoMigrate=true` applies migrations at startup for disposable environments only. CI runs
`dotnet ef migrations has-pending-model-changes` to catch model drift.

## Retention

The worker runs `RetentionWorker` on `Retention:PurgeIntervalMinutes` and deletes operational rows
older than their window:

| Setting | Default | Scope |
| --- | --- | --- |
| `Retention:AuditDays` | 365 | `audit_events` |
| `Retention:FeedbackDays` | 365 | `answer_feedback` |
| `Retention:ChatDays` | 30 | `chat_messages` |

A value of `0` disables that purge. Document storage is not touched by this worker; deleting a
document is an explicit administrator action. Adjust the windows to match your records-retention and
privacy policy, and make sure the worker has the same `Retention` configuration as the API.

## Running the hosts

The default `run.ps1` runs everything in containers. For host development:

```powershell
.\run.ps1 -Local -OpenCodeModel "your-free-local-model"
```

Or run the hosts directly:

```powershell
dotnet run --project src/KnowledgeAssistant.Api
dotnet run --project src/KnowledgeAssistant.Worker
dotnet run --project src/KnowledgeAssistant.Ui
```

The UI listens on its configured `ASPNETCORE_URLS` (for example `http://localhost:3001`) and expects
Keycloak at `Ui:Authority`. `run.ps1 -Local` wires the URL, the API base address and Data Protection
keys automatically.

All hosts resolve the relative `Storage:RootPath` (`../../data/documents`) against their project
directory, so they share the repository-level `data/documents` folder. `run.ps1 -Local` launches the
Release DLLs from `bin/Release`, so it sets `Storage__RootPath` to the absolute repository path
instead. In containers the hosts share the `documents-data` volume at `/app/data/documents`.

Set `OpenCode__Model` (and optionally `OpenCode__Executable`) to a genuinely free/local model. In the
API image the executable is `/usr/local/bin/opencode`. When the executable is not set, the client
resolves `OPENCODE_CLI_PATH`, the Windows npm `@opencode/cli/bin/opencode.exe`, or `opencode` on
`PATH`.

### Keycloak metadata and issuer in containers

Clients obtain tokens from the public Keycloak URL, so the token issuer is
`http://localhost:8080/realms/aegis` by default. The API container cannot use that URL to fetch
discovery metadata or signing keys, so Compose sets:

- `Authentication__Authority` and `Authentication__ValidIssuer` to the public issuer.
- `Authentication__MetadataAddress` to `http://keycloak:8080/realms/aegis/.well-known/openid-configuration`.
- `Authentication__RequireHttpsMetadata=false` for the local HTTP stack.

Keycloak runs with `KC_HOSTNAME` set to the public base URL and
`KC_HOSTNAME_BACKCHANNEL_DYNAMIC=true`, so discovery advertises the public issuer and authorization
endpoint while token and JWKS endpoints stay reachable on the Compose network. The UI follows the
same split through `Ui__Authority` (public issuer) and `Ui__MetadataAddress` (internal discovery).

Change `KEYCLOAK_ISSUER` and `KEYCLOAK_HOSTNAME` in `infrastructure/.env` whenever `KEYCLOAK_PORT`
changes.

## Health and readiness

The API and worker expose the same probes:

- `GET /health/live` — process liveness.
- `GET /health/ready` — PostgreSQL, Qdrant, and embeddings on both hosts; the API also probes
  OpenCode by running `--version` and requires a configured model. The worker never calls the LLM,
  so it does not depend on OpenCode.

The API serves them on `http://localhost:5224`; the worker serves them, plus `/metrics`, on
`http://localhost:5225` (configurable with `Worker:MetricsUrl`). The worker exposes only these
operational endpoints, never documents or chat.

The UI exposes `GET /health/live` on `http://localhost:3001` for container health checks; its
readiness depends on Keycloak and the API being reachable when a user signs in.

Readiness checks have bounded timeouts (PostgreSQL/Qdrant/OpenCode 5s, embeddings 15s) so a slow
dependency cannot hang a probe indefinitely. Qdrant initialization failure is logged and leaves
readiness unhealthy until Qdrant is reachable.

## Metrics and dashboards

`GET /metrics` exposes OpenTelemetry metrics in Prometheus format on both hosts (host ports API
`5224`, worker `5225`; container port `8080`). In the container stack Prometheus scrapes
`api:8080` and `worker:8080` as `knowledge-api` and `knowledge-worker`. Grafana provisioning lives in
`infrastructure/grafana/provisioning` and the dashboard in
`infrastructure/grafana/dashboards/aegis-knowledge.json`.

The dashboard covers RAG requests by outcome, end-to-end latency p95, ACL recheck rejections,
failed ingestions, ingestion/outbox throughput, generation/retrieval/embedding latency, authorized
chunks, and HTTP status/latency.

Committed alert rules live in `infrastructure/prometheus/alerts.yml` and are loaded by the Compose
Prometheus service. They cover API/worker scrape failures, RAG error rate and p95 latency, ACL
recheck rejections, ingestion failures and outbox failures. Tune the thresholds to the tenant SLO and
route them to the on-call system; the file is a starting point, not a paging policy.

CI also builds the API, UI and worker images and scans them with Trivy for critical and high
vulnerabilities on every push. Tag pushes (`v*`) publish the three images to GHCR; pull requests
never push.

## Resilience

Embedding and Qdrant HTTP clients use `Microsoft.Extensions.Http.Resilience` standard handlers with
bounded retries, attempt/total timeouts, and circuit breakers. LLM calls are **not** blindly retried;
the OpenCode client enforces a timeout, concurrency limit, and output size cap.

## Logging

Serilog structured logs include correlation IDs and dependency durations. Do not enable request-body
logging. Never log document text, prompts, answers, tokens, or provider credentials.

## Scaling

- API and worker scale independently; both are stateless except for the shared storage volume.
- Compose uses Redis for server-side UI tickets and persists Data Protection keys in a named volume.
  Local Development can fall back to in-memory tickets. For UI replicas, point all instances at the
  same Redis and shared Data Protection key ring, and keep Keycloak redirect/post-logout URIs in sync.
- Ingestion claims rows with `FOR UPDATE SKIP LOCKED`, so multiple worker replicas are safe.
- Outbox messages are claimed with leases; multiple workers are safe.
- Use a distributed rate-limit store when running multiple API replicas.
- Qdrant can be scaled/replicated independently; it is rebuildable from PostgreSQL plus originals.
