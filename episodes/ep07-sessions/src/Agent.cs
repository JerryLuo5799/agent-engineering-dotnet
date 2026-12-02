using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.Replay;
using AgentEngineering.RunLog;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep07.Sessions;

public sealed record TurnResult(string RunId, List<ChatMessage> NewMessages, string Answer, int HistoryMessages,
    int FirstInputTokens, int ModelCalls, List<string> ToolCalls, string? Error);

/// <summary>
/// 一轮对话：拿到「之前的消息 + 这句新问题」，跑手写循环（最多 5 次模型调用），返回这一轮新增的消息。
/// Agent 本身不记任何东西——历史从哪里来、存到哪里去，由调用它的人决定。这期比较的就是这件事。
/// </summary>
public sealed class Agent(ModelSettings settings, TicketTools tools, string runsRoot)
{
    public const string Instructions = """
        # 职责
        你是项目周报助手，回答项目工单的问题。

        # 工具使用
        工单的状态、负责人、依赖关系都用工具查，不要凭印象回答。

        # 停止与求助条件
        用户说「它」「这张」却没法确定指哪张工单时，先问清楚是哪张，不要猜。
        """;

    private const int MaxModelCalls = 5;

    public async Task<TurnResult> RunTurnAsync(string mode, string sessionId, IReadOnlyList<ChatMessage> history, string userText,
        object? loadRange = null, string? replayFrom = null)
    {
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        }, replayFrom is null ? null : ReplayHandler.FromRunDirectory(replayFrom));

        run.Record("run.start", new { mode, sessionId, input = userText, historyMessages = history.Count, loadRange, model = settings.Model, replayFrom = replayFrom is null ? null : Path.GetFileName(replayFrom) });

        var user = new ChatMessage(ChatRole.User, userText);
        List<ChatMessage> messages = [new(ChatRole.System, Instructions), .. history, user];
        List<ChatMessage> added = [user];
        var toolList = tools.All();
        var functions = toolList.OfType<AIFunction>().ToDictionary(f => f.Name);
        var toolCalls = new List<string>();
        var modelCalls = 0;
        var firstInput = 0;
        var answer = "";
        string? error = null;

        try
        {
            while (true)
            {
                var last = modelCalls == MaxModelCalls - 1; // 最后一次不带工具，只让它回答
                var response = await client.GetResponseAsync(messages, last ? null : new ChatOptions { Tools = toolList });
                modelCalls++;
                if (modelCalls == 1)
                {
                    firstInput = (int)(response.Usage?.InputTokenCount ?? 0);
                }

                var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
                run.Record("model.response", new
                {
                    round = modelCalls,
                    text = response.Text,
                    toolCalls = requested.Select(c => new { c.CallId, c.Name, arguments = c.Arguments }),
                    inputTokens = response.Usage?.InputTokenCount,
                    outputTokens = response.Usage?.OutputTokenCount,
                });
                messages.AddRange(response.Messages);
                added.AddRange(response.Messages);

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
                    toolCalls.Add($"{call.Name} {JsonSerializer.Serialize(call.Arguments, RunRecorder.Json)}");
                    run.Record("tool.result", new { call.CallId, call.Name, arguments = call.Arguments, result });
                    var toolMessage = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]);
                    messages.Add(toolMessage);
                    added.Add(toolMessage);
                }
            }
        }
        catch (Exception ex) when (ex is System.ClientModel.ClientResultException or HttpRequestException)
        {
            error = ex.Message.ReplaceLineEndings(" ");
            run.Record("run.failed", new { error });
        }

        run.Record("run.end", new { answer, modelCalls, toolCalls, firstInputTokens = firstInput, error });
        return new TurnResult(run.RunId, added, answer, history.Count, firstInput, modelCalls, toolCalls, error);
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
