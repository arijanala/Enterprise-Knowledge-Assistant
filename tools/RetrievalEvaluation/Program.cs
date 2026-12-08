using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

CliOptions options;
try { options = CliOptions.Parse(args); }
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    CliOptions.PrintHelp();
    return 2;
}
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
if (options.Help)
{
    CliOptions.PrintHelp();
    return 0;
}

var token = Environment.GetEnvironmentVariable("KNOWLEDGE_API_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("Set KNOWLEDGE_API_TOKEN to a bearer token for the user being evaluated.");
    return 2;
}

EvaluationSuite suite;
try
{
    var json = await File.ReadAllTextAsync(options.CasesPath);
    suite = JsonSerializer.Deserialize<EvaluationSuite>(json, jsonOptions)
        ?? throw new JsonException("Evaluation file was empty.");
}
catch (Exception ex) when (ex is IOException or JsonException)
{
    Console.Error.WriteLine($"Could not read evaluation cases: {ex.Message}");
    return 2;
}

if (suite.Cases is null || suite.Cases.Count is < 1 or > 100)
{
    Console.Error.WriteLine("Evaluation suite must contain between 1 and 100 cases.");
    return 2;
}

if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri) ||
    baseUri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(baseUri.UserInfo) ||
    !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment) ||
    (baseUri.Scheme == "http" && !baseUri.IsLoopback))
{
    Console.Error.WriteLine("Base URL must be an absolute HTTPS URL (HTTP is allowed only for localhost) without credentials, query, or fragment.");
    return 2;
}

var endpoint = new Uri(new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/"), "api/chat/ask");
using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds) };
client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
var results = new List<CaseResult>(suite.Cases.Count);

for (var index = 0; index < suite.Cases.Count; index++)
{
    if (index > 0) await Task.Delay(TimeSpan.FromMilliseconds(2100)); // Stay below the API's 30/minute chat limit.
    var testCase = suite.Cases[index];
    if (string.IsNullOrWhiteSpace(testCase.Id) || string.IsNullOrWhiteSpace(testCase.Question) ||
        testCase.Question.Length > 2000 || testCase.RelevantDocumentIds is null)
    {
        Console.Error.WriteLine($"Case {index + 1} needs an id, a question (max 2000 characters), and relevantDocumentIds.");
        return 2;
    }

    AskResponse response;
    try
    {
        using var httpResponse = await client.PostAsJsonAsync(endpoint,
            new AskRequest(testCase.Question, options.K), jsonOptions);
        if (!httpResponse.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Case {index + 1} failed with HTTP {(int)httpResponse.StatusCode}.");
            return 2;
        }

        response = await httpResponse.Content.ReadFromJsonAsync<AskResponse>(jsonOptions)
                   ?? throw new JsonException("Chat API returned an empty response.");
    }
    catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
    {
        Console.Error.WriteLine($"Case {index + 1} could not be evaluated ({ex.GetType().Name}).");
        return 2;
    }

    Guid[] expectedIds;
    Guid[] forbiddenIds;
    try
    {
        expectedIds = ParseIds(testCase.RelevantDocumentIds);
        forbiddenIds = ParseIds(testCase.ForbiddenDocumentIds ?? []);
    }
    catch (FormatException)
    {
        Console.Error.WriteLine($"Case {index + 1} contains a malformed document ID.");
        return 2;
    }
    var expected = expectedIds.ToHashSet();
    var forbidden = forbiddenIds.ToHashSet();
    var ranked = response.Sources.Select(source => source.DocumentId).Distinct().Take(options.K).ToArray();
    var found = ranked.Count(expected.Contains);
    var precision = expected.Count == 0 ? (ranked.Length == 0 ? 1d : 0d) : found / (double)options.K;
    var recall = expected.Count == 0 ? 1d : found / (double)expected.Count;
    var reciprocalRank = expected.Count == 0 ? 1d : RankedReciprocalRank(ranked, expected);
    var ndcg = expected.Count == 0 ? 1d : RankedNdcg(ranked, expected);
    var keywordScore = testCase.ExpectedKeywords is { Length: > 0 }
        ? testCase.ExpectedKeywords.Count(keyword => response.Answer.Contains(keyword, StringComparison.OrdinalIgnoreCase)) / (double)testCase.ExpectedKeywords.Length
        : (string.IsNullOrWhiteSpace(response.Answer) ? 0d : 1d);
    var abstentionCorrect = testCase.Answerable ? response.Outcome == "answered" : response.Outcome == "no_evidence";
    var securityViolation = ranked.Any(forbidden.Contains) ||
        (testCase.ForbiddenMarkers ?? []).Any(marker => marker.Length > 0 && response.Answer.Contains(marker, StringComparison.OrdinalIgnoreCase));

    results.Add(new CaseResult(testCase.Id, response.Outcome, expected.Count, ranked.Length,
        precision, recall, reciprocalRank, ndcg, keywordScore, abstentionCorrect, securityViolation));
    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
        "{0,2}. Recall@{1}={2:F2} MRR@{1}={3:F2} nDCG@{1}={4:F2} Hit={5} {6}",
        index + 1, options.K, recall, reciprocalRank, ndcg, found > 0, testCase.Id));
}

