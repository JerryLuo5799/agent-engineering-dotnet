using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep01.AgentRun;

public sealed record RunResult(string Mode, RunRecorder Run, string Answer);

public sealed class AgentRunner(ModelSettings settings, TicketStore store, string runsRoot)
{
    private const string Instructions = "你是项目周报助手，回答项目和工单相关的问题。回答简洁，用中文纯文本，不用 Markdown。";

    // 安全阀：防止模型一直要求调用工具。什么时候该停，第 04 期专门讲。
    private const int MaxModelCalls = 5;

    // ---------------------------------------------------------------- 做法一：直接问模型
    public async Task<RunResult> AskModelDirectlyAsync(string question)
    {
        var (run, client) = Start("ask", question);
        List<ChatMessage> messages = [new(ChatRole.System, Instructions), new(ChatRole.User, question)];

        var response = await CallModelAsync(run, client, messages, options: null);
        return Finish(run, "ask", response.Text);
    }

    // ---------------------------------------------------------------- 做法二：应用固定先查数据
    public async Task<RunResult> AppFetchesFirstAsync(string question)
    {
        var (run, client) = Start("fixed", question);

        // 查什么由应用决定：这里写死了「先查 APP-42」。问题一换，这段代码就得跟着改。
        var ticket = store.Find("APP-42");
        Print(run.Record("app.query", new { id = "APP-42", result = ticket }), $"应用查询 APP-42 → status={ticket?.Status}");

        List<ChatMessage> messages =
        [
            new(ChatRole.System, Instructions),
            new(ChatRole.User, $"工单数据：{JsonSerializer.Serialize(ticket, RunRecorder.Json)}\n\n问题：{question}"),
        ];
        var response = await CallModelAsync(run, client, messages, options: null);
        return Finish(run, "fixed", response.Text);
    }

    // ---------------------------------------------------------------- 做法三：模型决定是否调用工具
    public async Task<RunResult> ModelDecidesAsync(string question)
    {
        var (run, client) = Start("agent", question);

        // 工具 = 名称 + 说明 + 参数 Schema，随请求一起发给模型；模型只能「提出」调用，执行的是应用。
        var getTicket = AIFunctionFactory.Create(
            ([Description("工单编号，例如 APP-42")] string id) => (object?)store.Find(id) ?? new { error = $"工单 {id} 不存在" },
            name: "get_ticket",
            description: "按工单编号查询工单的实时状态、优先级、负责人、截止日期和依赖。");
        var options = new ChatOptions { Tools = [getTicket] };

        List<ChatMessage> messages = [new(ChatRole.System, Instructions), new(ChatRole.User, question)];

        for (var call = 1; call <= MaxModelCalls; call++)
        {
            var response = await CallModelAsync(run, client, messages, options);
            messages.AddRange(response.Messages);

            var toolCalls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (toolCalls.Count == 0)
            {
                return Finish(run, "agent", response.Text); // 模型不再要工具：给出最终回答
            }

            foreach (var toolCall in toolCalls)
            {
                var args = JsonSerializer.Serialize(toolCall.Arguments, RunRecorder.Json);
                Print(run.Record("tool.call", new { toolCall.CallId, toolCall.Name, arguments = toolCall.Arguments }),
                    $"应用执行 {toolCall.Name} {args}");

                var watch = Stopwatch.StartNew();
                var result = await getTicket.InvokeAsync(new AIFunctionArguments(toolCall.Arguments));
                var resultJson = JsonSerializer.Serialize(result, RunRecorder.Json);
                Print(run.Record("tool.result", new { toolCall.CallId, result, elapsedMs = watch.ElapsedMilliseconds }),
                    $"工具回包 {Summarize(resultJson)}");

                // 工具回包作为 tool 角色的消息追加到对话里，下一次请求模型就能看到。
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(toolCall.CallId, result)]));
            }
        }

        return Finish(run, "agent", $"（已达到 {MaxModelCalls} 次模型调用上限，未得到最终回答）");
    }

    // ---------------------------------------------------------------- 公共部分
    private (RunRecorder Run, IChatClient Client) Start(string mode, string question)
    {
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            // 原始 HTTP 请求体和响应体原样存档：模型到底收到了什么、回了什么，以这里为准。
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        });

        Console.WriteLine($"Run {run.RunId} · {mode} · 模型 {settings.Model}");
        Print(run.Record("run.start", new { mode, question, model = settings.Model }), $"用户提问：{question}");
        return (run, client);
    }

    private static async Task<ChatResponse> CallModelAsync(RunRecorder run, IChatClient client, List<ChatMessage> messages, ChatOptions? options)
    {
        var tools = options?.Tools?.Select(t => t.Name).ToArray() ?? [];
        Print(run.Record("model.request", new { messages = messages.Count, tools }),
            $"请求模型：{messages.Count} 条消息{(tools.Length > 0 ? $" + 工具 {string.Join(",", tools)}" : "，没有工具")}");

        var watch = Stopwatch.StartNew();
        var response = await client.GetResponseAsync(messages, options);

        var toolCalls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .Select(c => new { c.CallId, c.Name, arguments = c.Arguments }).ToArray();
        var usage = response.Usage;
        Print(run.Record("model.response", new
            {
                finishReason = response.FinishReason?.Value,
                text = response.Text,
                toolCalls,
                inputTokens = usage?.InputTokenCount,
                outputTokens = usage?.OutputTokenCount,
                elapsedMs = watch.ElapsedMilliseconds,
                http = $"http-{run.Events.Count(e => e.Type == "model.request"):00}-*.json",
            }),
            toolCalls.Length > 0
                ? $"模型回复：要调用 {string.Join(",", toolCalls.Select(c => $"{c.Name} {JsonSerializer.Serialize(c.arguments, RunRecorder.Json)}"))}"
                : $"模型回复：{Shorten(response.Text, 40)}");
        return response;
    }

    private static RunResult Finish(RunRecorder run, string mode, string answer)
    {
        var modelCalls = run.Events.Count(e => e.Type == "model.request");
        var toolCalls = run.Events.Count(e => e.Type == "tool.call");
        Print(run.Record("run.end", new { answer, modelCalls, toolCalls }), $"结束：模型调用 {modelCalls} 次，工具调用 {toolCalls} 次");
        Console.WriteLine();
        Console.WriteLine($"回答：{answer}");
        return new RunResult(mode, run, answer);
    }

    private static void Print(RunEvent evt, string text) => Console.WriteLine($"  #{evt.Seq,-2} {evt.Type,-15}{text}");

    // 屏幕上只列关键字段，完整回包在 events.jsonl 里。
    private static string Summarize(string json)
    {
        var root = JsonDocument.Parse(json).RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status))
        {
            return Shorten(json, 46);
        }

        return $"{root.GetProperty("id")} · status={status} · updatedAt={root.GetProperty("updatedAt")}";
    }

    private static string Shorten(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }

    private static string Pretty(string json)
    {
        try
        {
            return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement, new JsonSerializerOptions(RunRecorder.Json) { WriteIndented = true });
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
