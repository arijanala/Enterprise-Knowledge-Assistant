using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.UnitTests;

public sealed class Bm25ChunkRerankerTests
{
    private static readonly Guid Semantic = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Lexical = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public void RerankPromotesCandidateWithSpecificQueryTerms()
    {
        var reranker = new Bm25ChunkReranker(Options.Create(new RetrievalOptions()));
        RetrievedChunk[] candidates =
        [
            new(Semantic, "semantic.md", "An overview of employee benefits and policies.", 0.99),
            new(Lexical, "retention.md", "The contract termination retention period is thirty days.", 0.65)
        ];

        var result = reranker.Rerank("contract termination retention period", candidates, 1);

        Assert.Single(result);
        Assert.Equal(Lexical, result[0].DocumentId);
    }

    [Fact]
    public void RerankPreservesIncomingOrderWhenQuestionHasOnlyStopWords()
    {
        var reranker = new Bm25ChunkReranker(Options.Create(new RetrievalOptions()));
        RetrievedChunk[] candidates =
        [
            new(Semantic, "first.md", "First passage.", 0.9),
            new(Lexical, "second.md", "Second passage.", 0.8)
        ];

        var result = reranker.Rerank("what is this", candidates, 2);

        Assert.Equal(new[] { Semantic, Lexical }, result.Select(chunk => chunk.DocumentId));
    }

    [Fact]
    public void RerankReturnsEmptyForEmptyCandidates()
    {
        var reranker = new Bm25ChunkReranker(Options.Create(new RetrievalOptions()));

        Assert.Empty(reranker.Rerank("retention period", [], 5));
    }
}
