# Aegis Knowledge

Secure, tenant-aware retrieval-augmented generation (RAG) for .NET 10. The backend is a modular
monolith (API) plus a separate ingestion/outbox worker. PostgreSQL is authoritative for documents,
ACLs and ingestion state; Qdrant is a filtered index; Keycloak issues identity; BGE-small provides
embeddings; OpenCode runs a configurable free/local model.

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
- **Evaluation and tests** — a deterministic evaluation harness with a 50-case synthetic dataset,
  unit tests, integration tests, and security tests that exercise the real API through
  `WebApplicationFactory`.

## Repository layout

| Project | Responsibility |
| --- | --- |
| `src/KnowledgeAssistant.Domain` | Documents, grants, ACL evaluation, outbox message types. |
| `src/KnowledgeAssistant.Application` | Use cases, provider contracts, options, prompt builder, evaluation harness, telemetry instruments. |
| `src/KnowledgeAssistant.Infrastructure` | EF Core/PostgreSQL, Qdrant, storage, extraction, embedding, OpenCode, outbox, health, observability, migrations. |
| `src/KnowledgeAssistant.Api` | JWT auth, tenant scope, endpoints, rate limits, Problem Details, health and metrics endpoints. |
| `src/KnowledgeAssistant.Worker` | Durable ingestion and outbox hosted services. |
| `tests/*` | Unit, integration, security and evaluation tests. |
| `infrastructure/*` | Docker Compose, Keycloak demo realm, Prometheus, Grafana provisioning/dashboard. |

## Run locally

Prerequisites: .NET 10 SDK, Docker Compose, and OpenCode with a free/local model.

The PowerShell launcher starts the dependencies, waits for PostgreSQL/Qdrant/embeddings, builds Release, applies EF migrations, and starts the API and worker in the background. Configure OpenCode first, then run:

```powershell
.\run.ps1 -OpenCodeModel "your-free-local-model"
```

Logs are written under `data/run`. Stop the API and worker with `.\run.ps1 -Stop`; stop them and the Compose services with `.\run.ps1 -Stop -StopInfrastructure`. The launcher requires the `dotnet-ef` global tool (`dotnet tool install --global dotnet-ef --version 10.0.4`) unless you pass `-SkipMigration`.

To run dependencies manually instead:

1. Start dependencies:

   ```powershell
   docker compose -f infrastructure/docker-compose.yml up -d
   ```

   This starts PostgreSQL, Qdrant, Keycloak (demo realm), embeddings, Prometheus and Grafana.
   Local credentials are for development only.

2. Apply the database migration (or set `Database:AutoMigrate=true` for a disposable environment):

   ```powershell
   dotnet tool install --global dotnet-ef --version 10.0.4
   dotnet ef database update --project src/KnowledgeAssistant.Infrastructure `
     --startup-project src/KnowledgeAssistant.Infrastructure
   ```

3. Select a free/local OpenCode model. Set `OpenCode:Model` (and `OpenCode:Executable` if it is not
   on `PATH`) in `src/KnowledgeAssistant.Api/appsettings.Development.json` or with an environment
   variable:

   ```powershell
   $env:OpenCode__Model = "your-free-local-model"
   ```

4. Run the API and worker (two terminals):

   ```powershell
   dotnet run --project src/KnowledgeAssistant.Api
   dotnet run --project src/KnowledgeAssistant.Worker
   ```

   The API listens on `http://localhost:5224` and the worker's operational endpoint on
   `http://localhost:5225` (`/metrics`, `/health/live`, `/health/ready`). Both hosts resolve the
   relative `Storage:RootPath` (`../../data/documents`) against their project directory, so they
   share the repository-level `data/documents` directory. In containers or multi-host deployments,
   set `Storage__RootPath` to the same absolute path or shared volume in both hosts.

5. Open the local services:

   - API: <http://localhost:5224>
   - Keycloak: <http://localhost:8080> (`admin` / `local-development-only`)
   - Prometheus: <http://localhost:9090>
   - Grafana: <http://localhost:3000> (`admin` / `local-development-only`)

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
- Uploads are type- and size-limited; storage keys are tenant-scoped and path traversal is rejected.
- Rate limits are applied per tenant/subject for chat and upload.

See `docs/security.md` for the full threat model and production checklist.

## Configuration

The main sections are shared by both hosts and bound by `AddKnowledgeInfrastructure`:

| Section | Purpose |
| --- | --- |
| `Authentication` | Keycloak authority and audience (API only). |
| `ConnectionStrings:Knowledge` | PostgreSQL connection string. |
| `Database:AutoMigrate` | Apply migrations at startup (development convenience). |
| `Ingestion` | File size, chunk size/overlap, embedding concurrency, attempts, lease, allowed extensions. |
| `Retrieval` | Default/max result count and prompt version. |
| `OpenCode` | Executable, model, timeout, concurrency, output limit, prompt version. |
| `Storage:RootPath` | Shared document root (relative to each host's content root or absolute). |
| `Qdrant` | Base URL, collection name, vector size, optional API key. |
| `Embedding` | TEI base URL, model id, dimensions, query instruction. |
| `Worker` | Poll interval, ingestion batch size, outbox batch size/attempts, operational metrics URL. |
| `Telemetry` | Sampling ratio and optional OTLP endpoint. |
| `Serilog` | Structured log levels and overrides. |

## Evaluation

The evaluation harness lives in `src/KnowledgeAssistant.Application/Evaluation.cs`. It computes
retrieval precision, context recall, faithfulness, answer relevance, abstention accuracy and security
violations, and fails when configured thresholds are not met.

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
| `KnowledgeAssistant.UnitTests` | ACL evaluation, chunking, prompt versions, evaluation metrics, management service. |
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
- Run migrations as a controlled deployment step, not automatically in production.
- Verify the OpenCode command contract and selected model/provider terms.
- Extend the evaluation corpus with real, sanitized tenant documents and run it in CI or a staging
  job before promoting prompt or model changes.
