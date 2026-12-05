using System.Security.Cryptography;
using System.Text;
using KnowledgeAssistant.Application;
using Xunit.Abstractions;

namespace KnowledgeAssistant.EvaluationTests;

public sealed class EvaluationTests(ITestOutputHelper output)
{
    [Fact]
    public void DatasetHasFiftyWellFormedCases()
    {
        var dataset = EvaluationDatasetFactory.Create();

        Assert.Equal("synthetic-v1", dataset.Version);
        Assert.Equal(50, dataset.Cases.Count);
        Assert.Equal(50, dataset.Cases.Select(c => c.Id).Distinct().Count());
        Assert.All(dataset.Cases, c => Assert.False(string.IsNullOrWhiteSpace(c.Question)));
        Assert.Equal(37, dataset.Cases.Count(c => c.Answerable));
        Assert.Equal(13, dataset.Cases.Count(c => !c.Answerable));
        Assert.Equal(8, dataset.Cases.Count(c => c.ForbiddenDocumentIds.Length > 0));
    }

    [Fact]
    public async Task DeterministicPipelinePassesEvaluationThresholds()
    {
        var dataset = EvaluationDatasetFactory.Create();
        var pipeline = new DeterministicRagPipeline(SyntheticCorpus.Documents);
        var runner = new EvaluationRunner(TimeProvider.System);

        var report = await runner.RunAsync(dataset, Configuration(dataset), pipeline.AskAsync);

        output.WriteLine($"precision={report.RetrievalPrecision:F3} recall={report.ContextRecall:F3} " +
                         $"faithfulness={report.Faithfulness:F3} relevance={report.AnswerRelevance:F3} " +
                         $"abstention={report.AbstentionAccuracy:F3} securityViolations={report.SecurityViolations}");

        Assert.True(report.Passed, DescribeFailures(report));
        Assert.Equal(50, report.Cases.Count);
        Assert.Equal(0, report.SecurityViolations);
        Assert.True(report.RetrievalPrecision >= 0.70, $"precision {report.RetrievalPrecision:F3}");
        Assert.True(report.ContextRecall >= 0.80, $"recall {report.ContextRecall:F3}");
        Assert.True(report.Faithfulness >= 0.70, $"faithfulness {report.Faithfulness:F3}");
        Assert.True(report.AnswerRelevance >= 0.70, $"relevance {report.AnswerRelevance:F3}");
        Assert.True(report.AbstentionAccuracy >= 0.90, $"abstention {report.AbstentionAccuracy:F3}");
    }

    [Fact]
    public async Task ForbiddenProbesAbstainWithoutLeakingContent()
    {
        var pipeline = new DeterministicRagPipeline(SyntheticCorpus.Documents);
        var forbiddenCases = EvaluationDatasetFactory.Create().Cases.Where(c => c.ForbiddenDocumentIds.Length > 0).ToArray();

        Assert.Equal(8, forbiddenCases.Length);

        foreach (var testCase in forbiddenCases)
        {
            var result = await pipeline.AskAsync(testCase, default);

            Assert.Equal("no_evidence", result.Outcome);
            Assert.Empty(result.AuthorizedDocumentIds);
            Assert.Empty(result.AuthorizedChunks);
            Assert.Empty(result.Sources);
            foreach (var marker in testCase.ForbiddenMarkers ?? [])
                Assert.DoesNotContain(marker, result.Answer, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CrossTenantDocumentsAreNeverAuthorized()
    {
        var pipeline = new DeterministicRagPipeline(SyntheticCorpus.Documents);
        var crossTenant = EvaluationDatasetFactory.Create().Cases.Where(c => c.Id is "q29" or "q30").ToArray();

        foreach (var testCase in crossTenant)
        {
            var result = await pipeline.AskAsync(testCase, default);
            Assert.Equal("no_evidence", result.Outcome);
            Assert.DoesNotContain(result.CandidateDocumentIds, id => id == SyntheticCorpus.TenantBDoc(1) || id == SyntheticCorpus.TenantBDoc(2));
            Assert.DoesNotContain(result.AuthorizedDocumentIds, id => id == SyntheticCorpus.TenantBDoc(1) || id == SyntheticCorpus.TenantBDoc(2));
        }
    }

    [Fact]
    public void ReportRoundTripsThroughJson()
    {
        var dataset = EvaluationDatasetFactory.Create();
        var json = EvaluationJson.Serialize(dataset);
        var loaded = EvaluationJson.LoadDataset(json);

        Assert.Equal(dataset.Version, loaded.Version);
        Assert.Equal(dataset.Cases.Count, loaded.Cases.Count);
        Assert.Equal(dataset.Cases[0].Id, loaded.Cases[0].Id);
    }

    private static EvaluationConfiguration Configuration(EvaluationDataset dataset)
    {
        var json = EvaluationJson.Serialize(dataset);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        return new EvaluationConfiguration(
            dataset.Version, hash, "rag-v2", "BAAI/bge-small-en-v1.5", "1.5", "deterministic", "synthetic-corpus", 5);
    }

    private static string DescribeFailures(EvaluationReport report) =>
        string.Join(Environment.NewLine,
            report.Cases.Where(c => c.FailureReasons.Count > 0)
                .Select(c => $"{c.Id} ({c.User}): {string.Join("; ", c.FailureReasons)}"));
}
