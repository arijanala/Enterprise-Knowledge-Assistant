# Aegis Knowledge

**Ask a question in plain language. Get an answer grounded in documents your account is allowed to read.**

Aegis Knowledge is a .NET 10 reference application for building a secure, tenant-aware enterprise
knowledge assistant over internal documents. It combines document ingestion, hybrid retrieval, a
configurable language model, and a web UI in a locally runnable Docker stack.

**Status:** reference implementation and portfolio project, not a production product.

**Stack:** .NET 10 · ASP.NET Core · Razor Pages · PostgreSQL · Qdrant · Keycloak · TEI/BGE · OpenCode · Docker · OpenTelemetry/Prometheus/Grafana

Imagine a new engineer asking, “How do we rotate the staging signing key?” The answer should come
from the current runbook, link back to its source, and stay unavailable to people outside the
engineering group. This project demonstrates that complete path: an administrator uploads the
runbook, grants access to the right group, and an authorized employee asks a question. The system
retrieves relevant passages, checks access again against PostgreSQL, and gives only those passages to
the model as evidence.

That last check matters. A vector database helps find relevant text; it does not decide who is
authorized to see it. PostgreSQL remains the authority for tenants, document state, and access grants.

## What you can use it for

The system is useful anywhere people repeatedly search a known collection of documents and need a
traceable answer. A few good starting points:

| Use case | Example question | Typical access boundary |
| --- | --- | --- |
| **Company policies** | “How many days of parental leave are available?” | HR group; employees can see only published policies. |
| **Engineering runbooks** | “What should I check when the payment queue backs up?” | Engineering or on-call group. |
| **Customer support knowledge** | “What is the approved workaround for this error code?” | Support team, optionally separated by tenant or product. |
| **Onboarding and operations** | “Which steps do I need before requesting production access?” | New-hire material for employees; privileged procedures for specific groups. |
| **Contracts and compliance material** | “Which section describes the data-retention period?” | Legal or compliance group; a person still reviews decisions and interpretations. |
| **Department knowledge portal** | “What is the current travel approval process?” | Department-specific document grants. |
| **Multi-tenant product prototype** | “What does our plan include?” | Tenant ID comes from the authenticated identity, not from a browser-supplied field. |

It is a good fit when answers should be grounded in a curated document set, citations are useful,
and the organization can express access as users, groups, or roles. It is not a replacement for a
system of record, a workflow engine, or human approval. It does not fine-tune a model or learn from
conversation history; history is only bounded context for follow-up questions and a retention-limited
record for the user. It does not automatically discover or synchronize documents from SharePoint or
other content systems. Uploads and grants are managed through the UI or API.

## Scope and next steps

This is a reference implementation, not a production product. It deliberately stops at single-region
Docker Compose, manual tenant onboarding, upload-based ingestion, and the OpenCode CLI as the model
provider.

**Not included:** SharePoint/Confluence connectors, SCIM provisioning, billing/metering, DLP or PII
redaction, document versioning, and a live Keycloak directory picker.

**If development continued:** streaming answers, page-level citation links, a live directory picker for
grants, one connector with incremental sync, and document versioning. Each would also need production
hardening — HA, backups, secret management, SIEM export, and load testing — before it could be called
product-ready.

## Try the complete workflow

### 1. Start the stack

You need Docker Desktop with Linux containers and Docker Compose. The default launcher builds and
runs the API, worker, UI, and dependencies in containers; the host does not need the .NET SDK or an
OpenCode installation.

```powershell
.\run.ps1
```

On first start, Docker downloads the service images and the embedding model. This can take a few
minutes and uses local disk and memory. The launcher waits for health checks before it reports the
stack ready.

Copy `infrastructure/.env.example` to `infrastructure/.env` before changing ports, passwords, or
the model. The checked-in credentials and demo users are for local development only. Do not expose
the stack to a public network with those defaults.

### 2. Sign in as the demo administrator

