# Aegis Knowledge

Secure, tenant-aware retrieval-augmented generation (RAG) for .NET 10. The backend is a modular
monolith (API) plus a separate ingestion/outbox worker. A server-rendered Razor Pages UI provides the
browser experience. PostgreSQL is authoritative for documents, ACLs and ingestion state; Qdrant is a
filtered index; Keycloak issues identity; BGE-small provides embeddings; OpenCode runs a configurable
free/local model.

## What is implemented

- **Tenant and identity isolation** — tenant and subject come only from validated JWT claims
  (`tenant_id`, `sub`); client-supplied tenant/user IDs are ignored.
- **Document lifecycle** — multipart upload (PDF, DOCX, TXT, MD), size/type validation, SHA-256
  deduplication, tenant-scoped local storage, download, delete and reindex.
- **Durable ingestion** — `documents.State` is the queue (`Pending` → `Processing` → `Ready`/`Failed`).
  The worker claims rows with `FOR UPDATE SKIP LOCKED`, recovers stale leases, and retries failures.
- **Extraction and chunking** — PdfPig for PDF, Open XML for DOCX, direct reads for TXT/MD, and a
  bounded sentence-aware chunker with configurable overlap.
- **Vector index** — BGE-small embeddings through Text Embeddings Inference, Qdrant collection and
  payload-index bootstrap, ACL-filtered search, chunk upsert, payload ACL update and deletion.
- **Authoritative ACL recheck** — every retrieved chunk is rechecked against PostgreSQL document
  state and grants before it reaches the model. Revocations are effective immediately even if Qdrant
  is temporarily stale.
- **Transactional outbox** — ACL updates and deletes commit atomically with PostgreSQL changes and
  are applied to Qdrant by the worker with exponential backoff and leases.
- **Migrations** — a checked-in EF Core `InitialCreate` migration; CI verifies the model has not
  drifted.
- **Observability** — Serilog structured logs with correlation IDs, OpenTelemetry traces and metrics,
  Prometheus scraping from both the API and the worker, optional OTLP export, custom
  RAG/ingestion/outbox metrics, and Grafana provisioning with a dashboard.
- **Health and resilience** — liveness/readiness checks for PostgreSQL, Qdrant, embeddings and
  OpenCode; standard HTTP resilience handlers for embedding and Qdrant calls; safe Problem Details;
  request rate limits and upload limits.
- **Retrieval quality** — ACL-filtered hybrid vector/full-text search, reciprocal-rank fusion,
  a bounded BM25 reranker and a deterministic evaluation harness with a 50-case synthetic dataset,
  unit tests, integration tests, and security tests that exercise the real API through
  `WebApplicationFactory`.
- **Web UI** — a server-rendered Razor Pages application with Keycloak sign-in, document browsing and
  upload, ACL administration, and grounded chat with citations. The browser never receives Keycloak
  tokens; the UI keeps the authentication ticket server-side and calls the API with the user's bearer
  token.

## Repository layout

| Project | Responsibility |
| --- | --- |
| `src/KnowledgeAssistant.Domain` | Documents, grants, ACL evaluation, outbox message types. |
| `src/KnowledgeAssistant.Application` | Use cases, provider contracts, options, prompt builder, evaluation harness, telemetry instruments. |
| `src/KnowledgeAssistant.Infrastructure` | EF Core/PostgreSQL, Qdrant, storage, extraction, embedding, OpenCode, outbox, health, observability, migrations. |
| `src/KnowledgeAssistant.Api` | JWT auth, tenant scope, endpoints, rate limits, Problem Details, health and metrics endpoints. |
| `src/KnowledgeAssistant.Worker` | Durable ingestion and outbox hosted services. |
| `src/KnowledgeAssistant.Ui` | Razor Pages UI: OIDC sign-in, document browsing/upload, ACL admin, chat with citations. |
| `tests/*` | Unit, integration, security and evaluation tests. |
| `infrastructure/*` | Docker Compose, Keycloak demo realm, Prometheus, Grafana provisioning/dashboard. |

## Run locally

Prerequisite: Docker with Compose (Docker Desktop with Linux containers on Windows/macOS) and
PowerShell. The default launcher builds the application images and runs the whole stack in Compose,
so the host does not need the .NET SDK or OpenCode.

```powershell
.\run.ps1
```

