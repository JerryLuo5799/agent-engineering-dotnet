namespace AgentEngineering.Ep13.VerifiableCitations;

/// <summary>一份文档：Key 是应用给的字母（A、B…），Title、Date、Version 来自文档开头。</summary>
public sealed record Document(string Key, string Title, string Date, string Version, IReadOnlyList<Passage> Passages)
{
    public string FullText => string.Join("\n\n", Passages.Select(p => p.Text));
}

/// <summary>一个片段：Id 由应用分配（文档字母 + 段落序号，例如 C3），不让模型自己起名字。</summary>
public sealed record Passage(string Id, string DocKey, string Text);

/// <summary>
/// 本期的六份文档（手写样例，嵌入资源）：评审会纪要、同一次周会的初稿和修订版（上线日期冲突）、
/// 沿用旧日期的周报、无关纪要、发布窗口登记。
/// </summary>
public static class Sources
{
    public static readonly IReadOnlyList<Document> All = Load();

    public static Passage? Find(string id) => All.SelectMany(d => d.Passages).FirstOrDefault(p => p.Id == id.Trim().Trim('[', ']'));

    public static Document Doc(Passage p) => All.Single(d => d.Key == p.DocKey);

    private static List<Document> Load()
    {
        var assembly = typeof(Sources).Assembly;
        return assembly.GetManifestResourceNames().Where(n => n.EndsWith(".md")).Order()
            .Select(name =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
                return Parse(name[..1], reader.ReadToEnd());
            })
            .ToList();
    }

    /// <summary>第一行「# 标题」，第二行「日期：…」，第三行「版本：…」，后面每个空行分隔的段落是一个片段。</summary>
    public static Document Parse(string key, string markdown)
    {
        var blocks = markdown.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var head = blocks[0].Split('\n');
        var title = head[0].TrimStart('#', ' ');
        var date = head[1].Replace("日期：", "").Trim();
        var version = head.Length > 2 ? head[2].Replace("版本：", "").Trim() : "";
        var passages = blocks.Skip(1).Select((text, i) => new Passage($"{key}{i + 1}", key, text)).ToList();
        return new Document(key, title, date, version, passages);
    }

    /// <summary>不带编号：整份文档原样给模型（self 模式）。</summary>
    public static string AsPlainDocuments() =>
        string.Join("\n\n", All.Select(d => $"《{d.Title}》（{d.Date}）\n{d.FullText}"));

    /// <summary>带编号：每份文档一行标题和日期，下面每个片段前面是应用分配的 id（ids、checked 模式）。</summary>
    public static string AsNumberedPassages() =>
        string.Join("\n\n", All.Select(d => $"文档 {d.Key}：《{d.Title}》（{d.Date}）\n" + string.Join("\n", d.Passages.Select(p => $"[{p.Id}] {p.Text}"))));
}
