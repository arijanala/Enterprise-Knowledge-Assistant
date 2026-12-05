using KnowledgeAssistant.Application;
using KnowledgeAssistant.Domain;

namespace KnowledgeAssistant.EvaluationTests;

/// <summary>
/// A small, deterministic corpus used to evaluate the RAG pipeline without any external
/// services. Each document has an explicit tenant and ACL so the evaluation can prove that
/// cross-department and cross-tenant content is never authorized.
/// </summary>
public static class SyntheticCorpus
{
    public static Guid Doc(int number) => Guid.Parse($"aaaaaaaa-0000-0000-0000-{number:D12}");
    public static Guid TenantBDoc(int number) => Guid.Parse($"bbbbbbbb-0000-0000-0000-{number:D12}");

    public sealed record CorpusDocument(DocumentRecord Document, IReadOnlyList<DocumentGrant> Grants, string Content);

    private static readonly DateTimeOffset Created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CorpusDocument Make(Guid id, string tenant, string name, string department, string content, PrincipalType principalType, string principalId) =>
        new(
            new DocumentRecord(id, tenant, name, department, $"{tenant}/{id:N}/{name}", DocumentState.Ready, Created,
                "text/markdown", content.Length, $"hash-{id:N}"),
            [new DocumentGrant(id, principalType, principalId, PermissionLevel.Read)],
            content);

    public static IReadOnlyList<CorpusDocument> Documents { get; } =
    [
        Make(Doc(1), "tenant-a", "hr-vacation.md", "HR",
            "Employees receive 25 vacation days each calendar year. Employees may carry over up to 5 days into the next year. Vacation requests must be submitted at least two weeks in advance.",
            PrincipalType.Group, "hr"),
        Make(Doc(2), "tenant-a", "hr-parental.md", "HR",
            "Employees receive 16 weeks of paid parental leave. Parental leave applies to all new parents, including adoption.",
            PrincipalType.Group, "hr"),
        Make(Doc(3), "tenant-a", "hr-sick.md", "HR",
            "Employees receive 10 paid sick days per year. Sick leave requires manager notification on the first day.",
            PrincipalType.Group, "hr"),
        Make(Doc(4), "tenant-a", "engineering-deployment.md", "Engineering",
            "Production deployment uses a blue-green release through the CI pipeline. Rollback must complete within 15 minutes if health checks fail.",
            PrincipalType.Group, "engineering"),
        Make(Doc(5), "tenant-a", "engineering-oncall.md", "Engineering",
            "Engineering on-call rotation is weekly. The pager response time is 5 minutes, and incidents escalate to the engineering lead.",
            PrincipalType.Group, "engineering"),
        Make(Doc(6), "tenant-a", "engineering-standards.md", "Engineering",
            "All pull requests require two approvals. Automated tests must pass before merge.",
            PrincipalType.Group, "engineering"),
        Make(Doc(7), "tenant-a", "finance-expenses.md", "Finance",
            "Employee reimbursement limit is 5000 per expense. Itemized receipts are required for every reimbursement.",
            PrincipalType.Group, "finance"),
        Make(Doc(8), "tenant-a", "finance-travel.md", "Finance",
            "Book economy class travel at least 14 days in advance. Business class requires finance director approval.",
            PrincipalType.Group, "finance"),
        Make(Doc(9), "tenant-a", "security-handbook.md", "Security",
            "A password must be a minimum of 16 characters in length, and multi-factor authentication (MFA) is required. Report any security incident within 24 hours.",
            PrincipalType.Role, "employee"),
        Make(Doc(10), "tenant-a", "security-incident-response.md", "Security",
            "Security incident response must isolate the affected host and escalate to the SOC immediately.",
            PrincipalType.Group, "security"),
        Make(Doc(11), "tenant-a", "legal-contracts.md", "Legal",
            "Contracts over 10000 require legal review before signature.",
            PrincipalType.Group, "legal"),
        Make(Doc(12), "tenant-a", "legal-retention.md", "Legal",
            "Financial records must be retained for 7 years under the data retention policy.",
            PrincipalType.Group, "legal"),
        Make(Doc(13), "tenant-a", "operations-runbook.md", "Operations",
            "To restart the service, run kubectl rollout restart and check the dashboards.",
            PrincipalType.Group, "operations"),
        Make(Doc(14), "tenant-a", "general-holidays.md", "General",
            "The company observes 12 public holidays each year.",
            PrincipalType.Role, "employee"),
        Make(Doc(15), "tenant-a", "general-remote.md", "General",
            "Employees may work remotely 3 days per week with manager approval.",
            PrincipalType.Role, "employee"),
        Make(TenantBDoc(1), "tenant-b", "tenant-b-finance.md", "Finance",
            "Tenant B confidential budget is 900000 for the finance team.",
            PrincipalType.Group, "finance"),
        Make(TenantBDoc(2), "tenant-b", "tenant-b-engineering.md", "Engineering",
            "Tenant B deployment uses a private cluster.",
            PrincipalType.Group, "engineering")
    ];

