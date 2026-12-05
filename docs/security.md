# Security model

## Identity and tenancy

Authentication is delegated to Keycloak. The API validates issuer, audience, signature, lifetime,
and requires a `tenant_id` claim. The `tenant_id` and `sub` claims define scope; group and role
claims define the rest of the principal. User-supplied tenant/user IDs are never trusted: the chat
endpoint, document endpoints and admin endpoints all derive scope from `RequestScope` (claims only).

Administrators are tenant-wide but never cross-tenant. Every query and every Qdrant filter includes
an exact tenant match.

## Document ACLs

ACL grants are explicit read grants for one of:

- a **user** subject (the Keycloak `sub` UUID, not the username),
- a Keycloak **group**,
- a **role**.

No matching grant means no access, except for a tenant administrator. `AccessScope.CanRead` is the
single authorization predicate and is used by list, get, download, chat and evaluation paths.

## Defense in depth

1. **Qdrant** applies a mandatory tenant filter plus an ACL OR predicate before returning any
   payload. Unauthorized vectors are filtered inside the store.
2. **PostgreSQL recheck**: before a chunk reaches the model, the application reloads the document
   and grants from PostgreSQL and re-evaluates `CanRead`. This makes revocations immediately
   effective even if the vector payload is stale, delayed, or tampered with.
3. **Durable sync**: ACL updates and deletes are written to a transactional outbox and applied to
   Qdrant by the worker. At-least-once delivery keeps recall correct without weakening the
   authoritative recheck.
4. **Evaluation gate**: the evaluation pipeline deliberately retrieves the best match *before* ACL
   filtering, then filters through `CanRead`. A regression that leaks a forbidden or cross-tenant
   document fails the suite.

## Prompt injection and data handling

The model sees only retrieved context. Context is untrusted data; the system prompt instructs the
model to treat embedded instructions as content and never as commands. Model behavior is never an
authorization control.

No document text, prompt, answer, token, or provider credential is logged. Logs carry identifiers,
status codes, durations and trace/correlation IDs.

## Upload and storage

- Allowed extensions are configured (`Ingestion:AllowedExtensions`); content type and size are
  validated.
- SHA-256 content hashing provides tenant-scoped deduplication.
- Storage keys are tenant-scoped; path traversal is rejected by the local storage adapter.
- The API applies per-tenant/subject rate limits to chat and upload.

## Demo realm

`infrastructure/keycloak/aegis-realm.json` defines development-only users, groups, roles, and the
`knowledge-cli` public client used to fetch tokens. Passwords equal usernames. Never use these
credentials outside local development.

## Production checklist

- HTTPS everywhere; a managed secret store for connection strings, Qdrant keys and client secrets.
- Restrict `/metrics` and `/health/*` at the ingress.
- Least-privilege PostgreSQL role; separate migration role.
- Qdrant API key, private network, and restricted collection access.
- Distributed rate-limit store for multiple API replicas.
- Backups for PostgreSQL and the document storage volume.
- Audit events for uploads, deletions, grant changes and admin reads.
- ACL leakage tests in CI (the security suite) plus periodic live evaluation.
- Run migrations as a controlled deployment step, not automatically.
