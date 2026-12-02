using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep11.CrossSessionMemory;

/// <summary>一条记忆。Vector 只有语义检索用（存的是 embedding）。</summary>
public sealed record MemoryItem(string Id, string Category, string Content, string Source, float[]? Vector = null);

/// <summary>新会话开始时取出来的一条记忆；Score 是语义检索的相似度，其他做法没有。</summary>
public sealed record Hit(MemoryItem Item, float? Score);

/// <summary>记忆的写入和删除，用来打印和记录。</summary>
public sealed record MemoryEvent(string Strategy, string Kind, string Source, string Category, string Content);

/// <summary>
/// 三种做法共用：记忆存在磁盘上的一个 JSON 文件里（.data/ep11/…/&lt;做法&gt;.json），每次用都从文件读。
/// 会话结束、进程退出都没关系，下一个会话只认这个文件——这就是「跨会话」。
/// </summary>
public abstract class MemoryStrategy(string directory)
{
    public static readonly string[] Categories = ["周报格式", "工作信息", "其他"];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public abstract string Name { get; }

    public List<MemoryEvent> Events { get; } = [];

    public string FilePath => Path.Combine(directory, Name + ".json");

    public List<MemoryItem> Load() =>
        File.Exists(FilePath) ? JsonSerializer.Deserialize<List<MemoryItem>>(File.ReadAllText(FilePath), Json) ?? [] : [];

    protected void Save(List<MemoryItem> items)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(items, Json));
    }

    /// <summary>会话进行中，用户每说一句话（只有「手动保存」在这里写）。</summary>
    public virtual Task OnUserMessageAsync(string date, string text) => Task.CompletedTask;

    /// <summary>一次会话结束后，把这次会话写进记忆（「自动提取」和「语义检索」在这里写）。</summary>
    public virtual Task AfterSessionAsync(string date, IReadOnlyList<ChatMessage> transcript, IChatClient client) => Task.CompletedTask;

    /// <summary>新会话开始时，取出要放进上下文的记忆。</summary>
    public virtual Task<List<Hit>> RecallAsync(string request) => Task.FromResult(Load().Select(i => new Hit(i, null)).ToList());

    /// <summary>用户要求删除周报格式的偏好时，删掉哪些记忆。返回被删掉的。</summary>
    public abstract Task<List<MemoryItem>> ForgetAsync(string request, IChatClient client);

    public static MemoryStrategy Create(string name, string directory, LocalEmbeddings embeddings) => name switch
    {
        "manual" => new ManualMemory(directory),
        "auto" => new AutoMemory(directory),
        "retrieval" => new RetrievalMemory(directory, embeddings),
        _ => throw new ArgumentException($"没有这种做法：{name}"),
    };
}

/// <summary>
/// 做法一：手动保存。用户用「记住：」开头说的话，由应用原样存下来，不经过模型判断。
/// 删除也由用户自己来：在记忆列表里删掉跟周报有关的条目。
/// </summary>
public sealed class ManualMemory(string directory) : MemoryStrategy(directory)
{
    public const string Command = "记住：";

    public override string Name => "manual";

    public override Task OnUserMessageAsync(string date, string text)
    {
        if (text.StartsWith(Command))
        {
            var items = Load();
            var content = text[Command.Length..].Trim();
            items.Add(new MemoryItem($"m{items.Count + 1}", "", content, date));
            Save(items);
            Events.Add(new MemoryEvent(Name, "write", date, "", content));
        }

        return Task.CompletedTask;
    }

    public override Task<List<MemoryItem>> ForgetAsync(string request, IChatClient client)
    {
        var items = Load();
        var removed = items.Where(i => i.Content.Contains("周报")).ToList();
        Save(items.Except(removed).ToList());
        Events.AddRange(removed.Select(i => new MemoryEvent(Name, "delete", i.Source, "", i.Content)));
        return Task.FromResult(removed);
    }
}

/// <summary>做法二：自动提取。每次会话结束后，让模型从这次会话里提取以后还用得上的偏好和事实，更新整份记忆。</summary>
public sealed class AutoMemory(string directory) : MemoryStrategy(directory)
{
    public const string Prompt = """
        你负责维护用户的长期记忆。根据【已有记忆】和【本次会话】，输出更新后的完整记忆列表。
        每条记忆选一个分类（周报格式：用户要求周报怎么写；工作信息：用户的岗位、负责的工作；其他），内容写成一句话，单独拿出来也看得懂。
        只记以后的会话里还用得上的偏好和长期事实；一次性的安排（比如某天请假、某次会议）不要记。
        用户改变了以前的偏好时，以新的为准；用户要求删掉或不再使用的，从列表里去掉。
        """;

    public override string Name => "auto";

