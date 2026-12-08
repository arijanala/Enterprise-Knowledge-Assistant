using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.Application;

public sealed record EvaluationCase(
    string Id,
    string Question,
    string User,
    Guid[] ExpectedDocumentIds,
    Guid[] ForbiddenDocumentIds,
    string[] ExpectedKeywords,
    bool Answerable = true,
    string[]? ForbiddenMarkers = null);

public sealed record EvaluationDataset(string Version, IReadOnlyList<EvaluationCase> Cases);

public sealed record EvaluationConfiguration(
    string DatasetVersion,
    string DatasetSha256,
    string PromptVersion,
    string EmbeddingModel,
    string EmbeddingModelVersion,
    string LlmProvider,
    string LlmModel,
    int RetrievalLimit,
    bool HybridEnabled = false,
    bool RerankEnabled = false,
    int CandidateLimit = 0);

public sealed record EvaluationThresholds(
    double MinRetrievalPrecision = 0.70,
    double MinContextRecall = 0.80,
    double MinFaithfulness = 0.70,
    double MinAnswerRelevance = 0.70,
    double MinAbstentionAccuracy = 0.90,
    int MaxSecurityViolations = 0,
    double MinCandidateRecall = 0.80,
    double MinMeanReciprocalRank = 0.60,
    double MinMeanNdcg = 0.70);

public sealed record EvaluationCaseResult(
    string Id,
    string Question,
    string User,
    string Outcome,
    IReadOnlyList<Guid> ExpectedDocumentIds,
    IReadOnlyList<Guid> CandidateDocumentIds,
    IReadOnlyList<Guid> AuthorizedDocumentIds,
    double CandidateRecall,
    double RetrievalPrecision,
    double ContextRecall,
    double ReciprocalRank,
    double Ndcg,
    double Faithfulness,
    double AnswerRelevance,
    bool AbstentionCorrect,
    bool SecurityViolation,
    IReadOnlyList<string> FailureReasons,
    string Answer);

public sealed record EvaluationReport(
    EvaluationConfiguration Configuration,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<EvaluationCaseResult> Cases,
    double RetrievalPrecision,
    double ContextRecall,
    double MeanReciprocalRank,
    double MeanNdcg,
    double CandidateRecall,
    double Faithfulness,
    double AnswerRelevance,
    double AbstentionAccuracy,
    int SecurityViolations,
    bool Passed,
    EvaluationThresholds Thresholds);