This builds an API image that already contains the pinned OpenCode CLI, plus smaller worker and UI
images, and starts PostgreSQL, Qdrant, Keycloak (demo realm), embeddings, Prometheus, Grafana, the
API, the worker and the UI. The launcher waits for the application readiness probes before returning.

Optional settings:

```powershell
# Use a different free/local OpenCode model (the default is opencode/big-pickle).
.\run.ps1 -OpenCodeModel "your-free-local-model"

# Skip rebuilding the images when only configuration changed.
.\run.ps1 -SkipBuild

# Stop the stack but keep its volumes (documents, database, OpenCode data).
.\run.ps1 -Stop

# Stop the stack and delete all of its data volumes.
.\run.ps1 -Stop -RemoveVolumes
```

Copy `infrastructure/.env.example` to `infrastructure/.env` to override ports, passwords or the
default model. Never commit `infrastructure/.env`. The UI is published on
<http://localhost:3001>, the API on <http://localhost:5224>, the worker on
<http://localhost:5225>, Keycloak on <http://localhost:8080>, Prometheus on
<http://localhost:9090> and Grafana on <http://localhost:3000> (`admin` /
`local-development-only` by default).

The OpenCode CLI is installed from a pinned npm tarball and its SHA-512 integrity is verified during
the build. Only the API image contains it; the worker never calls the LLM. OpenCode's home directory
and the shared `data/documents` tree are named volumes, so uploads are visible to both hosts and
OpenCode state survives restarts.

### Host development mode

For fast iteration, `-Local` keeps the API and worker on the host and starts only the dependencies in
Compose. This mode requires the .NET 10 SDK, the EF CLI
(`dotnet tool install --global dotnet-ef --version 10.0.4` unless you pass `-SkipMigration`), and an
OpenCode installation on the host:

```powershell
.\run.ps1 -Local -OpenCodeModel "your-free-local-model"
```

Host logs are written under `data/run`. The launcher starts the API, worker and UI on the host, pins
`Storage__RootPath` to the absolute repository `data/documents` path so the API and worker share
uploads, and stores Data Protection keys under `data/keys`. `.\run.ps1 -Stop` stops the host processes;
add `-StopInfrastructure` to also stop the Compose dependencies.

### Manual Compose

```powershell
# Application images plus dependencies.
docker compose -f infrastructure/docker-compose.yml --profile app up -d --build

# Dependencies only (for host mode).
docker compose -f infrastructure/docker-compose.yml up -d
```

The API applies EF migrations at startup when `DATABASE_AUTO_MIGRATE=true` (the container default).
Pass `-SkipMigration` to the launcher, or set `DATABASE_AUTO_MIGRATE=false`, when applying migrations
separately.

## Web UI

Open <http://localhost:3001> and sign in through Keycloak. The UI is a separate ASP.NET Core Razor
Pages project (`src/KnowledgeAssistant.Ui`) so it needs no Node toolchain, has no CORS surface, and
keeps every Keycloak token on the server.

| Page | Purpose |
| --- | --- |
| `/` | Landing page when signed out; tenant statistics and shortcuts when signed in. |
| `/Chat` | Ask questions; answers render with outcome and clickable document sources. |
| `/Documents` | Browse readable documents, download originals, and (as an administrator) upload files. |
| `/Admin` | Administrator-only view of every document, ingestion failures, ACL grants, reindex and delete. |

The UI uses the public `knowledge-ui` Keycloak client with authorization-code flow and PKCE. The
authentication ticket (including access and refresh tokens) is stored server-side through
`ITicketStore`; the browser only holds an opaque session cookie. `TokenService` refreshes the access
token with the refresh token when it nears expiry, and a failed refresh clears the session and returns
the user to sign-in. Document downloads are proxied through the UI, so bearer tokens never reach
JavaScript.

The demo ticket store is the in-memory distributed cache, which makes the UI single-instance. Use a
shared distributed cache (for example Redis) and shared Data Protection keys before running multiple
UI replicas. Host mode persists keys under `data/keys`; Compose uses the `ui-keys` volume.

## Demo users and tokens

The imported realm defines these users (password equals the username, development only). Each has a
stable subject UUID so ACL grants can reference it directly.

