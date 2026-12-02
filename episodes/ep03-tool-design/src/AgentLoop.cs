using System.Diagnostics;
using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.Replay;
using AgentEngineering.RunLog;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep03.ToolDesign;

public sealed record LoopResult(string Mode, RunRecorder Run, string Answer, List<ToolTrace> Calls);

public sealed record ToolTrace(string Name, string Arguments, string Result);

/// <summary>
/// 手写的工具循环（和第 01 期相同）：模型提出调用 → 应用执行 → 回包交还模型，直到模型不再要工具。
/// 两种工具定义共用这一个循环，差别只在发给模型的工具。
/// </summary>
public sealed class AgentLoop(ModelSettings settings, string runsRoot, DateOnly today, bool quiet = false)
{
    // 安全阀：什么时候该停，第 04 期专门讲。
    private const int MaxModelCalls = 6;

    private string Instructions =>
        $"你是项目周报助手，用工具查询工单后回答。今天是 {today:yyyy-MM-dd}（周{"日一二三四五六"[(int)today.DayOfWeek]}），一周从周一开始。回答用中文纯文本，不用 Markdown：第一行只写符合条件的工单编号，用顿号分隔，没有就写「无」；第二行起再简要说明。";

    /// <param name="replayFrom">给出一次 Run 的目录时，模型回复用那次录下的固定回包，工具照常真实执行。</param>
    public async Task<LoopResult> RunAsync(string mode, IList<AITool> tools, string question, string? replayFrom = null)
    {
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            // 原始 HTTP 请求体和响应体原样存档：模型收到了哪些工具定义、提出了什么参数，以这里为准。
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        }, replayFrom is null ? null : ReplayHandler.FromRunDirectory(replayFrom));

        if (!quiet)
        {
            var replay = replayFrom is null ? "" : $" · 固定回包 {Path.GetFileName(replayFrom)}";
            Console.WriteLine($"Run {run.RunId} · {mode} · 模型 {settings.Model}{replay}");
        }

        Print(run.Record("run.start", new
            {
                mode,
                question,
                model = settings.Model,
                tools = tools.Select(t => t.Name),
                replayFrom = replayFrom is null ? null : Path.GetFileName(replayFrom),
            }),
            $"用户提问：{question}");

        var functions = tools.OfType<AIFunction>().ToDictionary(f => f.Name);
        var options = new ChatOptions { Tools = tools };
        List<ChatMessage> messages = [new(ChatRole.System, Instructions), new(ChatRole.User, question)];
        var calls = new List<ToolTrace>();

        for (var call = 1; call <= MaxModelCalls; call++)
        {
            Print(run.Record("model.request", new { messages = messages.Count, tools = functions.Keys }),
                $"请求模型：{messages.Count} 条消息 + 工具 {string.Join(",", functions.Keys)}");
            var watch = Stopwatch.StartNew();
            var response = await client.GetResponseAsync(messages, options);
            messages.AddRange(response.Messages);

            var toolCalls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            Print(run.Record("model.response", new
                {
                    finishReason = response.FinishReason?.Value,
                    text = response.Text,
                    toolCalls = toolCalls.Select(c => new { c.CallId, c.Name, arguments = c.Arguments }),
                    inputTokens = response.Usage?.InputTokenCount,
                    outputTokens = response.Usage?.OutputTokenCount,
                    elapsedMs = watch.ElapsedMilliseconds,
                }),
                toolCalls.Count > 0
                    ? $"模型要调用 {string.Join("，", toolCalls.Select(c => c.Name))}"
                    : $"模型回答：{Shorten(response.Text, 40)}");

            if (toolCalls.Count == 0)
            {
                return Finish(run, mode, response.Text, calls);
            }

            foreach (var toolCall in toolCalls)
            {
                var args = JsonSerializer.Serialize(toolCall.Arguments, RunRecorder.Json);
                Print(run.Record("tool.call", new { toolCall.CallId, toolCall.Name, arguments = toolCall.Arguments }),
                    $"  {toolCall.Name} {args}");

                object? result;
                if (!functions.TryGetValue(toolCall.Name, out var function))
                {
                    result = new { error = $"没有名为 {toolCall.Name} 的工具" };
                }
                else
                {
                    try
                    {
                        // 参数先按工具的类型反序列化：枚举取值不对、类型不对，在这里就失败，工具代码不会执行。
                        result = await function.InvokeAsync(new AIFunctionArguments(toolCall.Arguments));
                    }
                    catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
                    {
                        result = new { error = $"参数不合法：{e.Message}" };
                    }
                }

                var resultJson = JsonSerializer.Serialize(result, RunRecorder.Json);
                Print(run.Record("tool.result", new { toolCall.CallId, toolCall.Name, result }), $"  ↳ {Shorten(resultJson, 90)}");
                calls.Add(new ToolTrace(toolCall.Name, args, resultJson));
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(toolCall.CallId, result)]));
            }
        }

        return Finish(run, mode, $"（已达到 {MaxModelCalls} 次模型调用上限，未得到最终回答）", calls);
    }

    private LoopResult Finish(RunRecorder run, string mode, string answer, List<ToolTrace> calls)
    {
        var modelCalls = run.Events.Count(e => e.Type == "model.request");
        Print(run.Record("run.end", new { answer, modelCalls, toolCalls = calls.Count }),
            $"结束：模型调用 {modelCalls} 次，工具调用 {calls.Count} 次");
        if (!quiet)
        {
            Console.WriteLine();
            Console.WriteLine($"回答：{answer}");
        }

        return new LoopResult(mode, run, answer, calls);
    }

    private void Print(RunEvent evt, string text)
    {
        if (!quiet)
        {
            Console.WriteLine($"  #{evt.Seq,-2} {evt.Type,-15}{text}");
        }
    }

    public static string Shorten(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }

    private static string Pretty(string json)
    {
        try
        {
            return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement,
                new JsonSerializerOptions(RunRecorder.Json) { WriteIndented = true });
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
