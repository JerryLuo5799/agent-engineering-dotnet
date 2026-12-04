using System.Text.Json;
using System.Threading.Channels;
using AgentEngineering.App.Context;
using AgentEngineering.App.Tools;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Agent;

/// <param name="Instructions">系统指令（第 05 期）。</param>
/// <param name="FixedMessages">每次请求都要带的 system 消息：会话状态、会话事实。</param>
/// <param name="History">装配、压缩之后的历史（按轮）。</param>
/// <param name="Context">放进 run.started 的上下文说明（装配清单摘要、压缩情况），只用于记录和展示。</param>
public sealed record LoopInput(string Instructions, IReadOnlyList<ChatMessage> FixedMessages, IReadOnlyList<HistoryMessage> History,
    string UserText, object? Context = null);

public sealed record LoopSettings(int MaxModelCalls = 8, int MaxTokens = 80_000);

/// <summary>每次请求模型：请求前的估算、响应里的实际用量（没有就是 null）。</summary>
public sealed record RequestStat(int Round, int EstimatedInput, int? ActualInput, int? Output, int RatioPercent);

public sealed class LoopResult
{
    public string Answer { get; set; } = "";

    public StopReason Stop { get; set; }

    /// <summary>这一轮新增的完整消息（用户的话、模型的工具调用、工具结果、最终回答），整轮存进会话。</summary>
    public List<ChatMessage> NewMessages { get; } = [];

    public int ModelCalls { get; set; }

    public int ToolCalls { get; set; }

    public int Tokens { get; set; }

    public string? Error { get; set; }

    public List<RequestStat> Requests { get; } = [];

    /// <summary>Finalize 钩子返回的结构化结果（升级清单用）。</summary>
    public object? Extra { get; set; }
}

public sealed record FinalizeContext(IReadOnlyList<ChatMessage> Messages, IChatClient Client, Func<string, object, AgentEvent> Emit, int NextRound);

public sealed record FinalOutput(string Answer, object? Extra);

/// <summary>
/// 手写的工具循环（第 01、04、06 期）：
///   第 01 期  循环由应用写，模型只决定「要不要调工具、调哪个」，执行、记录都在应用这一侧；原始 HTTP 请求/响应存档。
///   第 04 期  停止条件（StopPolicy）：模型调用上限（留 1 次给收尾回答）、Token 累计上限、重复相同调用；停止原因写进 run.completed。
///   第 06 期  流式输出，把发生的事变成类型化事件（AgentEvent）交出去；页面怎么展示由调用方决定，循环只负责如实报告。
/// 每次请求模型之前都交给 TokenBudget 准备要发的消息（第 09 期），预算表记进 model.started 事件。
/// 循环跑在后台任务里，事件通过 Channel 交出去——这样模型出错时也能发出 run.failed，而不是让迭代器直接抛异常。
/// </summary>
public sealed class AgentLoop(IChatClient client, ToolBox tools, TokenBudget budget, StopPolicy stop, AppRun run, string model, string toolsMode)
{
    private const string CloseOut = "查询已停止：{0}。不要再调用工具，只根据上面已经查到的信息回答；如果有没查到的，说明还缺什么。";

    public LoopResult Result { get; } = new();

    /// <summary>最终回答之后、run.completed 之前的结构化处理（升级清单的引用核验）。</summary>
    public Func<FinalizeContext, CancellationToken, Task<FinalOutput>>? Finalize { get; init; }

    /// <summary>run.completed 之前：把这一轮存进会话等收尾工作（存好了才告诉调用方「完成」）。</summary>
    public Func<LoopResult, Task>? BeforeCompleted { get; init; }

    public Task Completion { get; private set; } = Task.CompletedTask;

    public IAsyncEnumerable<AgentEvent> RunAsync(LoopInput input, CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<AgentEvent>();
        Completion = Task.Run(async () =>
        {
            AgentEvent Send(string type, object data)
            {
                var evt = run.Emit(type, data);
                channel.Writer.TryWrite(evt);
                return evt;
            }

            try
            {
                await ExecuteAsync(input, Send, ct);
            }
            catch (Exception ex)
            {
                Result.Error = Short(ex.Message);
                Send(EventTypes.RunFailed, new { error = Result.Error, answer = Result.Answer, modelCalls = Result.ModelCalls, toolCalls = Result.ToolCalls });
            }
            finally
            {
                channel.Writer.Complete();
            }
        }, CancellationToken.None);
        return channel.Reader.ReadAllAsync(ct);
    }

