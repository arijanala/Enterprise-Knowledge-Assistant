# Migrating from RAG.Knowledge.AI

`RAG.Knowledge.AI` and this repository are the same product lineage. The older project is a
single-process prototype: one `Microsoft.NET.Sdk.Web` project hosting a minimal API and Blazor
Server components. This repository is the hardened successor: six projects, Keycloak
authentication, PostgreSQL as the system of record, a separate ingestion worker, and Qdrant as a
derived index.

Shared DNA that makes porting cheap: `net10.0`, `opencode/big-pickle`, `BAAI/bge-small-en-v1.5`
(384 dimensions), PdfPig 0.1.16, and the same retrieval-evaluation case template.

This guide covers what maps to what, the two features that were most recently ported (local OCR
and multi-turn conversation memory), and the rules to follow when moving anything else.

## Component map

| RAG.Knowledge.AI | Aegis Knowledge (this repo) |
| --- | --- |
| `Program.cs` minimal API + `Endpoints/DocumentEndpoints.cs` | `Api/Program.cs`, `Api/EndpointExtensions.cs` |
| `Components/` Blazor Server pages | `Ui/Pages` Razor Pages + `wwwroot/js/chat.js` |
| `Application/RagService.cs` | `Application/AskQuestionHandler.cs` |
| `Application/SemanticSearchService.cs`, `Infrastructure/Qdrant/QdrantVectorStore.cs` | `Infrastructure/QdrantVectorStore.cs` + `Application/Bm25ChunkReranker.cs` |
| `Application/DocumentIngestionService.cs`, `Infrastructure/Background/IndexingJobQueue` | `Application/DocumentUploadService.cs`, `DocumentIngestionHandler.cs`, `Worker/IngestionWorker.cs` |
| `Infrastructure/Documents` JSON sidecars + `App_Data` blobs | `Infrastructure/PostgresDocumentRepository.cs`, `LocalFileDocumentStorage.cs` |
| `Infrastructure/Pdf/OcrFallbackTextExtractor.cs` | `Infrastructure/DocumentTextExtractor.cs` + `Infrastructure/PdfPageOcr.cs` |
| `Infrastructure/Prompts/RagPromptTemplate.cs` | `Application/RagPromptBuilder.cs` (`rag-v1`..`rag-v3`) |
| `Contracts/DocumentAskRequest.History` | `Application/AskRequest.History` (`rag-v3`) |

## What was ported in this change

### Local OCR fallback

- `PdfOptions` (section `Pdf`) in `Application/Options.cs`, bound and validated in
  `Infrastructure/ServiceCollectionExtensions.cs`.
- `Infrastructure/PdfPageOcr.cs` runs `pdftoppm` to rasterize a page and `tesseract` to read it,
  gated by a process-wide semaphore and a per-document timeout budget.
- `DocumentTextExtractor` keeps the fast PdfPig path for every page that has a text layer, and
  only OCRs pages that produced no text. A missing binary, a timeout, or a failed page logs a
  warning and keeps the text extracted so far — ingestion never fails because OCR failed.
- The worker image installs `poppler-utils` and `tesseract-ocr`. Host runs need the same tools on
  `PATH`, or `Pdf:PdfToPpmPath` / `Pdf:TesseractPath` pointed at them. Set `Pdf:OcrFallback` to
  `false` to skip OCR entirely.

```json
"Pdf": {
  "OcrFallback": true,
  "OcrMaxDimension": 2400,
  "OcrTimeoutSeconds": 180,
  "OcrLanguage": "eng",
  "PdfToPpmPath": "pdftoppm",
  "TesseractPath": "tesseract"
}
```

### Multi-turn conversation memory

- `AskRequest.History` carries up to `Retrieval:ConversationMaxTurns` prior `{question, answer}`
  turns, bounded by `Retrieval:ConversationMaxChars`. Both limits are enforced in
  `AskQuestionHandler.PrepareHistory`; oversized or excess history is rejected with a validation
  error rather than silently truncated.