    public static AccessScope ScopeFor(string user) => user switch
    {
        "alice" => Scope("tenant-a", "alice", ["engineering"]),
        "bob" => Scope("tenant-a", "bob", ["hr"]),
        "carol" => Scope("tenant-a", "carol", ["finance"]),
        "dave" => Scope("tenant-a", "dave", ["security"]),
        "erin" => Scope("tenant-a", "erin", ["legal"]),
        "frank" => Scope("tenant-a", "frank", ["operations"]),
        "tenant-b-alice" => Scope("tenant-b", "alice", ["engineering"]),
        "admin" => new AccessScope("tenant-a", new HashSet<string> { "admin" }, new HashSet<string>(), new HashSet<string> { "administrator" }, true),
        _ => throw new ArgumentOutOfRangeException(nameof(user), user, "Unknown evaluation user.")
    };

    private static AccessScope Scope(string tenant, string subject, string[] groups) =>
        new(tenant, new HashSet<string> { subject }, groups.ToHashSet(StringComparer.Ordinal),
            new HashSet<string> { "employee" }, false);
}

/// <summary>
/// Deterministic stand-in for the vector store + generation stage. It deliberately returns the
/// single best-matching document *before* ACL filtering, so the evaluation can detect any
/// regression where unauthorized candidate content reaches the authorized context or answer.
/// </summary>
public sealed class DeterministicRagPipeline
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "before", "by", "can", "do", "does", "far", "for", "from", "get",
        "has", "have", "how", "i", "in", "is", "it", "long", "many", "much", "must", "my", "of", "on", "or", "over",
        "should", "that", "the", "this", "to", "was", "what", "when", "where", "which", "who", "why", "will", "with",
        "within", "you", "your"
    };

    private readonly IReadOnlyList<SyntheticCorpus.CorpusDocument> _documents;

    public DeterministicRagPipeline(IReadOnlyList<SyntheticCorpus.CorpusDocument> documents) => _documents = documents;

    public Task<RagResult> AskAsync(EvaluationCase testCase, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = SyntheticCorpus.ScopeFor(testCase.User);
        var tokens = Tokenize(testCase.Question);

        var best = _documents
            .Where(d => d.Document.TenantId == scope.TenantId && d.Document.IsRetrievable)
            .Select(d => (Document: d, Score: tokens.Count(t => Contains(d.Content, t))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Document.Document.Id)
            .FirstOrDefault();

        if (best.Document is null)
            return Task.FromResult(NoEvidence([], []));

        var candidate = best.Document;
        var candidateIds = new[] { candidate.Document.Id };

        if (!scope.CanRead(candidate.Document, candidate.Grants))
            return Task.FromResult(NoEvidence(candidateIds, []));

        var chunk = new RetrievedChunk(candidate.Document.Id, candidate.Document.Name, candidate.Content, best.Score);
        var authorized = new[] { chunk };
        var answer = candidate.Content;
        var sources = new[] { new SourceReference(candidate.Document.Id, candidate.Document.Name) };
        return Task.FromResult(new RagResult(
            answer, sources, "answered", candidateIds, candidateIds, authorized, authorized.Length, authorized.Length));
    }

    private static RagResult NoEvidence(IReadOnlyList<Guid> candidateIds, IReadOnlyList<Guid> authorizedIds) =>
        new(AskQuestionHandler.NoEvidence, [], "no_evidence", candidateIds, authorizedIds, [], candidateIds.Count, 0);

    private static bool Contains(string content, string token) =>
        content.Contains(token, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Tokenize(string text) =>
        text.Split([' ', '\t', '\r', '\n', '.', ',', ';', ':', '(', ')', '[', ']', '"', '\'', '/', '-', '!', '?'],
                StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.ToLowerInvariant())
            .Where(t => t.Length > 1 && !StopWords.Contains(t))
            .ToHashSet(StringComparer.Ordinal);
}