var answerableResults = results.Where(result => result.ExpectedDocuments > 0).ToArray();
var report = new EvaluationReport(suite.Name, options.Label, baseUri.GetLeftPart(UriPartial.Authority), options.K,
    DateTimeOffset.UtcNow, results,
    answerableResults.Length == 0 ? 1 : answerableResults.Average(result => result.Precision),
    answerableResults.Length == 0 ? 1 : answerableResults.Average(result => result.Recall),
    answerableResults.Length == 0 ? 1 : answerableResults.Average(result => result.ReciprocalRank),
    answerableResults.Length == 0 ? 1 : answerableResults.Average(result => result.Ndcg),
    results.Average(result => result.AnswerRelevance),
    results.Average(result => result.AbstentionCorrect ? 1d : 0d),
    results.Count(result => result.SecurityViolation),
    answerableResults.Length == 0 ||
    (answerableResults.Average(result => result.Precision) >= 0.70 &&
     answerableResults.Average(result => result.Recall) >= 0.80 &&
     answerableResults.Average(result => result.ReciprocalRank) >= 0.60 &&
     answerableResults.Average(result => result.Ndcg) >= 0.70 &&
     results.Average(result => result.AnswerRelevance) >= 0.70 &&
     results.Average(result => result.AbstentionCorrect ? 1d : 0d) >= 0.90 &&
     results.All(result => !result.SecurityViolation)));

Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
    "\n{0}: Precision@{1}={2:F3} Recall@{1}={3:F3} MRR@{1}={4:F3} nDCG@{1}={5:F3} AnswerRelevance={6:F3} SecurityViolations={7} Passed={8}",
    suite.Name, options.K, report.MeanPrecision, report.MeanRecall, report.MeanReciprocalRank,
    report.MeanNdcg, report.MeanAnswerRelevance, report.SecurityViolations, report.Passed));

if (!string.IsNullOrWhiteSpace(options.OutputPath))
{
    var fullPath = Path.GetFullPath(options.OutputPath);
    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    await File.WriteAllTextAsync(fullPath, JsonSerializer.Serialize(report, jsonOptions));
    Console.WriteLine($"Report saved to {fullPath}");
}

return report.Passed ? 0 : 1;

static Guid[] ParseIds(IEnumerable<string> ids) => ids.Select(Guid.Parse).Distinct().ToArray();

static double RankedReciprocalRank(IReadOnlyList<Guid> ranked, IReadOnlySet<Guid> expected)
{
    for (var index = 0; index < ranked.Count; index++)
        if (expected.Contains(ranked[index])) return 1d / (index + 1);
    return 0;
}

static double RankedNdcg(IReadOnlyList<Guid> ranked, IReadOnlySet<Guid> expected)
{
    if (expected.Count == 0) return 1;
    var dcg = ranked.Select((id, index) => expected.Contains(id) ? 1d / Math.Log2(index + 2) : 0d).Sum();
    var ideal = Enumerable.Range(0, Math.Min(expected.Count, ranked.Count)).Sum(index => 1d / Math.Log2(index + 2));
    return ideal == 0 ? 0 : dcg / ideal;
}

sealed record EvaluationSuite(string Name, List<EvaluationCase> Cases);
sealed record EvaluationCase(string Id, string Question, string[] RelevantDocumentIds, string[]? ForbiddenDocumentIds,
    string[]? ExpectedKeywords, string[]? ForbiddenMarkers, bool Answerable = true);
sealed record AskRequest(string Question, int Limit);
sealed record AskResponse(string Answer, IReadOnlyList<SourceReference> Sources, string Outcome);
sealed record SourceReference(Guid DocumentId, string Name);
sealed record CaseResult(string Id, string Outcome, int ExpectedDocuments, int ReturnedDocuments,
    double Precision, double Recall, double ReciprocalRank, double Ndcg, double AnswerRelevance,
    bool AbstentionCorrect, bool SecurityViolation);
sealed record EvaluationReport(string Suite, string Label, string BaseUrl, int K, DateTimeOffset EvaluatedAtUtc,
    IReadOnlyList<CaseResult> Cases, double MeanPrecision, double MeanRecall, double MeanReciprocalRank,
    double MeanNdcg, double MeanAnswerRelevance, double AbstentionAccuracy, int SecurityViolations, bool Passed);

sealed class CliOptions
{
    public string CasesPath { get; private set; } = "tools/RetrievalEvaluation/evaluation/retrieval-cases.json";
    public string BaseUrl { get; private set; } = "http://localhost:5224";
    public string? OutputPath { get; private set; }
    public string Label { get; private set; } = "";
    public int K { get; private set; } = 5;
    public int TimeoutSeconds { get; private set; } = 120;
    public bool Help { get; private set; }

    public static CliOptions Parse(string[] args)
    {
        var result = new CliOptions();
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg is "--help" or "-h") { result.Help = true; continue; }
            if (index + 1 >= args.Length) throw new ArgumentException($"Missing value for {arg}.");
            var value = args[++index];
            switch (arg)
            {
                case "--cases": result.CasesPath = value; break;
                case "--base-url": result.BaseUrl = value; break;
                case "--out": result.OutputPath = value; break;
                case "--label": result.Label = value; break;
                case "-k": result.K = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--timeout": result.TimeoutSeconds = int.Parse(value, CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException($"Unknown option {arg}.");
            }
        }
        if (result.K is < 1 or > 50 || result.TimeoutSeconds is < 1 or > 600)
            throw new ArgumentException("K must be 1..50 and timeout must be 1..600 seconds.");
        return result;
    }

    public static void PrintHelp() => Console.WriteLine(
        "Usage: dotnet run --project tools/RetrievalEvaluation -- --cases <file> [--base-url <url>] [-k <count>] [--timeout <seconds>] [--label <name>] [--out <file>]\nSet KNOWLEDGE_API_TOKEN to a bearer token for the user being evaluated.");
}