- The latest turn is appended to the *retrieval* query so follow-ups like "and for managers?"
  still find their subject. Reranking and generation use the current question.
- `rag-v3` adds a "Conversation so far" block and a rule that history is reference-resolution
  context, never evidence: every claim must be supported by this turn's authorized chunks and
  prior citations must not be reused. `rag-v2` is unchanged and ignores history, so existing
  evaluation runs stay reproducible.
- The UI keeps the last three answered turns in `chat.js` and posts them as
  `History[i].Question` / `History[i].Answer`. A caller can also send `history` to
  `POST /api/chat/ask` directly.

Note: the older project also capped history by token count. This repo has no request-time
tokenizer, so the budget is expressed in characters.

## Rules when porting anything else

1. **Do not port the unauthenticated API surface.** The old endpoints accept `tenantId` from the
   request body. Here tenant and subject come from the validated JWT (`RequestScope`), and the
   `tenant_id` claim is mandatory. Any ported behaviour must take an `AccessScope`, never a
   client-supplied tenant.
2. **Keep PostgreSQL authoritative.** A ported lookup may improve recall, but document state and
   grants are rechecked after retrieval (`AskQuestionHandler`) before a passage reaches the model.
3. **Do not reintroduce in-process queues or JSON sidecars.** Uploads create a durable `Pending`
   row; the worker claims it with `FOR UPDATE SKIP LOCKED`. Qdrant/ACL updates go through the
   transactional outbox.
4. **Put prompt text in `RagPromptBuilder` and bump the version.** Prompt text in an endpoint or
   an infrastructure adapter cannot be reproduced in evaluation reports.
5. **Treat external content as data.** PDF text, OCR output, and conversation history are all
   untrusted. Delimit and escape them; never interpolate them into instructions.
6. **Keep infrastructure behind application interfaces.** Ports should satisfy
   `IDocumentTextExtractor`, `IVectorSearch`, `ILlmClient`, etc., so tests can substitute fakes.

## API contract differences

| Older project | This repo |
| --- | --- |
| `POST /api/v1/documents/ask` with body `{ query, tenantId, documentId, fileName, limit, scoreThreshold, history }` | `POST /api/chat/ask` with `{ question, limit, history }`; tenant, roles and identity come from the bearer token |
| No authentication; tenant/ACL filtering based on client-supplied values | Keycloak OIDC; `Employee` and `Administrator` policies; rate limits on chat and upload |
| Citations rendered from `[Source N, p. X]` labels | Sources are deduplicated document IDs and names; the prompt cites document ids |
| Documents listed from `App_Data` sidecars | `GET /api/documents` (readable) and `GET /api/admin/documents` (all, with grants) |

Ported clients should send `question` instead of `query`, drop `tenantId`/`documentId`/`fileName`
(or move that filtering into retrieval options), and rely on the token for scope.

## Porting the other direction (this repo → older project)

The older project has no equivalent for authentication, claim-derived tenancy, the durable worker
queue, the outbox, or the authoritative ACL recheck. Moving those features back means adding those
subsystems, not copying files: the old storage layer (`App_Data` JSON + blobs) cannot express the
`(tenant, content hash)` constraint, lease fields, or grant tables that the current handlers rely on.
Use this repository as the reference implementation and treat the old project as a demo shell.

## Verification checklist

- `dotnet build EnterpriseKnowledgeAssistant.sln`
- `dotnet test tests/KnowledgeAssistant.UnitTests` — `ConversationMemoryTests` and
  `RagPromptBuilderTests` cover history bounds and the `rag-v3` prompt.
- Upload a scanned PDF as `admin` with the worker running and confirm the document becomes
  `Ready` with chunks; check worker logs for `OCR recovered text for ...`.
- Ask a follow-up in the chat page ("What is the vacation policy?" then "Does it apply to
  contractors?") and confirm the second answer cites the accessed policy, not the prior answer.