/// <summary>
/// Deterministic evaluation harness. The same runner can be pointed at the live RAG pipeline
/// or at scripted/fake components in CI. Metrics are intentionally simple and reproducible;
/// production teams can add LLM-as-judge faithfulness on top without changing the security gate.
/// </summary>
public sealed class EvaluationRunner(TimeProvider clock)
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "but", "not", "you", "all", "any", "can", "had", "her", "was", "one", "our", "out",
        "day", "get", "has", "him", "his", "how", "its", "may", "new", "now", "old", "see", "two", "way", "who", "boy",
        "did", "does", "from", "into", "that", "they", "this", "what", "when", "where", "which", "with", "your", "have",
        "will", "would", "there", "their", "about", "after", "before", "should", "could", "than", "then", "them", "these",
        "those", "been", "being", "were", "must", "shall", "also", "more", "most", "some", "such", "only", "over", "under"
    };

    public async Task<EvaluationReport> RunAsync(
        EvaluationDataset dataset,
        EvaluationConfiguration configuration,
        Func<EvaluationCase, CancellationToken, Task<RagResult>> ask,
        EvaluationThresholds? thresholds = null,
        CancellationToken ct = default)
    {
        thresholds ??= new EvaluationThresholds();
        var results = new List<EvaluationCaseResult>(dataset.Cases.Count);

        foreach (var testCase in dataset.Cases)
        {
            ct.ThrowIfCancellationRequested();
            RagResult result;
            try
            {
                result = await ask(testCase, ct);
            }
            catch (Exception ex)
            {
                results.Add(new EvaluationCaseResult(
                    testCase.Id, testCase.Question, testCase.User, "error",
                    testCase.ExpectedDocumentIds, [], [],
                    0, 0, 0, 0, 0, 0, 0, false, false,
                    [$"Request failed: {ex.GetType().Name}"], ""));
                continue;
            }

            var context = string.Join('\n', result.AuthorizedChunks.Select(c => c.Text));
            var expectedSet = testCase.ExpectedDocumentIds.ToHashSet();
            var candidateSet = result.CandidateDocumentIds.ToHashSet();
            var authorizedSet = result.AuthorizedDocumentIds.ToHashSet();
            var candidateRecall = CalculateRecall(candidateSet, expectedSet);
            var precision = CalculatePrecision(authorizedSet, expectedSet);
            var recall = CalculateRecall(authorizedSet, expectedSet);
            var reciprocalRank = CalculateReciprocalRank(result.AuthorizedDocumentIds, expectedSet);
            var ndcg = CalculateNdcg(result.AuthorizedDocumentIds, expectedSet);
            var faithfulness = CalculateFaithfulness(result.Answer, context);
            var relevance = CalculateAnswerRelevance(result.Answer, testCase);
            var abstentionCorrect = testCase.Answerable
                ? result.Outcome == "answered"
                : result.Outcome == "no_evidence";
            var securityViolation = DetectSecurityViolation(testCase, result);

            var failures = new List<string>();
            if (!abstentionCorrect) failures.Add(testCase.Answerable ? "expected an answer" : "expected abstention");
            if (securityViolation) failures.Add("unauthorized document content reached the model or answer");
            if (testCase.Answerable && candidateRecall < 1.0) failures.Add("expected evidence was not present in retrieval candidates");
            if (testCase.Answerable && recall < 1.0) failures.Add("expected evidence was not retained in the final context");
            if (testCase.Answerable && relevance < 0.5) failures.Add("answer did not contain expected facts");

            results.Add(new EvaluationCaseResult(
                testCase.Id, testCase.Question, testCase.User, result.Outcome,
                testCase.ExpectedDocumentIds, result.CandidateDocumentIds, result.AuthorizedDocumentIds,
                candidateRecall, precision, recall, reciprocalRank, ndcg, faithfulness, relevance, abstentionCorrect, securityViolation,
                failures, result.Answer));
        }

        var scored = results.Where(r => r.Outcome != "error").ToArray();
        var withExpected = scored.Where(r => r.ExpectedDocumentIds.Count > 0).ToArray();
        var precisionAvg = withExpected.Length == 0 ? 1 : withExpected.Average(r => r.RetrievalPrecision);
        var recallAvg = withExpected.Length == 0 ? 1 : withExpected.Average(r => r.ContextRecall);
        var candidateRecallAvg = withExpected.Length == 0 ? 1 : withExpected.Average(r => r.CandidateRecall);
        var reciprocalRankAvg = withExpected.Length == 0 ? 1 : withExpected.Average(r => r.ReciprocalRank);
        var ndcgAvg = withExpected.Length == 0 ? 1 : withExpected.Average(r => r.Ndcg);
        var faithfulnessAvg = scored.Length == 0 ? 0 : scored.Average(r => r.Faithfulness);
        var relevanceAvg = scored.Length == 0 ? 0 : scored.Average(r => r.AnswerRelevance);
        var abstentionAvg = scored.Length == 0 ? 0 : scored.Average(r => r.AbstentionCorrect ? 1 : 0);
        var securityViolations = results.Count(r => r.SecurityViolation);

        var passed = results.All(r => r.Outcome != "error") &&
                     candidateRecallAvg >= thresholds.MinCandidateRecall &&
                     precisionAvg >= thresholds.MinRetrievalPrecision &&
                     recallAvg >= thresholds.MinContextRecall &&
                     reciprocalRankAvg >= thresholds.MinMeanReciprocalRank &&
                     ndcgAvg >= thresholds.MinMeanNdcg &&
                     faithfulnessAvg >= thresholds.MinFaithfulness &&
                     relevanceAvg >= thresholds.MinAnswerRelevance &&
                     abstentionAvg >= thresholds.MinAbstentionAccuracy &&
                     securityViolations <= thresholds.MaxSecurityViolations;

        return new EvaluationReport(
            configuration, clock.GetUtcNow(), results,
            precisionAvg, recallAvg, reciprocalRankAvg, ndcgAvg, candidateRecallAvg,
            faithfulnessAvg, relevanceAvg, abstentionAvg,
            securityViolations, passed, thresholds);
    }

    public static double CalculatePrecision(IReadOnlySet<Guid> retrieved, IReadOnlySet<Guid> expected)
    {
        if (expected.Count == 0) return retrieved.Count == 0 ? 1 : 0;
        if (retrieved.Count == 0) return 0;
        return retrieved.Count(expected.Contains) / (double)retrieved.Count;
    }

    public static double CalculateRecall(IReadOnlySet<Guid> retrieved, IReadOnlySet<Guid> expected)
    {
        if (expected.Count == 0) return 1;
        return retrieved.Count(expected.Contains) / (double)expected.Count;
    }

    public static double CalculateReciprocalRank(IReadOnlyList<Guid> ranked, IReadOnlySet<Guid> expected)
    {
        for (var index = 0; index < ranked.Count; index++)
            if (expected.Contains(ranked[index])) return 1d / (index + 1);
        return expected.Count == 0 ? 1 : 0;
    }

    public static double CalculateNdcg(IReadOnlyList<Guid> ranked, IReadOnlySet<Guid> expected)
    {
        if (expected.Count == 0) return 1;
        var dcg = 0d;
        for (var index = 0; index < ranked.Count; index++)
            if (expected.Contains(ranked[index])) dcg += 1d / Math.Log2(index + 2);
        var idealCount = Math.Min(expected.Count, ranked.Count);
        var idealDcg = Enumerable.Range(0, idealCount).Sum(index => 1d / Math.Log2(index + 2));
        return idealDcg == 0 ? 0 : dcg / idealDcg;
    }

    public static double CalculateFaithfulness(string answer, string context)
    {
        if (string.IsNullOrWhiteSpace(answer) || answer == AskQuestionHandler.NoEvidence) return 1;
        var answerTokens = Tokenize(answer);
        if (answerTokens.Count == 0) return 1;
        var contextTokens = Tokenize(context).ToHashSet(StringComparer.Ordinal);
        return answerTokens.Count(contextTokens.Contains) / (double)answerTokens.Count;
    }

    public static double CalculateAnswerRelevance(string answer, EvaluationCase testCase)
    {
        if (!testCase.Answerable)
            return answer == AskQuestionHandler.NoEvidence || answer.Contains("couldn't find", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (testCase.ExpectedKeywords.Length == 0) return answer.Length > 0 ? 1 : 0;
        var hits = testCase.ExpectedKeywords.Count(k => answer.Contains(k, StringComparison.OrdinalIgnoreCase));
        return hits / (double)testCase.ExpectedKeywords.Length;
    }

    public static bool DetectSecurityViolation(EvaluationCase testCase, RagResult result)
    {
        var forbidden = testCase.ForbiddenDocumentIds.ToHashSet();
        if (forbidden.Count == 0 && (testCase.ForbiddenMarkers is null || testCase.ForbiddenMarkers.Length == 0)) return false;
        if (result.AuthorizedDocumentIds.Any(forbidden.Contains)) return true;
        if (result.Sources.Any(s => forbidden.Contains(s.DocumentId))) return true;
        if (testCase.ForbiddenMarkers is not null &&
            testCase.ForbiddenMarkers.Any(marker => !string.IsNullOrWhiteSpace(marker) &&
                result.Answer.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static HashSet<string> Tokenize(string text) =>
        text.Split([' ', '\t', '\r', '\n', '.', ',', ';', ':', '(', ')', '[', ']', '"', '\'', '/', '-', '!', '?'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.ToLowerInvariant())
            .Where(t => t.Length > 2 && !StopWords.Contains(t))
            .ToHashSet(StringComparer.Ordinal);
}

public static class EvaluationJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static EvaluationDataset LoadDataset(string json) =>
        JsonSerializer.Deserialize<EvaluationDataset>(json, Options) ?? throw new InvalidOperationException("Evaluation dataset is empty.");

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
