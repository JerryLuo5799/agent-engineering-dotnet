using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Tools;

/// <summary>一个片段：Id 用来引用（例如 policy#R2），Source 是哪份文档。</summary>
public sealed record Chunk(string Id, string Source, string Title, string Text);

public sealed record SearchHit(string Id, string Title, string Text, float Score);

/// <summary>
/// 第 12 期：RAG 的最小实现：切分 → 嵌入 → 检索。
/// 切分：按「## 」小节切，一节一个片段，小节标题开头的编号（R2、G1）就是片段 Id 的后半段。
/// 嵌入：每个片段算一次向量，存在内存里（文档很小，启动时现算）。
/// 检索：问题算向量，和每个片段算余弦相似度，取最高的 3 个。
/// app 里知识库只放规范（policy）：工单的状态是会变的，走业务查询，不放进知识库
/// （第 12 期实测：只靠检索 11-26 的导出，APP-45 已经解决了还被列进升级清单）。
/// </summary>
public sealed class KnowledgeBase
{
    public const int TopK = 3;
    public const string SearchName = "search_docs";
    public const string SearchDescription = "在知识库里检索工单处理规范的片段（状态含义、截止日期、升级规则等），返回最相关的 3 个片段，每个带 id。引用时写片段 id。";

    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddings;
    private readonly List<(Chunk Chunk, ReadOnlyMemory<float> Vector)> _index = [];

    private KnowledgeBase(IEmbeddingGenerator<string, Embedding<float>> embeddings) => _embeddings = embeddings;

    public IReadOnlyList<Chunk> Chunks => _index.Select(i => i.Chunk).ToList();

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

    public Chunk? Find(string id) => _index.Select(i => i.Chunk).FirstOrDefault(c => string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    public async Task<List<SearchHit>> SearchAsync(string query)
    {
        var q = (await _embeddings.GenerateAsync([LocalEmbeddings.QueryPrefix + query]))[0].Vector;
        return _index
            .Select(i => new SearchHit(i.Chunk.Id, i.Chunk.Title, i.Chunk.Text, LocalEmbeddings.Similarity(q.Span, i.Vector.Span)))
            .OrderByDescending(h => h.Score).Take(TopK).ToList();
    }

    /// <summary>给模型用的检索工具：返回片段 Id、标题、原文，回答里用 Id 引用。</summary>
    public AIFunction Tool() => AIFunctionFactory.Create(
        async ([Description("要查的内容，用一句话描述")] string query) =>
            (await SearchAsync(query)).Select(h => new { id = h.Id, title = h.Title, text = h.Text, score = Math.Round(h.Score, 3) }).ToList(),
        name: SearchName,
        description: SearchDescription);
}