    private async Task ExecuteAsync(LoopInput input, Func<string, object, AgentEvent> send, CancellationToken ct)
    {
        var toolNames = tools.Definitions.Select(t => t.Name).ToList();
        send(EventTypes.RunStarted, new
        {
            question = input.UserText,
            model,
            toolsMode,
            tools = toolNames,
            limits = new { stop.MaxModelCalls, stop.MaxTokens, budget = budget.Options },
            context = input.Context,
        });

        var user = new ChatMessage(ChatRole.User, input.UserText);
        List<ChatMessage> current = [user];
        Result.NewMessages.Add(user);
        var functions = tools.Definitions.OfType<AIFunction>().ToDictionary(f => f.Name);
        var round = 0;
        StopReason reason;
        Prepared prepared;
        ChatResponse response;

        while (true)
        {
            if (stop.BeforeModelCall() is { } early)
            {
                reason = early;
                break;
            }

            round++;
            prepared = budget.Prepare(input.Instructions, input.FixedMessages, tools.Definitions, input.History, current);
            send(EventTypes.ModelStarted, new
            {
                round,
                messages = prepared.Messages.Count,
                estimatedInput = prepared.EstimatedInput,
                maxOutput = prepared.MaxOutput,
                budget = prepared.Table,
                trims = prepared.Trims,
            });
            response = await StreamAsync(prepared, tools.Definitions, round, send, ct);
            var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();

            if (requested.Count == 0)
            {
                current.AddRange(response.Messages);
                Result.NewMessages.AddRange(response.Messages);
                Result.Answer = response.Text.Trim();
                reason = StopReason.FinalAnswer;
                if (Finalize is not null)
                {
                    var output = await Finalize(new FinalizeContext([.. prepared.Messages, .. response.Messages], client, send, round + 1), ct);
                    Result.Answer = output.Answer;
                    Result.Extra = output.Extra;
                }

                await CompleteAsync(reason, send);
                return;
            }

            // 这一轮提出的调用全都做过：再执行也拿不到新信息。要先把每个调用都过一遍，才能记全「做过的」。
            var repeats = requested.Select(c => stop.IsRepeat(c.Name, Args(c))).ToList();
            if (repeats.All(r => r))
            {
                reason = StopReason.NoProgress;
                break;
            }

            // 模型要工具：中间轮次可能先吐了几句「我先查一下」，这些文字也已经推出去了。
            current.AddRange(response.Messages);
            Result.NewMessages.AddRange(response.Messages);
            foreach (var call in requested)
            {
                send(EventTypes.ToolStarted, new { callId = call.CallId, name = call.Name, arguments = Args(call) });
                var result = await tools.InvokeAsync(call.Name, call.Arguments, ct);
                Result.ToolCalls++;
                var (shaped, trim) = budget.ShapeToolResult(call.Name, result.Text);
                var file = run.SaveToolResult(result.Text);
                var toolMessage = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, shaped)]);
                current.Add(toolMessage);
                Result.NewMessages.Add(toolMessage);
                send(EventTypes.ToolCompleted, new
                {
                    callId = call.CallId,
                    name = call.Name,
                    ms = result.Ms,
                    isError = result.IsError,
                    summary = ToolSummary.Of(result.Text),
                    chars = result.Text.Length,
                    resultFile = file,
                    trimmed = trim,
                });
            }
        }

        // 停下来不等于没有回答：不带工具再请求一次，让模型用已有信息收尾，并说明缺什么。
        var why = StopPolicy.Describe(reason);
        round++;
        var closeOut = new ChatMessage(ChatRole.User, string.Format(CloseOut, why));
        prepared = budget.Prepare(input.Instructions, input.FixedMessages, tools.Definitions, input.History, [.. current, closeOut]);
        send(EventTypes.ModelStarted, new
        {
            round,
            purpose = $"收尾回答（{why}）",
            messages = prepared.Messages.Count,
            estimatedInput = prepared.EstimatedInput,
            maxOutput = prepared.MaxOutput,
            budget = prepared.Table,
            trims = prepared.Trims,
        });
        response = await StreamAsync(prepared, null, round, send, ct);
        Result.NewMessages.AddRange(response.Messages);
        Result.Answer = response.Text.Trim();
        await CompleteAsync(reason, send);
    }

    private async Task CompleteAsync(StopReason reason, Func<string, object, AgentEvent> send)
    {
        Result.Stop = reason;
        Result.ModelCalls = stop.ModelCalls;
        Result.Tokens = stop.Tokens;
        if (BeforeCompleted is not null)
        {
            await BeforeCompleted(Result);
        }

        send(EventTypes.RunCompleted, new
        {
            answer = Result.Answer,
            modelCalls = Result.ModelCalls,
            toolCalls = Result.ToolCalls,
            stopReason = reason.ToString(),
            stopReasonText = StopPolicy.Describe(reason),
            tokens = Result.Tokens,
            requests = Result.Requests,
            artifacts = tools.Saved.Select(a => a.Id).ToList(),
            extra = Result.Extra,
        });
    }

    private async Task<ChatResponse> StreamAsync(Prepared prepared, IList<AITool>? toolList, int round, Func<string, object, AgentEvent> send, CancellationToken ct)
    {
        var updates = new List<ChatResponseUpdate>();
        var options = new ChatOptions { Tools = toolList, MaxOutputTokens = prepared.MaxOutput };
        await foreach (var update in client.GetStreamingResponseAsync(prepared.Messages, options, ct))
        {
            updates.Add(update);
            if (!string.IsNullOrEmpty(update.Text))
            {
                send(EventTypes.TextDelta, new { round, text = update.Text });
            }
        }

        var response = updates.ToChatResponse();
        var input = response.Usage?.InputTokenCount;
        var output = response.Usage?.OutputTokenCount;
        Result.Requests.Add(new RequestStat(round, prepared.EstimatedInput, (int?)input, (int?)output, (int)Math.Round(budget.Ratio * 100)));
        if (input is > 0)
        {
            budget.Observe(prepared.EstimatedInput, (int)input.Value);   // 用实际用量校正估算系数（第 09 期）
        }

        // 没有实际用量时，按估算记账，不让预算形同虚设
        stop.Charge(input ?? (long)(prepared.EstimatedInput * budget.Ratio), output ?? 0);
        return response;
    }

    private static string Args(FunctionCallContent call) => JsonSerializer.Serialize(call.Arguments, TokenCounter.Compact);

    private static string Short(string message)
    {
        var line = message.ReplaceLineEndings(" ");
        return line.Length <= 300 ? line : line[..300] + "…";
    }
}

