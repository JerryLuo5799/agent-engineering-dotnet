using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep12.RagOrApi;

/// <summary>一个片段：Id 用来引用（例如 policy#R2），Source 是哪份文档。</summary>
public sealed record Chunk(string Id, string Source, string Title, string Text);

public sealed record SearchHit(string Id, string Title, string Text, float Score);

/// <summary>
/// RAG 的最小实现：切分 → 嵌入 → 检索。
/// 切分：按「## 」小节切，一节一个片段，小节标题开头的编号（R2、APP-42）就是片段 Id 的后半段。
/// 嵌入：每个片段算一次向量，存在内存里（文档很小，启动时现算）。
/// 检索：问题算向量，和每个片段比相似度，取最高的几个。
/// </summary>
public sealed class KnowledgeBase
{
    public const int TopK = 3;

    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddings;
    private readonly List<(Chunk Chunk, ReadOnlyMemory<float> Vector)> _index = [];

    public List<SearchHit> Searches { get; } = [];

    public IReadOnlyList<Chunk> Chunks => _index.Select(i => i.Chunk).ToList();

    private KnowledgeBase(IEmbeddingGenerator<string, Embedding<float>> embeddings) => _embeddings = embeddings;

    public static async Task<KnowledgeBase> BuildAsync(IEmbeddingGenerator<string, Embedding<float>> embeddings, params (string Source, string Markdown)[] documents)
    {
        var kb = new KnowledgeBase(embeddings);
        foreach (var (source, markdown) in documents)
        {
            foreach (var chunk in Split(source, markdown))
            {
                var vector = (await embeddings.GenerateAsync([chunk.Title + "\n" + chunk.Text]))[0].Vector;
                kb._index.Add((chunk, vector));
            }
        }

        return kb;
    }

    /// <summary>按「## 」小节切分；第一行标题里的第一个词当编号。</summary>
    public static List<Chunk> Split(string source, string markdown)
    {
        var chunks = new List<Chunk>();
        foreach (var section in markdown.Replace("\r\n", "\n").Split("\n## ").Skip(1))
        {
            var lines = section.Split('\n', 2);
            var title = lines[0].Trim();
            var code = title.Split(' ')[0];
            chunks.Add(new Chunk($"{source}#{code}", source, title, lines.Length > 1 ? lines[1].Trim() : ""));
        }

        return chunks;
    }

    public async Task<List<SearchHit>> SearchAsync(string query)
    {
        var q = (await _embeddings.GenerateAsync([LocalEmbeddings.QueryPrefix + query]))[0].Vector;
        var hits = _index
            .Select(i => new SearchHit(i.Chunk.Id, i.Chunk.Title, i.Chunk.Text, LocalEmbeddings.Similarity(q.Span, i.Vector.Span)))
            .OrderByDescending(h => h.Score).Take(TopK).ToList();
        Searches.AddRange(hits);
        return hits;
    }

    /// <summary>给模型用的检索工具：返回片段 Id、标题、原文，回答里用 Id 引用。</summary>
    public AITool Tool() => AIFunctionFactory.Create(
        async ([Description("要查的内容，用一句话描述")] string query) =>
            (await SearchAsync(query)).Select(h => new { id = h.Id, title = h.Title, text = h.Text, score = Math.Round(h.Score, 3) }),
        name: "search_docs",
        description: "在知识库里检索文档片段（规范、导出的资料），返回最相关的 3 个片段，每个带 id。引用时写片段 id。");
}
