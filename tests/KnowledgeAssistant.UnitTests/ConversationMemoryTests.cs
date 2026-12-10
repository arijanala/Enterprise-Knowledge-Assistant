using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;
using KnowledgeAssistant.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.UnitTests;

public sealed class ConversationMemoryTests
{
    private static readonly Guid DocumentId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private static AccessScope EmployeeScope() =>
        new("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string> { "employee" }, false);

    private static async Task<(AskQuestionHandler Handler, RecordingLlm Llm, RecordingSearch Search)> CreateHandlerAsync(
        RetrievalOptions options)
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        await repository.SaveAsync(new DocumentRecord(
            DocumentId, "tenant-a", "travel.md", "General", "tenant-a/x/travel.md",
            DocumentState.Ready, DateTimeOffset.UtcNow), default);
        await repository.ReplaceGrantsAsync(DocumentId, "tenant-a",
            [new DocumentGrant(DocumentId, PrincipalType.User, "alice", PermissionLevel.Read)], default);

        var search = new RecordingSearch();
        var llm = new RecordingLlm();
        var handler = new AskQuestionHandler(
            search,
            repository,
            llm,
            new Bm25ChunkReranker(Options.Create(options)),
            Options.Create(options),
            NullLogger<AskQuestionHandler>.Instance);
        return (handler, llm, search);
    }

    [Fact]
    public async Task FollowUpQuestionCarriesHistoryIntoThePrompt()
    {
        var (handler, llm, _) = await CreateHandlerAsync(new RetrievalOptions());
        var history = new[]
        {
            new ConversationTurn("What is the vacation policy?", "Employees receive 25 days."),
            new ConversationTurn("Does that apply to contractors?", "No, contractors are excluded.")
        };

        var result = await handler.HandleAsync(
            new AskRequest("And for managers?", null, history), EmployeeScope(), default);

        Assert.Equal("answered", result.Outcome);
        Assert.NotNull(llm.Request);
        Assert.Equal(2, llm.Request!.History!.Count);

        var prompt = RagPromptBuilder.Build(llm.Request);
        Assert.Contains("Conversation so far", prompt);
        Assert.Contains("Does that apply to contractors?", prompt);
        Assert.Contains("And for managers?", prompt);
        Assert.Contains("not evidence", prompt);
        // History never replaces this turn's authorized evidence.
        Assert.Contains("Travel requires manager approval.", prompt);
    }

    [Fact]
    public async Task HistoryOverTheTurnLimitIsRejected()
    {
        var (handler, _, _) = await CreateHandlerAsync(new RetrievalOptions { ConversationMaxTurns = 2 });
        var history = Enumerable.Range(0, 3)
            .Select(index => new ConversationTurn($"question {index}", $"answer {index}"))
            .ToArray();

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            handler.HandleAsync(new AskRequest("Follow-up?", null, history), EmployeeScope(), default));
    }

    [Fact]
    public async Task HistoryOverTheCharacterBudgetIsRejected()
    {
        var (handler, _, _) = await CreateHandlerAsync(new RetrievalOptions { ConversationMaxChars = 50 });
        var history = new[] { new ConversationTurn("A long question", new string('x', 40)) };

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            handler.HandleAsync(new AskRequest("Follow-up?", null, history), EmployeeScope(), default));
    }

    [Fact]
    public async Task RetrievalUsesTheLastTurnForFollowUpQuestions()
    {
        var (handler, _, search) = await CreateHandlerAsync(new RetrievalOptions());

        await handler.HandleAsync(
            new AskRequest("and for managers?", null,
                [new ConversationTurn("What is the travel policy?", "Manager approval is required.")]),
            EmployeeScope(), default);

        Assert.NotNull(search.Question);
        Assert.Contains("and for managers?", search.Question);
        Assert.Contains("What is the travel policy?", search.Question);
    }

    private sealed class RecordingSearch : IVectorSearch
    {
        public string? Question { get; private set; }

        public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(
            string question, AccessScope scope, int limit, CancellationToken ct)
        {
            Question = question;
            return Task.FromResult<IReadOnlyList<RetrievedChunk>>(
                [new RetrievedChunk(DocumentId, "travel.md", "Travel requires manager approval.", 0.9)]);
        }
    }

    private sealed class RecordingLlm : ILlmClient
    {
        public LlmRequest? Request { get; private set; }

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new LlmResponse("Manager approval is required.", "stub"));
        }
    }
}