| User | Groups | Role | Tenant | Subject |
| --- | --- | --- | --- | --- |
| `alice` | engineering | employee | tenant-a | `11111111-1111-1111-1111-111111111111` |
| `bob` | hr | employee | tenant-a | `22222222-2222-2222-2222-222222222222` |
| `carol` | finance | employee | tenant-a | `33333333-3333-3333-3333-333333333333` |
| `dave` | security | employee | tenant-a | `44444444-4444-4444-4444-444444444444` |
| `erin` | legal | employee | tenant-a | `55555555-5555-5555-5555-555555555555` |
| `frank` | operations | employee | tenant-a | `66666666-6666-6666-6666-666666666666` |
| `admin` | — | administrator + employee | tenant-a | `77777777-7777-7777-7777-777777777777` |
| `tenant-b-alice` | engineering | employee | tenant-b | `88888888-8888-8888-8888-888888888888` |

Get a token with the public development client:

```powershell
$body = @{
  client_id  = "knowledge-cli"
  username   = "alice"
  password   = "alice"
  grant_type = "password"
}
$token = (Invoke-RestMethod -Method Post `
  -Uri "http://localhost:8080/realms/aegis/protocol/openid-connect/token" `
  -Body $body).access_token
```

Upload a document as an administrator and grant it to the engineering group:

```powershell
$adminBody = @{ client_id = "knowledge-cli"; username = "admin"; password = "admin"; grant_type = "password" }
$adminToken = (Invoke-RestMethod -Method Post `
  -Uri "http://localhost:8080/realms/aegis/protocol/openid-connect/token" `
  -Body $adminBody).access_token

$uploaded = Invoke-RestMethod -Method Post -Uri "http://localhost:5224/api/documents" `
  -Headers @{ Authorization = "Bearer $adminToken" } `
  -Form @{ file = Get-Item ".\README.md"; department = "Engineering" }

Invoke-RestMethod -Method Put `
  -Uri "http://localhost:5224/api/admin/documents/$($uploaded.document.id)/permissions" `
  -Headers @{ Authorization = "Bearer $adminToken" } `
  -ContentType "application/json" `
  -Body '{"grants":[{"principalType":"Group","principalId":"engineering"}]}'
```

The worker processes the upload asynchronously; poll `GET /api/admin/documents` until the state is
`Ready`, then ask a question as `alice`:

```powershell
Invoke-RestMethod -Method Post -Uri "http://localhost:5224/api/chat/ask" `
  -Headers @{ Authorization = "Bearer $token" } `
  -ContentType "application/json" `
  -Body '{"question":"What does this document contain?"}'
