using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Memory;

/// <summary>
/// 第 11 期：让模型从一次会话里提取以后还用得上的偏好和长期事实，只输出「新增 / 删除」，由 MemoryStore 合并。
/// 删除请求（「周报格式的偏好都删掉」）走同一条路：把请求当成一次会话交给模型，让它列出要删的条目 Id。
/// 不按分类删：第 11 期试过，分类是模型的判断，模型常把偏好归到「工作信息」，按分类删就会漏。
/// </summary>
public sealed class MemoryExtractor(IChatClient client, MemoryStore store)
{
    public const string Prompt = """
        你负责维护用户的长期记忆。根据【已有记忆】和【本次会话】，只输出变化：
        add：要新增的记忆。每条选一个分类（周报格式：用户要求周报怎么写；工作信息：用户的岗位、负责的工作；其他），内容写成一句话，单独拿出来也看得懂。
        remove：要删掉的已有记忆的 id（只写 id，不要重写已有记忆）。
        只记以后的会话里还用得上的偏好和长期事实；一次性的安排（比如某天请假、某次会议）不要记；已经有的不要重复新增。
        用户改变了以前的偏好时：删掉旧的那条（写它的 id），再新增新的。
        用户要求删掉或不再使用某类偏好时：把内容属于那一类的所有已有记忆的 id 都写进 remove，不管它们的分类标成什么。
        没有变化时 add 和 remove 都输出空列表。
        """;

    /// <summary>会话结束（或用户要求时）：从这次会话提取记忆。</summary>
    public Task<MergeResult> ExtractAsync(string userId, IEnumerable<ChatMessage> transcript, string date, CancellationToken ct = default) =>
        RunAsync(userId, $"【本次会话（{date}）】\n{Transcript(transcript)}", date, ct);

    /// <summary>用户直接说要删什么：和提取走同一条路。</summary>
    public Task<MergeResult> ForgetAsync(string userId, string request, string date, CancellationToken ct = default) =>
        RunAsync(userId, $"【本次会话（{date}）】\n用户：{request}", date, ct);

    private async Task<MergeResult> RunAsync(string userId, string session, string date, CancellationToken ct)
    {
        var existing = store.List(userId);
        var input = $"【已有记忆】\n{JsonSerializer.Serialize(existing.Select(i => new { i.Id, i.Category, i.Content }), MemoryStore.Json)}\n\n{session}";
        // GetResponseAsync<T>：按 MemoryChanges 生成 JSON Schema 随请求发出，回来再反序列化（第 02 期）
        var response = await client.GetResponseAsync<MemoryChanges>([new(ChatRole.System, Prompt), new(ChatRole.User, input)], MemoryStore.Json, cancellationToken: ct);
        return store.Apply(userId, response.Result ?? new MemoryChanges([], []), date);
    }

    public static string Transcript(IEnumerable<ChatMessage> messages) =>
        string.Join("\n", messages.Where(m => m.Role == ChatRole.User || (m.Role == ChatRole.Assistant && m.Text != ""))
            .Select(m => $"{(m.Role == ChatRole.User ? "用户" : "助手")}：{m.Text}"));
}
