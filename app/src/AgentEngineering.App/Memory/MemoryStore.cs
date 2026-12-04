using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentEngineering.App.Memory;

/// <summary>一条记忆。Id 由应用分配，模型要删哪条就说 Id。</summary>
public sealed record MemoryItem(string Id, string Category, string Content, string Source);

/// <summary>磁盘上的记忆文件：下一个编号 + 全部条目。</summary>
public sealed record MemoryFile(int NextId, List<MemoryItem> Items);

/// <summary>模型要新增的一条：分类是枚举，随请求发出的 JSON Schema 里只有这三个值（第 11 期）。</summary>
public sealed record NewMemory(MemoryCategory Category, string Content);

/// <summary>
/// 模型的输出只说「新增哪几条、删除哪几条（按 Id）」，不重写整份列表。
/// 第 11 期的实测失败：让模型输出更新后的完整列表，第二次会话结束时它只写了新的一条，把以前的三条都丢了。
/// 现在合并由应用做，没提到的旧条目一定还在。
/// </summary>
public sealed record MemoryChanges(List<NewMemory> Add, List<string> Remove);

public enum MemoryCategory
{
    周报格式,
    工作信息,
    其他,
}

/// <summary>一次合并的结果：真正新增的、真正删掉的，以及被忽略的（重复的新增、不存在的 Id）。</summary>
public sealed record MergeResult(List<MemoryItem> Added, List<MemoryItem> Removed, List<string> Ignored);

/// <summary>
/// 第 11 期（自动提取）：跨会话记忆，每个用户一个 JSON 文件。会话结束后提取，新会话开始时放进系统指令。
/// 文件在磁盘上，进程退出、会话结束都没关系，下一个会话只认这个文件——这就是「跨会话」。
/// </summary>
public sealed class MemoryStore(string directory)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _lock = new();

    public string PathOf(string userId) => Path.Combine(directory, SafeName(userId) + ".json");

    public List<MemoryItem> List(string userId) => Read(userId).Items;

    /// <summary>应用按「新增 / 删除」合并：旧条目不丢，删除只删点名的，同样内容不重复加。</summary>
    public MergeResult Apply(string userId, MemoryChanges changes, string date)
    {
        lock (_lock)
        {
            var file = Read(userId);
            var added = new List<MemoryItem>();
            var removed = new List<MemoryItem>();
            var ignored = new List<string>();

            foreach (var id in (changes.Remove ?? []).Select(i => i.Trim()).Distinct())
            {
                var item = file.Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
                if (item is null)
                {
                    ignored.Add($"删除 {id}：没有这条记忆");
                    continue;
                }

                file.Items.Remove(item);
                removed.Add(item);
            }

            foreach (var add in changes.Add ?? [])
            {
                var content = (add.Content ?? "").Trim();
                if (content == "" || file.Items.Any(i => Normalize(i.Content) == Normalize(content)))
                {
                    ignored.Add($"新增「{content}」：内容为空或已经有了");
                    continue;
                }

                var item = new MemoryItem($"m{file.NextId}", add.Category.ToString(), content, date);
                file = file with { NextId = file.NextId + 1 };
                file.Items.Add(item);
                added.Add(item);
            }

            Write(userId, file);
            return new MergeResult(added, removed, ignored);
        }
    }

    /// <summary>用户在记忆列表里直接删一条。</summary>
    public bool Remove(string userId, string id) =>
        Apply(userId, new MemoryChanges([], [id]), "").Removed.Count > 0;

    public void Clear(string userId)
    {
        lock (_lock)
        {
            if (File.Exists(PathOf(userId)))
            {
                File.Delete(PathOf(userId));
            }
        }
    }

    private MemoryFile Read(string userId) =>
        File.Exists(PathOf(userId))
            ? JsonSerializer.Deserialize<MemoryFile>(File.ReadAllText(PathOf(userId)), Json) ?? new MemoryFile(1, [])
            : new MemoryFile(1, []);

    private void Write(string userId, MemoryFile file)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(PathOf(userId), JsonSerializer.Serialize(file, Json));
    }

    private static string Normalize(string s) => new(s.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)).ToArray());

    private static string SafeName(string userId) =>
        string.Concat(userId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
