# Operations

## Local dependencies

```powershell
docker compose -f infrastructure/docker-compose.yml up -d
```

| Service | URL | Notes |
| --- | --- | --- |
| PostgreSQL | `localhost:5432` | `knowledge` / `knowledge` / `local-development-only` |
| Qdrant | `http://localhost:6333` | collection `knowledge-chunks` bootstrapped at API startup |
| Keycloak | `http://localhost:8080` | realm `aegis`, `admin` / `local-development-only` |
| Embeddings (TEI) | `http://localhost:7997` | `BAAI/bge-small-en-v1.5` |
| Prometheus | `http://localhost:9090` | scrapes `host.docker.internal:5224/metrics` |
| Grafana | `http://localhost:3000` | `admin` / `local-development-only` |

Prometheus uses `extra_hosts: host.docker.internal:host-gateway` so it can reach the host API on
Linux as well as Docker Desktop. If the API runs on another port, update
`infrastructure/prometheus/prometheus.yml`.

## Migrations

```powershell
dotnet tool install --global dotnet-ef --version 10.0.4
dotnet ef database update --project src/KnowledgeAssistant.Infrastructure `
  --startup-project src/KnowledgeAssistant.Infrastructure
```

`Database:AutoMigrate=true` applies migrations at startup for disposable environments only. CI runs
`dotnet ef migrations has-pending-model-changes` to catch model drift.

## Running the hosts

```powershell
dotnet run --project src/KnowledgeAssistant.Api
dotnet run --project src/KnowledgeAssistant.Worker
```

Both resolve the relative `Storage:RootPath` (`../../data/documents`) against their project
directory, so they share the repository-level `data/documents` folder. In containers or multi-host
deployments set `Storage__RootPath` to the same absolute path or shared volume in both hosts.

Set `OpenCode__Model` (and optionally `OpenCode__Executable`) to a genuinely free/local model.

## Health and readiness

Both hosts expose the same probes:

- `GET /health/live` — process liveness.
- `GET /health/ready` — PostgreSQL, Qdrant, embedding service, and OpenCode executable/model.

The API serves them on `http://localhost:5224`; the worker serves them, plus `/metrics`, on
`http://localhost:5225` (configurable with `Worker:MetricsUrl`). The worker exposes only these
operational endpoints, never documents or chat.

Readiness checks have bounded timeouts (PostgreSQL/Qdrant/OpenCode 5s, embeddings 15s) so a slow
dependency cannot hang a probe indefinitely. Qdrant initialization failure is logged and leaves
readiness unhealthy until Qdrant is reachable.

## Metrics and dashboards

`GET /metrics` exposes OpenTelemetry metrics in Prometheus format on both hosts (API `5224`, worker
`5225`). Prometheus scrapes both as `knowledge-api` and `knowledge-worker`. Grafana provisioning
lives in `infrastructure/grafana/provisioning` and the dashboard in
`infrastructure/grafana/dashboards/aegis-knowledge.json`.

The dashboard covers RAG requests by outcome, end-to-end latency p95, ACL recheck rejections,
failed ingestions, ingestion/outbox throughput, generation/retrieval/embedding latency, authorized
chunks, and HTTP status/latency.

Suggested alerts:

- `rag.security_rejections` rising unexpectedly (possible stale ACL sync or attack).
- Ingestion failure rate above a small threshold for 15 minutes.
- Outbox failures sustained for 10 minutes (Qdrant sync is behind).
- Readiness failing for any dependency.
- RAG p95 latency or generation p95 latency above the tenant SLO.

## Resilience

Embedding and Qdrant HTTP clients use `Microsoft.Extensions.Http.Resilience` standard handlers with
bounded retries, attempt/total timeouts, and circuit breakers. LLM calls are **not** blindly retried;
the OpenCode client enforces a timeout, concurrency limit, and output size cap.

## Logging

Serilog structured logs include correlation IDs and dependency durations. Do not enable request-body
logging. Never log document text, prompts, answers, tokens, or provider credentials.

## Scaling

- API and worker scale independently; both are stateless except for the shared storage volume.
- Ingestion claims rows with `FOR UPDATE SKIP LOCKED`, so multiple worker replicas are safe.
- Outbox messages are claimed with leases; multiple workers are safe.
- Use a distributed rate-limit store when running multiple API replicas.
- Qdrant can be scaled/replicated independently; it is rebuildable from PostgreSQL plus originals.
