using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.Replay;
using AgentEngineering.RunLog;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep08.ContextAssembly;

public sealed record TurnResult(string RunId, List<ChatMessage> NewMessages, string Answer, int FirstInputTokens, int ModelCalls, List<string> ToolCalls, string? Error);

/// <summary>
/// 和前几期一样的手写循环（最多 5 次模型调用）。这期它只管跑：给它什么上下文，由 ContextAssembler 决定。
/// </summary>
public sealed class Agent(ModelSettings settings, TicketTools tools, string runsRoot)
{
    public const string Instructions = """
        # 职责
        你是项目周报助手，回答项目工单的问题。

        # 工具使用
        工单的状态、负责人、截止日期都用工具查，不要凭印象回答。

        # 停止与求助条件
        不确定用户指哪个项目或哪张工单时，先问清楚，不要猜。
        """;

    private const int MaxModelCalls = 5;

    /// <summary>context 是已经装配好的消息（不含系统指令和这句新问题）。</summary>
    public async Task<TurnResult> RunAsync(string strategy, IReadOnlyList<ChatMessage> context, string userText, object? manifest = null, string? replayFrom = null)
    {
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        }, replayFrom is null ? null : ReplayHandler.FromRunDirectory(replayFrom));

        run.Record("run.start", new { strategy, input = userText, contextMessages = context.Count, manifest, model = settings.Model, replayFrom = replayFrom is null ? null : Path.GetFileName(replayFrom) });

        var user = new ChatMessage(ChatRole.User, userText);
        List<ChatMessage> messages = [new(ChatRole.System, Instructions), .. context, user];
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
                var last = modelCalls == MaxModelCalls - 1;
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
        return new TurnResult(run.RunId, added, answer, firstInput, modelCalls, toolCalls, error);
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
