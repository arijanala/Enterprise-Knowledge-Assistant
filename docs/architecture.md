# Architecture

Aegis Knowledge is a modular monolith plus a separate worker host and a server-rendered UI.

```
Browser ──cookie──> UI (Razor Pages)
                       │  OIDC code + PKCE, server-side ticket store
                       └──Bearer JWT──> API (ASP.NET Core)
                                          │  auth, tenant scope, endpoints, rate limits
                                          │
                                          ├──> PostgreSQL  (authoritative: documents, grants, outbox, ingestion,
                                          │                 audit, feedback, chat history)
                                          ├──> Qdrant      (filtered vector index of chunk payloads)
                                          ├──> TEI/BGE     (embeddings)
                                          └──> OpenCode    (configurable free/local LLM)

Worker ──> PostgreSQL (claim pending documents / outbox messages)
        ──> storage, extractors, chunker, embeddings
        ──> Qdrant (upsert chunks, apply ACL/delete outbox messages)
```

## Projects

| Project | Responsibility |
| --- | --- |
| `KnowledgeAssistant.Domain` | `Document`, `DocumentGrant`, `AccessScope`, outbox message types. |
| `KnowledgeAssistant.Application` | Use cases (`AskQuestionHandler`, upload/ingest/management), provider contracts, options, prompt builder, evaluation harness, telemetry instruments. |
| `KnowledgeAssistant.Infrastructure` | EF Core/PostgreSQL, Qdrant adapter, local storage, text extraction, chunking, embedding client, OpenCode client, outbox dispatcher, health checks, observability, migrations. |
| `KnowledgeAssistant.Api` | JWT auth, claim-derived scope, endpoints, Problem Details, rate limits, health and metrics. |
| `KnowledgeAssistant.Worker` | `IngestionWorker` and `OutboxWorker`. |
| `KnowledgeAssistant.Ui` | Razor Pages front end: OIDC sign-in, API client, document and admin pages, chat with citations. |

API handlers depend on application contracts; only infrastructure knows PostgreSQL, Qdrant, BGE and
OpenCode. PostgreSQL is authoritative for documents, ACLs and queue state. Qdrant is a derived index
that can be rebuilt from PostgreSQL and the stored originals.

## UI request path

1. The browser opens a protected page and is challenged through Keycloak (authorization code + PKCE).
2. The UI stores the authentication ticket and Keycloak tokens in a server-side `ITicketStore`; the
   browser receives only an opaque session cookie.
3. Page handlers call the API server-side with the user's bearer token. Tokens are refreshed before
   expiry; a failed refresh clears the session and restarts sign-in.
4. Downloads are proxied through the UI, so tokens are never exposed to JavaScript.
5. The API derives tenant and subject from the token, so the UI never sends tenant or user IDs.

## Chat request path

1. Validate the bearer JWT: issuer, audience, signature, lifetime, and required `tenant_id` claim.
2. Build an `AccessScope` from trusted claims only (`tenant_id`, `sub`, groups, roles).
3. Embed the question with the BGE query instruction prefix.
4. Search Qdrant with a mandatory tenant filter and an ACL OR predicate.
5. Recheck every candidate chunk against PostgreSQL document state and grants
   (`AccessScope.CanRead`). This is the authoritative control.
6. Optional bounded history (`Retrieval:ConversationMaxTurns`/`ConversationMaxChars`) resolves
   follow-up references in the retrieval query and the `rag-v3` prompt; it never authorizes access
   or substitutes for evidence.
7. Generate an answer from permitted passages only.
8. Return the answer and one citation per authorized passage, with a short excerpt and chunk index.
   No evidence yields a fixed abstention.
9. Dependency failures return safe Problem Details plus a correlation/trace ID.

The ACL recheck in step 5 is what makes revocation immediately effective: even if a Qdrant payload
still lists a revoked principal, PostgreSQL denies it. Qdrant synchronization is still required for
correct recall and to avoid returning stale payloads at all.

## Ingestion path

Upload writes the original to tenant-scoped local storage and inserts a `documents` row in
`Pending`. The worker:

1. Recovers stale `Processing` leases and eligible `Failed` rows (`RequeueStaleProcessingAsync`,
   `RequeueFailedAsync`).
2. Claims up to `Worker:BatchSize` rows with `FOR UPDATE SKIP LOCKED`.
3. Extracts text (PdfPig for PDF, Open XML for DOCX, direct read for TXT/MD).
4. Chunks with a bounded, sentence-aware chunker.
5. Embeds chunks and upserts them to Qdrant with the full ACL payload.
6. Marks the document `Ready` or records a failure with attempt count and retry time.

State machine: `Pending → Processing → Ready | Failed`, with failed rows retried up to
`Ingestion:MaxAttempts`. `documents.State` is the durable queue, so no broker is required.

## Durable ACL synchronization

ACL changes and deletions write an outbox row in the same PostgreSQL transaction as the relational
change. The `OutboxWorker` claims messages and applies them to Qdrant (`UpdateAcl`, `Delete`).
Failures get bounded exponential backoff with jitter; exhausted messages keep retrying at a capped
interval. Malformed/unknown messages are handled without crashing the loop.

This gives at-least-once delivery to Qdrant. The chat-time PostgreSQL recheck means a delayed or
failed outbox message cannot grant access; it can only cause the index to return a chunk that is then
correctly rejected.

## Data contracts

Qdrant collection `knowledge-chunks`, 384 dimensions, cosine distance. Payload fields:

`tenant_id`, `document_id`, `document_name`, `department`, `chunk_index`, `text`, `content_hash`,
`embedding_model`, `acl_user_ids`, `acl_group_ids`, `acl_role_ids`, `indexed_at`.

The collection and keyword payload indexes are bootstrapped at startup by `VectorStoreInitializer`.

## Operational records

PostgreSQL also holds three append-only operational tables used by the UI:

| Table | Purpose | Retention |
| --- | --- | --- |
| `audit_events` | Uploads, deletes, reindex, ACL changes, chat requests, feedback and history clears. | `Retention:AuditDays` |
| `answer_feedback` | Helpful/not-helpful rating, optional comment, and the answer it refers to. | `Retention:FeedbackDays` |
| `chat_messages` | Per-user turns restored by the chat page. | `Retention:ChatDays` |

The worker's `RetentionWorker` purges these rows; a user can clear their own chat history through the
API or UI. None of these tables is consulted during retrieval or authorization.

## Observability

OpenTelemetry traces and metrics are exported to a Prometheus scrape endpoint (`/metrics`) on both
the API and the worker and optionally OTLP. Serilog provides structured logs with correlation IDs.
Custom instruments:
`rag.requests`, `rag.security_rejections`, request/embedding/retrieval/generation durations,
`rag.retrieved_chunks`, `ingestion.documents`, `ingestion.chunks`, `outbox.messages`.

Grafana is provisioned with a Prometheus datasource and the `Aegis Knowledge` dashboard.
