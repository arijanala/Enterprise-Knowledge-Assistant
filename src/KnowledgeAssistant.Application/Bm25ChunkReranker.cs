using System.Text.RegularExpressions;
using KnowledgeAssistant.Domain;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.Application;

/// <summary>
/// Local, deterministic BM25 reranker. It reorders a bounded candidate set without another
/// model call; the incoming order is retained for ties and for queries with no lexical overlap.
/// </summary>
public sealed class Bm25ChunkReranker(IOptions<RetrievalOptions> options) : IChunkReranker
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "can", "do", "for", "from", "had", "has", "have",
        "how", "i", "in", "into", "is", "it", "its", "of", "on", "or", "our", "that", "the", "their", "them",
        "there", "these", "this", "those", "to", "was", "were", "what", "when", "where", "which", "who", "with",
        "would", "you", "your"
    };

    private static readonly Regex TokenPattern = new("[\\p{L}\\p{N}]{2,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public IReadOnlyList<RetrievedChunk> Rerank(string question, IReadOnlyList<RetrievedChunk> candidates, int limit)
    {
        if (candidates.Count == 0 || limit <= 0) return [];

        var retrievalOptions = options.Value;
        var terms = Tokenize(question);
        if (terms.Length == 0) return candidates.Take(limit).ToArray();

        var scored = Score(question, candidates);
        var bm25Ranks = scored
            .Select((item, index) => (item.Score, OriginalRank: index))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.OriginalRank)
            .Select((item, index) => (item.OriginalRank, Rank: index + 1))
            .OrderBy(item => item.OriginalRank)
            .Select(item => item.Rank)
            .ToArray();

        // RRF keeps semantic/hybrid ordering useful when BM25 has little lexical evidence.
        return scored.Select((item, index) =>
                (item.Chunk, item.Score, OriginalRank: index + 1, RerankRank: bm25Ranks[index]))
            .Select(item => (item.Chunk,
                Score: (1d / (retrievalOptions.RrfRankConstant + item.OriginalRank)) + (retrievalOptions.RerankWeight / (retrievalOptions.RrfRankConstant + item.RerankRank)),
                item.OriginalRank))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.OriginalRank)
            .Take(limit)
            .Select(item => item.Chunk with { Score = Math.Round(item.Score, 6) })
            .ToArray();
    }

    /// <summary>Returns BM25 scores in candidate order. Shared with the Qdrant lexical branch.</summary>
    public static IReadOnlyList<(RetrievedChunk Chunk, double Score)> Score(
        string question,
        IReadOnlyList<RetrievedChunk> candidates,
        double k1 = 1.5,
        double b = 0.75)
    {
        var queryTerms = Tokenize(question).Distinct(StringComparer.Ordinal).ToArray();
        if (queryTerms.Length == 0 || candidates.Count == 0)
            return candidates.Select(chunk => (chunk, 0d)).ToArray();

        var tokenized = candidates.Select(candidate => Tokenize(candidate.Text)).ToArray();
        var averageLength = Math.Max(1d, tokenized.Average(tokens => tokens.Length));
        var documentFrequency = queryTerms.ToDictionary(term => term,
            term => tokenized.Count(tokens => tokens.Contains(term, StringComparer.Ordinal)), StringComparer.Ordinal);
        var scores = new List<(RetrievedChunk Chunk, double Score)>(candidates.Count);

        for (var index = 0; index < candidates.Count; index++)
        {
            var tokens = tokenized[index];
            var frequencies = tokens.GroupBy(token => token, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            var score = 0d;
            foreach (var term in queryTerms)
            {
                if (!frequencies.TryGetValue(term, out var frequency)) continue;
                var df = documentFrequency[term];
                var idf = Math.Log(1d + (candidates.Count - df + 0.5d) / (df + 0.5d));
                var denominator = frequency + k1 * (1d - b + b * tokens.Length / averageLength);
                score += idf * frequency * (k1 + 1d) / denominator;
            }

            if (score > 0 && candidates[index].Text.Contains(question.Trim(), StringComparison.OrdinalIgnoreCase))
                score += 1d;
            scores.Add((candidates[index], score));
        }

        return scores;
    }

    public static string[] Tokenize(string text) => TokenPattern.Matches(text)
        .Select(match => match.Value.ToLowerInvariant())
        .Where(token => !StopWords.Contains(token))
        .ToArray();
}