/// <summary>第 06 期：给页面看的一句话摘要，不把整个回包推给浏览器（完整回包存在 Run 目录的 tool-NN-result.json）。</summary>
public static class ToolSummary
{
    public static string Of(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return Summarize(doc.RootElement) ?? Short(text);
        }
        catch (JsonException)
        {
            return Short(text);
        }
    }

    private static string? Summarize(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            var ids = e.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("id", out var id) ? id.GetString() : null).Where(s => s is not null);
            return $"{e.GetArrayLength()} 条：{string.Join("、", ids)}";
        }

        if (e.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (e.TryGetProperty("error", out var error))
        {
            return error.GetString() ?? "出错";
        }

        if (e.TryGetProperty("tickets", out var tickets) && tickets.ValueKind == JsonValueKind.Array)
        {
            var ids = tickets.EnumerateArray().Select(x => x.TryGetProperty("id", out var id) ? id.GetString() : null);
            return $"{tickets.GetArrayLength()} 张：{string.Join("、", ids)}";
        }

        if (e.TryGetProperty("id", out var tid) && e.TryGetProperty("status", out var status))
        {
            var deps = e.TryGetProperty("dependsOn", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() > 0
                ? $"，依赖 {string.Join("、", d.EnumerateArray().Select(x => x.GetString()))}" : "";
            return $"{tid.GetString()} {status.GetString()}{deps}";
        }

        return null;
    }

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= 80 ? line : line[..80] + "…";
    }
}
