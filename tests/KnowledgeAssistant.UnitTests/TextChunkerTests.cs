using KnowledgeAssistant.Application;
using KnowledgeAssistant.Infrastructure;
using Microsoft.Extensions.Options;

namespace KnowledgeAssistant.UnitTests;

public sealed class TextChunkerTests
{
    private static TextChunker Chunker(int size = 200, int overlap = 40) =>
        new(Options.Create(new IngestionOptions { ChunkSizeChars = size, ChunkOverlapChars = overlap }));

    [Fact]
    public void ShortTextProducesOneChunk()
    {
        var chunks = Chunker().Chunk("A short policy sentence.");
        Assert.Single(chunks);
        Assert.Equal("A short policy sentence.", chunks[0]);
    }

    [Fact]
    public void EmptyTextProducesNoChunks()
    {
        Assert.Empty(Chunker().Chunk("   "));
    }

    [Fact]
    public void LongTextProducesBoundedChunks()
    {
        var sentence = "Employees must complete the security training before accessing production systems. ";
        var text = string.Concat(Enumerable.Repeat(sentence, 40));
        var chunks = Chunker(size: 300, overlap: 60).Chunk(text);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.True(chunk.Length <= 300, $"Chunk length {chunk.Length} exceeded 300."));
        Assert.All(chunks, chunk => Assert.False(string.IsNullOrWhiteSpace(chunk)));
    }

    [Fact]
    public void OverlapRetainsContextBetweenChunks()
    {
        var text = string.Join(' ', Enumerable.Range(0, 200).Select(i => $"word{i}"));
        var chunks = Chunker(size: 250, overlap: 60).Chunk(text);
        Assert.True(chunks.Count > 1);
        var lastWord = chunks[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];
        Assert.Contains(lastWord, chunks[1]);
    }

    [Fact]
    public void VeryLongWordIsSplit()
    {
        var word = new string('a', 900);
        var chunks = Chunker(size: 200, overlap: 20).Chunk(word);
        Assert.True(chunks.Count >= 4);
        Assert.All(chunks, chunk => Assert.True(chunk.Length <= 200));
    }
}
