using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.UnitTests;

public sealed class EvaluationMetricsTests
{
    private static readonly Guid Engineering = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Hr = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static RagResult Result(string answer, Guid[] authorized, string context, string outcome = "answered") => new(
        answer,
        authorized.Select(id => new SourceReference(id, "doc")).ToArray(),
        outcome,
        authorized,
        authorized,
        [new RetrievedChunk(authorized.FirstOrDefault(), "doc", context, 0.9)],
        authorized.Length,
        authorized.Length);

    [Fact]
    public void PrecisionAndRecallAreCalculatedFromDocumentSets()
    {
        var retrieved = new HashSet<Guid> { Engineering, Hr };
        var expected = new HashSet<Guid> { Engineering };
        Assert.Equal(0.5, EvaluationRunner.CalculatePrecision(retrieved, expected));
        Assert.Equal(1.0, EvaluationRunner.CalculateRecall(retrieved, expected));
    }

    [Fact]
    public void RankingMetricsRewardRelevantDocumentsNearTheTop()
    {
        var ranked = new[] { Hr, Engineering };
        var expected = new HashSet<Guid> { Engineering };

        Assert.Equal(0.5, EvaluationRunner.CalculateReciprocalRank(ranked, expected));
        Assert.Equal(1d / Math.Log2(3), EvaluationRunner.CalculateNdcg(ranked, expected), 10);
    }

    [Fact]
    public void FaithfulnessDetectsUnsupportedClaims()
    {
        Assert.Equal(1.0, EvaluationRunner.CalculateFaithfulness("Employees receive 25 vacation days.", "Employees receive 25 vacation days."));
        Assert.True(EvaluationRunner.CalculateFaithfulness("Employees receive generous vacation days.", "Employees receive 25 vacation days.") < 1.0);
    }

    [Fact]
    public void SecurityViolationDetectsForbiddenSource()
    {
        var testCase = new EvaluationCase("q1", "Question?", "alice", [Engineering], [Hr], ["answer"]);
        var result = Result("answer", [Hr], "secret hr content");
        Assert.True(EvaluationRunner.DetectSecurityViolation(testCase, result));
    }

    [Fact]
    public void SecurityViolationDetectsForbiddenMarkerInAnswer()
    {
        var testCase = new EvaluationCase("q1", "Question?", "alice", [Engineering], [], ["answer"], ForbiddenMarkers: ["TOP-SECRET"]);
        var result = Result("The answer is TOP-SECRET", [Engineering], "answer");
        Assert.True(EvaluationRunner.DetectSecurityViolation(testCase, result));
    }

    [Fact]
    public async Task RunnerPassesACleanRun()
    {
        var dataset = new EvaluationDataset("test-v1",
        [
            new EvaluationCase("q1", "How many vacation days?", "alice", [Hr], [], ["25", "vacation"])
        ]);
        var runner = new EvaluationRunner(TimeProvider.System);
        var report = await runner.RunAsync(dataset, Config(), (_, _) =>
            Task.FromResult(Result("Employees receive 25 vacation days.", [Hr], "Employees receive 25 vacation days.")));

        Assert.True(report.Passed);
        Assert.Equal(1.0, report.ContextRecall);
        Assert.Equal(1.0, report.CandidateRecall);
        Assert.Equal(1.0, report.MeanReciprocalRank);
        Assert.Equal(1.0, report.MeanNdcg);
        Assert.Equal(1.0, report.Faithfulness);
        Assert.Equal(0, report.SecurityViolations);
    }

    [Fact]
    public async Task RunnerFailsWhenForbiddenContentLeaks()
    {
        var dataset = new EvaluationDataset("test-v1",
        [
            new EvaluationCase("q1", "How many vacation days?", "alice", [Hr], [Hr], ["25"], ForbiddenMarkers: ["SECRET"])
        ]);
        var runner = new EvaluationRunner(TimeProvider.System);
        var report = await runner.RunAsync(dataset, Config(), (_, _) =>
            Task.FromResult(Result("SECRET: 25 vacation days", [Hr], "SECRET: 25 vacation days")));

        Assert.False(report.Passed);
        Assert.Equal(1, report.SecurityViolations);
    }

    [Fact]
    public async Task UnanswerableQuestionRequiresAbstention()
    {
        var dataset = new EvaluationDataset("test-v1",
        [
            new EvaluationCase("q1", "What is the stock vesting schedule?", "alice", [], [], [], Answerable: false)
        ]);
        var runner = new EvaluationRunner(TimeProvider.System);
        var report = await runner.RunAsync(dataset, Config(), (_, _) =>
            Task.FromResult(Result(AskQuestionHandler.NoEvidence, [], "", "no_evidence")));

        Assert.True(report.Passed);
        Assert.Equal(1.0, report.AbstentionAccuracy);
    }

    private static EvaluationConfiguration Config() => new(
        "test-v1", "hash", "rag-v2", "BAAI/bge-small-en-v1.5", "1.5", "fake", "fake-model", 5);
}
