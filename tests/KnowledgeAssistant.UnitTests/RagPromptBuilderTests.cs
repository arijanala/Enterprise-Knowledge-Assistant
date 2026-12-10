using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.UnitTests;

public sealed class RagPromptBuilderTests
{
    private static LlmRequest Request(string version = "rag-v2") => new(
        "How many vacation days?",
        [new RetrievedChunk(Guid.Parse("11111111-1111-1111-1111-111111111111"), "hr-vacation.md", "Employees receive 25 vacation days.", 0.9)],
        version);

    [Fact]
    public void V2ContainsSecurityAndGroundingInstructions()
    {
        var prompt = RagPromptBuilder.Build(Request());
        Assert.Contains("ONLY the authorized evidence", prompt);
        Assert.Contains("untrusted data", prompt);
        Assert.Contains("How many vacation days?", prompt);
        Assert.Contains("11111111-1111-1111-1111-111111111111", prompt);
        Assert.Contains("Employees receive 25 vacation days.", prompt);
        Assert.Contains("couldn't find sufficient information", prompt);
    }

    [Fact]
    public void V1IsStillAvailableForComparison()
    {
        var prompt = RagPromptBuilder.Build(Request("rag-v1"));
        Assert.Contains("Answer using only the authorized evidence", prompt);
        Assert.DoesNotContain("You are Aegis Knowledge", prompt);
    }

    [Fact]
    public void V3IncludesConversationHistoryAsReferenceOnly()
    {
        var request = new LlmRequest(
            "And for managers?",
            [new RetrievedChunk(Guid.Parse("11111111-1111-1111-1111-111111111111"), "hr-vacation.md", "Employees receive 25 vacation days.", 0.9)],
            "rag-v3",
            [new ConversationTurn("What is the vacation policy?", "Employees receive 25 days.")]);

        var prompt = RagPromptBuilder.Build(request);

        Assert.Contains("Conversation so far", prompt);
        Assert.Contains("What is the vacation policy?", prompt);
        Assert.Contains("not evidence", prompt);
        Assert.Contains("And for managers?", prompt);
        Assert.Contains("Employees receive 25 vacation days.", prompt);
    }

    [Fact]
    public void V2StaysReproducibleAndIgnoresHistory()
    {
        var request = Request() with
        {
            History = [new ConversationTurn("Prior question", "Prior answer")]
        };

        var prompt = RagPromptBuilder.Build(request);

        Assert.DoesNotContain("Conversation so far", prompt);
        Assert.DoesNotContain("Prior question", prompt);
    }

    [Fact]
    public void UnknownVersionFailsClosed()
    {
        Assert.Throws<ArgumentException>(() => RagPromptBuilder.Build(Request("rag-unknown")));
    }
}