```

## API routes

| Method | Route | Authorization |
| --- | --- | --- |
| `GET` | `/health/live` | anonymous |
| `GET` | `/health/ready` | anonymous |
| `GET` | `/metrics` | anonymous (restrict at the ingress in production) |
| `GET` | `/api/documents` | employee / administrator |
| `GET` | `/api/documents/{id}` | employee / administrator |
| `GET` | `/api/documents/{id}/download` | employee / administrator |
| `POST` | `/api/documents` | administrator (multipart: `file`, `department`) |
| `DELETE` | `/api/documents/{id}` | administrator |
| `POST` | `/api/chat/ask` | employee / administrator |
| `GET` | `/api/admin/documents` | administrator |
| `GET` | `/api/admin/documents/{id}/permissions` | administrator |
| `PUT` | `/api/admin/documents/{id}/permissions` | administrator |
| `POST` | `/api/admin/documents/{id}/reindex` | administrator |
| `GET` | `/api/admin/users` | administrator (ACL principals in use) |

`GET /api/admin/users` lists principals referenced by ACLs; Keycloak remains the identity source of
truth. Grant user principals with the Keycloak `sub` UUID, not the username.

## Security model

- Identity is derived only from validated claims. The API validates issuer, audience, signature,
  lifetime and requires a `tenant_id` claim.
- ACL grants are explicit read grants for a user subject, a Keycloak group, or a role. Administrators
  are tenant-wide but never cross-tenant.
- Qdrant applies a mandatory tenant filter plus an ACL OR predicate before returning payloads.
- The application rechecks every candidate chunk against PostgreSQL document state and grants. A
  stale or compromised vector payload cannot authorize a passage.
- Prompts treat retrieved text as untrusted evidence. No document, prompt, answer, token or provider
  credential is logged.
- The UI authenticates with authorization-code + PKCE, stores tokens server-side, calls the API with
  the user's bearer token, and never authorizes actions from browser-supplied tenant or user IDs.
- Uploads are type- and size-limited; storage keys are tenant-scoped and path traversal is rejected.
- Rate limits are applied per tenant/subject for chat and upload.

See `docs/security.md` for the full threat model and production checklist.

## Configuration

The API and worker share these sections; the UI adds `Ui` and `DataProtection`:

| Section | Purpose |
| --- | --- |
| `Authentication` | Keycloak authority, audience, optional internal `MetadataAddress`/`ValidIssuer`, and `RequireHttpsMetadata` (API only). |
| `ConnectionStrings:Knowledge` | PostgreSQL connection string. |
| `Database:AutoMigrate` | Apply migrations at startup (development convenience). |
| `Ingestion` | File size, chunk size/overlap, embedding concurrency, attempts, lease, allowed extensions. |
| `Retrieval` | Default/max result count, hybrid search, BM25 reranking, candidate bounds, RRF/rerank weights and prompt version. |
| `OpenCode` | Auto-resolved executable, model, JSON/text format, log level, no-color, working directory, timeout, concurrency, output limit, prompt version. |
| `Storage:RootPath` | Shared document root (relative to each host's content root or absolute). |
| `Qdrant` | Base URL, collection name, vector size, optional API key. |
| `Embedding` | TEI base URL, model id, dimensions, query instruction. |
| `Worker` | Poll interval, ingestion batch size, outbox batch size/attempts, operational metrics URL. |
| `Telemetry` | Sampling ratio and optional OTLP endpoint. |
| `Serilog` | Structured log levels and overrides. |
| `Ui` | Keycloak authority, optional internal `MetadataAddress`, client id, HTTPS metadata requirement and API base URL. |
| `DataProtection:KeysPath` | Directory for persisted Data Protection keys (host mode and containers). |

## Evaluation

The evaluation harness lives in `src/KnowledgeAssistant.Application/Evaluation.cs`. It computes
candidate recall, final-context precision/recall, MRR, nDCG, faithfulness, answer relevance,
abstention accuracy and security violations, and fails when configured thresholds are not met.

`tests/KnowledgeAssistant.EvaluationTests` runs a deterministic 50-case dataset (37 answerable,
8 forbidden/ACL probes, 5 unanswerable) against a synthetic corpus. The pipeline deliberately returns
the best-matching document **before** ACL filtering, so a regression that leaks unauthorized content
is detected. See `docs/evaluation.md` for the live evaluation procedure.

## Tests

```powershell
dotnet test EnterpriseKnowledgeAssistant.sln -c Release
```

| Suite | Focus |
| --- | --- |
| `KnowledgeAssistant.UnitTests` | ACL evaluation, chunking, prompt versions, evaluation metrics, management service, UI grant-line parsing. |
| `KnowledgeAssistant.IntegrationTests` | Upload → claim → ingest → ready, failure/requeue, dedupe, deletion, local storage traversal, PDF/DOCX/TXT/MD extraction, outbox dispatch. |
| `KnowledgeAssistant.SecurityTests` | End-to-end API tests for tenant isolation, ACL enforcement, revocation, admin-only routes, user-supplied ID bypass attempts, download parity. |
| `KnowledgeAssistant.EvaluationTests` | 50-case deterministic evaluation and security gate. |

## Production notes

This is a working reference implementation, not a turnkey production deployment. Before handling
confidential documents:

- Use HTTPS and a managed secret store; never use the local Compose credentials.
- Restrict `/metrics` and health endpoints at the ingress.
- Use a distributed rate-limit store when running multiple API replicas.
- Set `Telemetry:SamplingRatio` below 1.0 if traces may include sensitive metadata.
- Configure backups, PostgreSQL least-privilege roles, Qdrant API keys and network policies.
- Replace the UI's in-memory ticket store with a shared distributed cache and protect Data Protection
  keys (Keycloak tokens are stored inside the authentication ticket). Configure a confidential client
  or mutual TLS if the environment requires it.
- Run migrations as a controlled deployment step, not automatically in production.
- Verify the OpenCode command contract and selected model/provider terms.
- Extend the evaluation corpus with real, sanitized tenant documents and run it in CI or a staging
  job before promoting prompt or model changes.