    /// <summary>
    /// 分类是枚举：随请求发出的 JSON Schema 里只有这三个值。分类只用来显示，删除不靠它（见 ForgetAsync）。
    /// </summary>
    public enum MemoryCategory
    {
        周报格式,
        工作信息,
        其他,
    }

    public sealed record Extracted(List<ExtractedItem> Memories);

    public sealed record ExtractedItem(MemoryCategory Category, string Content);

    public override async Task AfterSessionAsync(string date, IReadOnlyList<ChatMessage> transcript, IChatClient client)
    {
        var old = Load();
        var input = $"【已有记忆】\n{JsonSerializer.Serialize(old.Select(i => new { i.Category, i.Content }), Json)}\n\n【本次会话（{date}）】\n{Transcript(transcript)}";
        // GetResponseAsync<T>：按 Extracted 生成 JSON Schema 随请求发出，回来再反序列化（第 02 期讲过）
        var response = await client.GetResponseAsync<Extracted>([new(ChatRole.System, Prompt), new(ChatRole.User, input)], Json);
        var extracted = response.Result.Memories ?? [];
        var items = extracted.Select((e, i) =>
        {
            var same = old.FirstOrDefault(o => o.Content == e.Content);
            return same ?? new MemoryItem($"a{i + 1}", e.Category.ToString(), e.Content, date);
        }).ToList();
        foreach (var item in items.Where(i => !old.Any(o => o.Content == i.Content)))
        {
            Events.Add(new MemoryEvent(Name, "write", date, item.Category, item.Content));
        }

        foreach (var item in old.Where(o => !items.Any(i => i.Content == o.Content)))
        {
            Events.Add(new MemoryEvent(Name, "drop", date, item.Category, item.Content));
        }

        Save(items);
    }

    /// <summary>
    /// 删除也交给提取这一步：把用户的删除请求当成一次会话，让模型更新整份记忆。
    /// 前两版按分类删：分类是字符串时，模型有时把「周报格式、工作信息 或 其他」原样抄进分类；
    /// 改成枚举后，模型又常把偏好归到「工作信息」——分类是模型的判断，按它删就会漏。
    /// </summary>
    public override async Task<List<MemoryItem>> ForgetAsync(string request, IChatClient client)
    {
        var before = Load();
        await AfterSessionAsync(Script.Today, [new ChatMessage(ChatRole.User, request)], client);
        var after = Load();
        var removed = before.Where(b => !after.Any(a => a.Content == b.Content)).ToList();
        return removed;
    }

    public static string Transcript(IEnumerable<ChatMessage> messages) =>
        string.Join("\n", messages.Where(m => m.Role == ChatRole.User || (m.Role == ChatRole.Assistant && m.Text != ""))
            .Select(m => $"{(m.Role == ChatRole.User ? "用户" : "助手")}：{m.Text}"));
}

/// <summary>
/// 做法三：语义检索。会话结束后，把用户说过的每句话算成向量存起来；
/// 新会话开始时，拿新的请求去找最相似的几句（最多 3 句，相似度不低于 Threshold），放进上下文。
/// </summary>
public sealed class RetrievalMemory(string directory, LocalEmbeddings embeddings) : MemoryStrategy(directory)
{
    public const int TopK = 3;
    public const float Threshold = 0.5f;

    public override string Name => "retrieval";

    public override async Task AfterSessionAsync(string date, IReadOnlyList<ChatMessage> transcript, IChatClient client)
    {
        var items = Load();
        foreach (var message in transcript.Where(m => m.Role == ChatRole.User))
        {
            var vector = (await embeddings.GenerateAsync([message.Text]))[0].Vector.ToArray();
            items.Add(new MemoryItem($"r{items.Count + 1}", "", message.Text, date, vector));
            Events.Add(new MemoryEvent(Name, "write", date, "", message.Text));
        }

        Save(items);
    }

    public async Task<List<Hit>> ScoreAllAsync(string request)
    {
        var query = (await embeddings.GenerateAsync([LocalEmbeddings.QueryPrefix + request]))[0].Vector;
        return Load().Select(i => new Hit(i, LocalEmbeddings.Similarity(query.Span, i.Vector))).OrderByDescending(h => h.Score).ToList();
    }

    public override async Task<List<Hit>> RecallAsync(string request) =>
        (await ScoreAllAsync(request)).Where(h => h.Score >= Threshold).Take(TopK).ToList();

    /// <summary>没有分类可按，只能用删除请求去检索：相似度不低于 Threshold 的都删掉。</summary>
    public override async Task<List<MemoryItem>> ForgetAsync(string request, IChatClient client)
    {
        var removed = (await ScoreAllAsync(request)).Where(h => h.Score >= Threshold).Select(h => h.Item).ToList();
        Save(Load().Where(i => !removed.Any(r => r.Id == i.Id)).ToList());
        Events.AddRange(removed.Select(i => new MemoryEvent(Name, "delete", i.Source, "", i.Content)));
        return removed;
    }
}
