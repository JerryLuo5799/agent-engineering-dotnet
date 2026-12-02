using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep06.RunEvents;

/// <summary>
/// 一条运行事件：同一次 Run 的所有事件带同一个 RunId，Seq 从 1 递增，AtMs 是从 Run 开始算的毫秒数。
/// Type 是事件类型：run.started / model.started / text.delta / tool.started / tool.completed / run.completed / run.failed。
/// </summary>
public sealed record AgentEvent(string RunId, int Seq, long AtMs, string Type, JsonElement Data);

/// <summary>
/// 流式的手写工具循环：一边从模型拿增量，一边把发生的事变成类型化事件交出去。
/// 页面怎么展示（整段、只有文字、文字加进度）由调用方决定，Agent 只负责如实报告。
/// </summary>
public sealed class StreamingAgent(IChatClient client, TicketTools tools, DateOnly today, int maxModelCalls = 6)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };

    private string Instructions =>
        $"你是项目周报助手，用工具查询工单后回答。今天是 {today:yyyy-MM-dd}。" +
        "汇总阻塞项时，先查出阻塞的工单，再查它依赖哪些工单。回答用中文纯文本，不用 Markdown，五句话以内。";

    public async IAsyncEnumerable<AgentEvent> RunAsync(string question, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var runId = $"run_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}";
        var watch = Stopwatch.StartNew();
        var seq = 0;
        AgentEvent E(string type, object data) => new(runId, ++seq, watch.ElapsedMilliseconds, type, JsonSerializer.SerializeToElement(data, Json));

        yield return E("run.started", new { question });

        List<ChatMessage> messages = [new(ChatRole.System, Instructions), new(ChatRole.User, question)];
        var toolList = tools.All();
        var functions = toolList.OfType<AIFunction>().ToDictionary(f => f.Name);
        var answer = new StringBuilder();
        var toolCalls = 0;

        for (var round = 1; round <= maxModelCalls; round++)
        {
            yield return E("model.started", new { round });
            var updates = new List<ChatResponseUpdate>();
            var options = round < maxModelCalls ? new ChatOptions { Tools = toolList } : null;
            await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                updates.Add(update);
                if (!string.IsNullOrEmpty(update.Text))
                {
                    answer.Append(update.Text);
                    yield return E("text.delta", new { text = update.Text });
                }
            }

            var response = updates.ToChatResponse();
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                yield return E("run.completed", new { answer = answer.ToString(), modelCalls = round, toolCalls });
                yield break;
            }

            // 模型要工具：中间轮次可能先吐了几句「我先查一下」，这些文字也已经推给页面了。
            messages.AddRange(response.Messages);
            foreach (var call in calls)
            {
                var args = JsonSerializer.Serialize(call.Arguments, Json);
                yield return E("tool.started", new { callId = call.CallId, name = call.Name, arguments = args });
                var started = watch.ElapsedMilliseconds;
                object? result = functions.TryGetValue(call.Name, out var f)
                    ? await f.InvokeAsync(new AIFunctionArguments(call.Arguments), cancellationToken)
                    : new { error = $"没有名为 {call.Name} 的工具" };
                toolCalls++;
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
                yield return E("tool.completed", new { callId = call.CallId, name = call.Name, ms = watch.ElapsedMilliseconds - started, summary = Summarize(result) });
            }
        }

        yield return E("run.failed", new { reason = $"达到模型调用上限 {maxModelCalls} 次", answer = answer.ToString() });
    }

    /// <summary>给页面看的一句话摘要，不把整个回包推给浏览器。</summary>
    private static string Summarize(object? result)
    {
        var json = JsonSerializer.SerializeToElement(result, Json);
        if (json.ValueKind == JsonValueKind.Array)
        {
            var ids = json.EnumerateArray().Select(e => e.TryGetProperty("id", out var id) ? id.GetString() : null).Where(s => s is not null);
            return $"{json.GetArrayLength()} 张：{string.Join("、", ids)}";
        }

        if (json.TryGetProperty("error", out var error))
        {
            return error.GetString() ?? "出错";
        }

        var deps = json.TryGetProperty("dependsOn", out var d) && d.GetArrayLength() > 0 ? $"，依赖 {string.Join("、", d.EnumerateArray().Select(x => x.GetString()))}" : "";
        return $"{json.GetProperty("id").GetString()} {json.GetProperty("status").GetString()}{deps}";
    }
}
