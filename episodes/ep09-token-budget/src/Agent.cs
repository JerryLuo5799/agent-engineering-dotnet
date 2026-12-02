using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.Replay;
using AgentEngineering.RunLog;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep09.TokenBudget;

/// <summary>一次模型请求：请求前的估算和预算表，响应里返回的实际用量。</summary>
public sealed record RequestStat(int Round, int Estimated, int ActualInput, int CachedInput, int Output, int MaxOutput, string? FinishReason, List<BudgetRow> Table, List<string> Trims)
{
    /// <summary>输入 + 输出上限超过预算。</summary>
    public bool OverBudget => ActualInput + MaxOutput > BudgetPolicy.Budget;
}

public sealed record TurnResult(string RunId, List<ChatMessage> NewMessages, string Answer, List<RequestStat> Requests, List<string> ToolCalls, string? Error);

/// <summary>
/// 和前几期一样的手写循环（最多 5 次模型调用）。每次调用模型之前，都交给 BudgetPolicy 准备这次要发的消息。
/// </summary>
public sealed class Agent(ModelSettings settings, TicketTools tools, string runsRoot)
{
    public const string Instructions = """
        # 职责
        你是项目周报助手，回答项目工单的问题。今天是 2026-12-03。

        # 工具使用
        工单的状态、负责人、截止日期和处理进展都用工具查，不要凭印象回答。

        # 输出
        回答简短，直接给结论。
        """;

    private const int MaxModelCalls = 5;

    public async Task<TurnResult> RunAsync(BudgetPolicy policy, IReadOnlyList<HistoryEntry> history, string userText, string? replayFrom = null)
    {
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        }, replayFrom is null ? null : ReplayHandler.FromRunDirectory(replayFrom));

        run.Record("run.start", new { policy = policy.Name, input = userText, historyMessages = history.Count, model = settings.Model, budget = BudgetPolicy.Budget });

        List<ChatMessage> current = [new(ChatRole.User, userText)];
        var toolList = tools.All();
        var functions = toolList.OfType<AIFunction>().ToDictionary(f => f.Name);
        var toolCalls = new List<string>();
        var requests = new List<RequestStat>();
        var answer = "";
        string? error = null;

        try
        {
            for (var round = 1; ; round++)
            {
                var last = round == MaxModelCalls;
                var prepared = policy.Prepare(history, current);
                var response = await client.GetResponseAsync(prepared.Messages, new ChatOptions
                {
                    Tools = last ? null : toolList,
                    MaxOutputTokens = prepared.MaxOutput,
                });

                var usage = response.Usage;
                var stat = new RequestStat(round, prepared.EstimatedInput, (int)(usage?.InputTokenCount ?? 0), (int)(usage?.CachedInputTokenCount ?? 0),
                    (int)(usage?.OutputTokenCount ?? 0), prepared.MaxOutput, response.FinishReason?.Value, prepared.Table, prepared.Trims);
                requests.Add(stat);
                policy.Observe(prepared.EstimatedInput, stat.ActualInput);
                var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
                run.Record("model.response", new
                {
                    round,
                    text = response.Text,
                    toolCalls = requested.Select(c => new { c.CallId, c.Name, arguments = c.Arguments }),
                    estimatedInput = stat.Estimated,
                    inputTokens = stat.ActualInput,
                    cachedInputTokens = stat.CachedInput,
                    outputTokens = stat.Output,
                    maxOutput = stat.MaxOutput,
                    finishReason = stat.FinishReason,
                    overBudget = stat.OverBudget,
                    table = stat.Table,
                    trims = stat.Trims,
                });
                current.AddRange(response.Messages);
                if (requested.Count == 0 || last)
                {
                    answer = response.Text.Trim();
                    break;
                }

                foreach (var call in requested)
                {
                    object? result = functions.TryGetValue(call.Name, out var f)
                        ? await f.InvokeAsync(new AIFunctionArguments(call.Arguments))
                        : new { error = $"没有名为 {call.Name} 的工具" };
                    if (result is JsonElement element && element.ValueKind == JsonValueKind.Object && call.Name == "get_ticket_log")
                    {
                        result = element.Deserialize<TicketLog>(TokenCounter.Compact);
                    }

                    var (text, trim) = policy.ShapeToolResult(call.Name, result);
                    toolCalls.Add($"{call.Name} {JsonSerializer.Serialize(call.Arguments, TokenCounter.Compact)}");
                    run.Record("tool.result", new { call.CallId, call.Name, arguments = call.Arguments, chars = text.Length, trim });
                    current.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, text)]));
                }
            }
        }
        catch (Exception ex) when (ex is System.ClientModel.ClientResultException or HttpRequestException)
        {
            error = ex.Message.ReplaceLineEndings(" ");
            run.Record("run.failed", new { error });
        }

        run.Record("run.end", new { answer, toolCalls, requests = requests.Select(r => new { r.Round, r.Estimated, r.ActualInput, r.CachedInput, r.Output, r.MaxOutput, r.FinishReason, r.OverBudget }), error });
        return new TurnResult(run.RunId, current, answer, requests, toolCalls, error);
    }

    private static string Pretty(string json)
    {
        try
        {
            return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement, new JsonSerializerOptions(RunRecorder.Json) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
