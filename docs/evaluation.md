# Evaluation

The evaluation harness lives in `src/KnowledgeAssistant.Application/Evaluation.cs`. It scores a
dataset of questions and reports candidate recall, final-context precision and recall, MRR, nDCG,
faithfulness, answer relevance, abstention accuracy, and security violations. It fails when any
configured threshold is not met.

## Dataset and metrics

An `EvaluationCase` describes a question, the user asking it, the documents that should be
retrieved, documents that must never be retrieved, expected answer keywords, whether the question is
answerable, and forbidden markers that must not appear in the answer.

Metrics:

| Metric | Meaning |
| --- | --- |
| Candidate recall | Share of expected documents present in the expanded retrieval candidate pool before final context selection. |
| Retrieval precision | Share of authorized documents that were expected. |
| Context recall | Share of expected documents that were authorized. |
| MRR | Reciprocal rank of the first expected document in the final ordered context. |
| nDCG | Rank-sensitive gain for all expected documents in the final ordered context. |
| Faithfulness | Share of answer tokens present in the retrieved context. |
| Answer relevance | Share of expected keywords present in the answer. |
| Abstention accuracy | Answerable questions answered, unanswerable questions abstained. |
| Security violations | Forbidden document reached the model/sources, or a forbidden marker appeared. |

Default thresholds (`EvaluationThresholds`): candidate recall ≥ 0.80, precision ≥ 0.70, recall ≥
0.80, MRR ≥ 0.60, nDCG ≥ 0.70, faithfulness ≥ 0.70, relevance ≥ 0.70, abstention ≥ 0.90, and
zero security violations.

## Deterministic CI gate

`tests/KnowledgeAssistant.EvaluationTests` runs the harness against a synthetic corpus with a
50-case dataset (`synthetic-v1`): 37 answerable, 8 forbidden/ACL probes (including cross-tenant),
and 5 unanswerable. Expected keywords come verbatim from the corpus, so results are reproducible
without a model or network.

The deterministic pipeline retrieves the single best-matching document **before** ACL filtering,
then filters through `AccessScope.CanRead`. This intentionally exposes leaks: if ACL filtering
regresses, a forbidden document becomes authorized and the security gate fails.

Run just the gate:

```powershell
dotnet test tests/KnowledgeAssistant.EvaluationTests/KnowledgeAssistant.EvaluationTests.csproj -c Release
```

The full solution test run also executes it.

## Live evaluation

The live command-line evaluator sends requests to `POST /api/chat/ask` with a caller-provided bearer
token. It reports metrics on the final, authorized citation order; it does not impersonate users or
expose candidate passages. Candidate recall before final context selection is available from the
in-process `EvaluationRunner` when the caller can supply a detailed `RagResult` delegate.

1. Copy `tools/RetrievalEvaluation/evaluation/retrieval-cases.template.json` to a private cases file
   and replace the sample document ID with IDs visible to the account being evaluated.
2. Set `KNOWLEDGE_API_TOKEN` to a short-lived access token for that user. The evaluator reads it
   from the environment, never from a command-line argument, and does not include it in reports.
3. Run the evaluator against the API:

   ```powershell
   $env:KNOWLEDGE_API_TOKEN = '<short-lived user access token>'
   dotnet run --project tools/RetrievalEvaluation -- --cases tools/RetrievalEvaluation/evaluation/my-cases.json --label hybrid-bm25 --out tools/RetrievalEvaluation/evaluation/results/hybrid-bm25.json
   ```

   The command evaluates the caller's actual tenant and ACL scope. It exits with code 1 if default
   retrieval/answer thresholds fail or if a forbidden document/marker appears; HTTP and input
   errors exit with code 2. Reports contain case IDs and metrics, not prompts, answers, or tokens.

For detailed in-process evaluation:

1. Create a dedicated tenant and sanitized corpus of documents with known grants.
2. Build an `EvaluationDataset` whose cases reference real document IDs, users, and expected facts.
   Keep a separate set of forbidden and cross-tenant probes.
3. Run `EvaluationRunner.RunAsync` with an `ask` delegate for the intended identity, recording
   dataset version/hash, prompt and embedding model versions, LLM provider/model, result limit,
   hybrid/rerank flags, and candidate pool size in `EvaluationConfiguration`.
4. Persist `EvaluationReport` as JSON and gate promotion on `report.Passed` and zero security violations.

To improve retrieval, keep the same labeled cases and compare serialized reports while changing
one setting at a time: `Retrieval:Hybrid`, `Retrieval:Rerank`, `Retrieval:CandidateMultiplier`, or
the final result limit. Candidate recall distinguishes misses in candidate generation from relevant
documents that were retrieved but lost during reranking/context selection. Run live evaluations in
staging with sanitized documents and keep the synthetic ACL gate in CI.
