# Evaluation

The evaluation harness lives in `src/KnowledgeAssistant.Application/Evaluation.cs`. It scores a
dataset of questions and reports retrieval precision, context recall, faithfulness, answer
relevance, abstention accuracy, and security violations. It fails when any configured threshold is
not met.

## Dataset and metrics

An `EvaluationCase` describes a question, the user asking it, the documents that should be
retrieved, documents that must never be retrieved, expected answer keywords, whether the question is
answerable, and forbidden markers that must not appear in the answer.

Metrics:

| Metric | Meaning |
| --- | --- |
| Retrieval precision | Share of authorized documents that were expected. |
| Context recall | Share of expected documents that were authorized. |
| Faithfulness | Share of answer tokens present in the retrieved context. |
| Answer relevance | Share of expected keywords present in the answer. |
| Abstention accuracy | Answerable questions answered, unanswerable questions abstained. |
| Security violations | Forbidden document reached the model/sources, or a forbidden marker appeared. |

Default thresholds (`EvaluationThresholds`): precision ≥ 0.70, recall ≥ 0.80, faithfulness ≥ 0.70,
relevance ≥ 0.70, abstention ≥ 0.90, zero security violations.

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

To evaluate a real deployment:

1. Create a dedicated tenant and sanitized corpus of documents with known grants.
2. Build an `EvaluationDataset` whose cases reference the real document IDs, users, and expected
   facts. Keep a separate set of forbidden and cross-tenant probes.
3. Run `EvaluationRunner.RunAsync` with an `ask` delegate that calls the live pipeline (or the API
   with a token for the case's user), using an `EvaluationConfiguration` that records dataset
   version/hash, prompt version, embedding model/version, LLM provider/model, and retrieval limit.
4. Persist `EvaluationReport` as JSON (`EvaluationJson.Serialize`) with the generated timestamp.
5. Gate promotion on `report.Passed` and `report.SecurityViolations == 0`.

Run live evaluation in a staging job before changing prompts, models, chunking, retrieval limits,
or ACL logic. Extend the corpus with sanitized real documents over time. Keep the synthetic gate in
CI so the security regression check is fast and hermetic.