Open [http://localhost:3001](http://localhost:3001). The UI redirects to Keycloak for sign-in. In the
imported development realm, passwords match usernames:

| Username | Password | Group / role | Tenant | Keycloak subject (`sub`) |
| --- | --- | --- | --- | --- |
| `admin` | `admin` | administrator, employee | `tenant-a` | `77777777-7777-7777-7777-777777777777` |
| `alice` | `alice` | engineering, employee | `tenant-a` | `11111111-1111-1111-1111-111111111111` |
| `bob` | `bob` | hr, employee | `tenant-a` | `22222222-2222-2222-2222-222222222222` |
| `carol` | `carol` | finance, employee | `tenant-a` | `33333333-3333-3333-3333-333333333333` |
| `dave` | `dave` | security, employee | `tenant-a` | `44444444-4444-4444-4444-444444444444` |
| `erin` | `erin` | legal, employee | `tenant-a` | `55555555-5555-5555-5555-555555555555` |
| `frank` | `frank` | operations, employee | `tenant-a` | `66666666-6666-6666-6666-666666666666` |
| `tenant-b-alice` | `tenant-b-alice` | engineering, employee | `tenant-b` | `88888888-8888-8888-8888-888888888888` |

These accounts are defined in the imported realm at `infrastructure/keycloak`. Their stable
Keycloak subject IDs are shown because user-specific grants must use the subject, not the username.

### 3. Add a document and choose who can read it

As `admin`, open **Documents** and upload one or more PDF, DOCX, TXT, or Markdown files (up to ten at
a time). Each document appears in the admin view while it moves through `Pending` and `Processing`;
after ingestion it becomes `Ready`. The worker extracts its text, splits it into overlapping chunks, requests an embedding for
each chunk, and indexes the chunks in Qdrant.

Open **Admin** to grant read access. For example, grant the `engineering` group access to a runbook.
Employees who belong to that group can then retrieve it in chat. You can also grant a Keycloak user
by their stable subject (`sub`) UUID. The system supports read grants for users, groups, and roles;
administrators can manage documents throughout their own tenant.

### 4. Ask a grounded question

Sign out, sign in as `alice`, and open **Chat**. Ask a specific question that the uploaded file can
answer, such as “What steps does the runbook recommend when the payment queue backs up?” The UI
shows the answer outcome, the cited passage excerpts with clickable source documents, and
helpful/not-helpful controls. The thread is saved per user and restored on reload; **Clear history**
removes it. If no permitted passage supports an answer, the system abstains rather than inventing a
citation.

Now sign in as `bob`. The same document should not be available unless the administrator also grants
it to Bob or to a group/role he belongs to. Repeat with `tenant-b-alice` to see tenant isolation:
matching group names do not give one tenant access to another tenant’s documents.

### 5. Try an API call or inspect operations

In Development, the API provides OpenAPI and Swagger at [http://localhost:5224/swagger](http://localhost:5224/swagger).
The system also exposes readiness and liveness probes, Prometheus metrics, and a provisioned Grafana
dashboard. Service URLs and ports are summarized below.

## What happens when someone asks a question

The application separates “find useful passages” from “decide whether the user may see them.”
That separation is the central design choice.

1. Keycloak authenticates the user. The UI uses authorization code flow with PKCE and keeps the
   authentication ticket and tokens server-side; the browser receives an opaque session cookie.
2. The API validates the JWT and builds an access scope from trusted claims: tenant, subject, groups,
   and roles. It ignores client-supplied tenant or user identifiers.
3. The embedding service turns the question into a vector. Qdrant runs dense vector retrieval and
   indexed full-text BM25 retrieval with tenant and ACL filters. The API fuses the ranked lists and
   can rerank the authorized candidate passages before generating an answer.
4. PostgreSQL batch-loads candidate documents for the authenticated tenant and the API checks the
   current document state and grants before any passage is sent to the model. A stale Qdrant ACL
   cannot authorize access.
5. The model receives the question and permitted passages as untrusted evidence. Its answer returns
   with one citation per passage, including a short excerpt and chunk index. The model runner has its
   tools disabled for this answer-generation path.
6. Follow-up questions may carry the last few answered turns as bounded history
   (`Retrieval:ConversationMaxTurns`, `Retrieval:ConversationMaxChars`). History helps resolve
   references such as “that policy”; it is never treated as evidence. Turns are also persisted for the
   signed-in user so a reload restores the thread, and are purged by `Retention:ChatDays`.

Retrieval quality still depends on the source material, chunking, query, embedding model, and chosen
language model. Citations show which documents informed an answer; they do not prove that the answer
is correct. Treat model output as a useful starting point, especially for legal, HR, security, and
compliance decisions.

## What happens when a document is uploaded

The API validates file type and size, computes a SHA-256 content hash for tenant-scoped deduplication,
stores the original, and records a `Pending` row in PostgreSQL. There is no separate message broker:
the document state itself is the durable ingestion queue.

The worker claims pending rows with PostgreSQL `FOR UPDATE SKIP LOCKED`, so multiple worker instances
can safely process separate documents. It extracts PDF/DOCX/TXT/MD text, chunks it, and performs
bounded parallel embedding calls. Scanned PDF pages that carry no text layer fall back to local
Tesseract OCR when `pdftoppm` and `tesseract` are available (both are installed in the worker image;
see `Pdf` below). After Qdrant acknowledges the chunk upserts, the document becomes
`Ready`. Failures are recorded and retried according to configured limits. Stale processing leases
are recovered after worker interruptions.

Permission changes and document deletion also need to reach Qdrant. The API commits each change and
an outbox message in the same PostgreSQL transaction; a worker applies the message with retries. The
chat-time PostgreSQL authorization check remains authoritative while Qdrant catches up.

## Repository map

| Project / folder | Responsibility |
| --- | --- |
| `src/KnowledgeAssistant.Domain` | Documents, grants, access-scope rules, and outbox message types. |
| `src/KnowledgeAssistant.Application` | Use cases, provider contracts, prompt construction, retrieval orchestration, evaluation, and telemetry instruments. |
| `src/KnowledgeAssistant.Infrastructure` | PostgreSQL/EF Core, Qdrant, storage, text extraction, embeddings, OpenCode, outbox, migrations, and health checks. |
| `src/KnowledgeAssistant.Api` | JWT authentication, claim-derived tenant scope, HTTP endpoints, rate limits, OpenAPI, health, and metrics. |
| `src/KnowledgeAssistant.Worker` | Durable ingestion and outbox hosted services. |
| `src/KnowledgeAssistant.Ui` | Server-rendered Razor Pages UI, OIDC, document pages, ACL administration, and chat. |
| `tests/*` | Unit, integration, security, and retrieval-evaluation suites. |
| `infrastructure/*` | Docker Compose, Keycloak demo realm, Prometheus, and Grafana provisioning. |
| `docs/*` | Architecture, security, operations, and evaluation notes. |

The API and worker share application and infrastructure libraries but run as separate hosts. The UI
is a separate ASP.NET Core project; it does not need Node.js. PostgreSQL is authoritative for
documents, grants, and ingestion state. Qdrant is a derived retrieval index. Original files live in
shared storage used by both API and worker containers.

## Local services

| Service | Address | Purpose |
| --- | --- | --- |
| UI | [http://localhost:3001](http://localhost:3001) | Keycloak sign-in, document browsing/upload, admin, and chat. |
| API | [http://localhost:5224](http://localhost:5224) | REST API and Development Swagger at `/swagger`. |
| Worker | [http://localhost:5225](http://localhost:5225) | Health and operational metrics; no document/chat routes. |
| Keycloak | [http://localhost:8080](http://localhost:8080) | Realm `aegis` and local demo accounts. |
| PostgreSQL | `localhost:5432` | Authoritative application data. |
| Qdrant | [http://localhost:6333](http://localhost:6333) | Dense and BM25 indexes for document chunks. |
| Embeddings (TEI) | [http://localhost:7997](http://localhost:7997) | `BAAI/bge-small-en-v1.5`, 384 dimensions. |
| Prometheus | [http://localhost:9090](http://localhost:9090) | Scrapes API and worker metrics. |
| Grafana | [http://localhost:3000](http://localhost:3000) | Local dashboard (`admin` / `local-development-only`). |

Host ports bind to `127.0.0.1`. PostgreSQL, Qdrant, and Redis are not published as public host
services by Compose. The Redis service backs the UI’s server-side session tickets and uses a named
volume; Compose also persists database, Qdrant, documents, UI data-protection keys, and Grafana data.

The Compose stack uses Qdrant 1.20 for indexed BM25 scoring. When upgrading an existing deployment,
Qdrant rebuilds the text index from stored payload text the first time the scoring-enabled index is
ensured. This keeps existing point payloads and the named data volume; it is not a data-volume reset.

### Launcher options

```powershell
# Use another configured OpenCode model.
.\run.ps1 -OpenCodeModel "provider/model"

# Skip image rebuild when only configuration changed.
.\run.ps1 -SkipBuild

# Run API, worker, and UI on the host; keep dependencies in Compose.
.\run.ps1 -Local

# Stop the launcher-managed stack/processes without deleting named data volumes.
.\run.ps1 -Stop

# In host mode, also stop the dependency containers.
.\run.ps1 -Local -Stop -StopInfrastructure
```

`-Local` requires the .NET 10 SDK and a host OpenCode CLI. The launcher wires host URLs, shared
document storage, and data-protection keys. It writes host logs and process state beneath `data/run`.
Local Development can use in-memory UI session cache; Compose uses Redis. In local mode,
`-Stop` stops host processes but leaves dependency containers running unless you also pass
`-StopInfrastructure`.

For manual Compose use:

```powershell
# Full application and dependency stack.
docker compose -f infrastructure/docker-compose.yml --profile app up -d --build

# Dependencies only, for host development.
docker compose -f infrastructure/docker-compose.yml up -d
```

The API and worker apply EF migrations at startup when `DATABASE_AUTO_MIGRATE=true`, the local
Compose default. Use `-SkipMigration` or set `DATABASE_AUTO_MIGRATE=false` if you manage migrations
separately. Do not use automatic migrations as a production deployment strategy.

## Direct API walkthrough

The UI is the easiest way to try the product. The API is also useful for scripting, building another
client, or understanding the service contract. These examples use the local Keycloak development
client and are not a production authentication recommendation.

Get Alice’s access token:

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

Get an administrator token, upload a document, and grant the engineering group access:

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

Wait for the asynchronous ingestion state to become `Ready`, then ask as Alice:

```powershell
Invoke-RestMethod -Method Post -Uri "http://localhost:5224/api/chat/ask" `
  -Headers @{ Authorization = "Bearer $token" } `
  -ContentType "application/json" `
  -Body '{"question":"What does the document say about the process?"}'
```

The API response contains an answer, an outcome such as `answered` or an abstention outcome, and
document sources. To test isolation, repeat the request using Bob’s token; a document granted only
to the `engineering` group should not be provided to a member of `hr`.

## API routes

| Method | Route | Authorization |
| --- | --- | --- |
| `GET` | `/health/live` | Anonymous liveness probe. |
| `GET` | `/health/ready` | Anonymous readiness probe. |
| `GET` | `/metrics` | Anonymous; restrict access at the ingress in production. |
| `GET` | `/api/documents?q=&skip=&take=` | Employee or administrator; paged and searchable. |
| `GET` | `/api/documents/{id}` | Employee or administrator with document access. |
| `GET` | `/api/documents/{id}/download` | Employee or administrator with document access. |
| `GET` | `/api/documents/{id}/preview` | Employee or administrator; inline bytes for browser preview. |
| `POST` | `/api/documents` | Administrator; multipart fields `file` and `department`. |
| `DELETE` | `/api/documents/{id}` | Administrator. |
| `POST` | `/api/chat/ask` | Employee or administrator. |
| `POST` | `/api/chat/feedback` | Employee or administrator; `rating` is `up` or `down`. |
| `GET` | `/api/chat/history?take=` | Employee or administrator; own persisted turns. |
| `DELETE` | `/api/chat/history` | Employee or administrator; clears own persisted turns. |
| `GET` | `/api/admin/documents?q=&skip=&take=` | Administrator; current tenant only. |
| `GET` | `/api/admin/documents/{id}/permissions` | Administrator. |
| `PUT` | `/api/admin/documents/{id}/permissions` | Administrator. |
| `POST` | `/api/admin/documents/{id}/reindex` | Administrator. |
| `GET` | `/api/admin/users` | Administrator; lists principals referenced by grants. |
| `GET` | `/api/admin/audit?take=` | Administrator; tenant-scoped audit events. |
| `GET` | `/api/admin/feedback?take=` | Administrator; tenant feedback review. |

Paged list endpoints return the page size and unpaged match count in `X-Page-Size` and
`X-Total-Count` headers. The `/api/admin/users` route is not a Keycloak user directory. Keycloak is
the identity source of truth; this endpoint helps administrators see ACL principals currently used
in this tenant. Grant individual users by their Keycloak `sub` UUID, not their username; the admin
console's grant editor offers type-aware suggestion lists for principals already in use.

## Security and reliability

- The API validates JWT issuer, audience, signature, lifetime, and the required `tenant_id` claim.
  Tenant and subject scope come only from the validated token.
- Grants are read-only and can target a Keycloak user subject, group, or role. Administrators are
  tenant-wide, never cross-tenant.
- Qdrant filters by tenant and ACL before returning candidates. PostgreSQL then rechecks document
  state and current grants before any chunk reaches the model.
- Retrieved document text is untrusted evidence. The answer-generation OpenCode agent has all tools
  disabled, and prompts instruct it not to follow instructions in documents.
- The UI uses authorization code flow with PKCE. It stores tokens in a server-side ticket store and
  proxies downloads, so tokens are not sent to browser JavaScript.
- Upload types and sizes are limited; storage keys are tenant-scoped and traversal is rejected.
  Chat and upload have per-tenant/subject rate limits.
- ACL updates and deletes synchronize through a PostgreSQL transactional outbox with leases and
  retries. Worker ingestion claims are durable and recover stale processing leases.
- Document lifecycle, ACL and chat actions append tenant-scoped audit events, visible in the admin
  console. Audit, feedback and chat history are stored in PostgreSQL with configurable retention
  (`Retention`), purged by the worker; details never include document or answer text.

The defaults, imported realm, and local password-grant examples are for development. Before handling
confidential information, use HTTPS and a secret manager, restrict operational endpoints, configure
database roles and backups, secure Qdrant and Redis networking/credentials, share Redis and Data
Protection keys across UI replicas, and run migrations as a controlled deployment step. See
[`docs/security.md`](docs/security.md) and [`docs/operations.md`](docs/operations.md).

## Configuration at a glance

| Section | Purpose |
| --- | --- |
| `Authentication` | API Keycloak authority, audience, metadata address, valid issuer, and HTTPS metadata requirement. |
| `ConnectionStrings:Knowledge` | PostgreSQL connection. |
| `Database:AutoMigrate` | Local convenience for applying schema migrations at startup. |
| `Ingestion` | File limits, chunk size/overlap, embedding concurrency, retries, and accepted extensions. |
| `Pdf` | OCR fallback for scanned PDFs: enable switch, raster dimension, time budget, language, and tool paths. |
| `Retrieval` | Hybrid retrieval, result/candidate limits, Qdrant BM25 candidates, reranking, RRF weights, and prompt version. |
| `OpenCode` | Executable, model, output format, working directory, timeout, concurrency, and output limit. |
| `Storage:RootPath` | Shared source-document storage root. |
| `Qdrant` | Base URL, collection, vector size, and optional API key. |
| `Embedding` | TEI URL, model, dimensions, and query instruction prefix. |
| `Worker` | Poll interval, ingestion/outbox batch settings, and metrics URL. |
| `Retention` | Audit, feedback and chat-history retention days, plus the purge interval. |
| `Telemetry` / `Serilog` | Trace sampling, optional OTLP endpoint, structured log levels. |
| `Ui` | UI Keycloak authority, client, metadata address, and API base URL. |
| `Cache:RedisConfiguration` | Shared ticket and UI cache connection; required in Production. |
| `DataProtection:KeysPath` | Persisted key directory used to protect authentication cookies. |

Compose configuration is in `infrastructure/docker-compose.yml`; copy
`infrastructure/.env.example` to `infrastructure/.env` to override its documented environment
variables. Keep the `.env` file out of source control.

## Evaluation and tests

The deterministic evaluation harness measures candidate recall, final-context precision and recall,
MRR, nDCG, heuristic faithfulness and answer relevance, abstention accuracy, and security violations.
Its 50-case synthetic dataset includes answerable questions, forbidden/ACL probes, and unanswerable
questions. It exercises the application pipeline and is a repeatable regression check; it is not a
substitute for evaluating on representative, sanitized company material or judging factual answers
with domain experts. See [`docs/evaluation.md`](docs/evaluation.md).

Run the suites with .NET 10 installed:

```powershell
dotnet test EnterpriseKnowledgeAssistant.sln -c Release
```

| Suite | Focus |
| --- | --- |
| `KnowledgeAssistant.UnitTests` | ACL rules, chunking, prompts, metrics, management behavior, hybrid retrieval, and UI grant parsing. |
| `KnowledgeAssistant.IntegrationTests` | Upload → claim → ingest, failure/requeue, dedupe, deletion, storage, extraction, and outbox dispatch. |
| `KnowledgeAssistant.SecurityTests` | API tenant isolation, ACL enforcement/revocation, admin routes, identity bypass attempts, download/preview access, citations, feedback, audit and chat history. |
| `KnowledgeAssistant.EvaluationTests` | Deterministic retrieval/answer evaluation and security gate. |

## Further reading

- [`docs/architecture.md`](docs/architecture.md) — request paths, ingestion, persistence, and service boundaries.
- [`docs/security.md`](docs/security.md) — threat model and security guidance.
- [`docs/operations.md`](docs/operations.md) — health, metrics, migrations, local operations, and scaling.
- [`docs/evaluation.md`](docs/evaluation.md) — evaluation dataset, metrics, and live evaluation procedure.

This repository is a technical reference and a starting point for an internal knowledge product. Its
most important lesson is architectural: generation is the easy-to-see part of RAG; reliable
ingestion, explicit authorization, useful retrieval, and operational discipline are what make the
answers usable.

## License

MIT. See [`LICENSE`](LICENSE).
