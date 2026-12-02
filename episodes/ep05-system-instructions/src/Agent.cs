using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.Replay;
using AgentEngineering.RunLog;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep05.SystemInstructions;

public sealed record AgentResult(RunRecorder Run, Trace Trace, int ModelCalls, int FirstInputTokens, int Tokens);

/// <summary>
/// 和第 04 期一样的手写循环（最多 5 次模型调用），这期唯一变化的是系统指令。
/// </summary>
public sealed class Agent(ModelSettings settings, TicketTools tools, string runsRoot)
{
    private const int MaxModelCalls = 5;

    public async Task<AgentResult> RunAsync(string version, TestCase testCase, string? replayFrom = null, bool quiet = false)
    {
        var (name, instructions) = Instructions.All[version];
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        }, replayFrom is null ? null : ReplayHandler.FromRunDirectory(replayFrom));

        void Say(string text)
        {
            if (!quiet)
            {
                Console.WriteLine(text);
            }
        }

        run.Record("run.start", new { version, instructions = name, caseId = testCase.Id, input = testCase.Input, model = settings.Model, replayFrom = replayFrom is null ? null : Path.GetFileName(replayFrom) });
        Say($"Run {run.RunId} · 指令 {version}（{name}）· 用例 {testCase.Id} · 模型 {settings.Model}{(replayFrom is null ? "" : " · 固定回包")}");
        Say($"  用户：{testCase.Input}");

        List<ChatMessage> messages = [new(ChatRole.System, instructions), new(ChatRole.User, testCase.Input)];
        var toolList = tools.All();
        var functions = toolList.OfType<AIFunction>().ToDictionary(f => f.Name);
        var calls = new List<ToolCall>();
        var modelCalls = 0;
        var tokens = 0;
        var firstInput = 0;
        string answer;

        while (true)
        {
            var last = modelCalls == MaxModelCalls - 1; // 最后一次不带工具，只让它回答
            var response = await client.GetResponseAsync(messages, last ? null : new ChatOptions { Tools = toolList });
            modelCalls++;
            if (modelCalls == 1)
            {
                firstInput = (int)(response.Usage?.InputTokenCount ?? 0);
            }

            tokens += (int)((response.Usage?.InputTokenCount ?? 0) + (response.Usage?.OutputTokenCount ?? 0));
            var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            run.Record("model.response", new
            {
                round = modelCalls,
                text = response.Text,
                toolCalls = requested.Select(c => new { c.CallId, c.Name, arguments = c.Arguments }),
                inputTokens = response.Usage?.InputTokenCount,
                outputTokens = response.Usage?.OutputTokenCount,
            });

            if (requested.Count == 0 || last)
            {
                answer = response.Text;
                break;
            }

            messages.AddRange(response.Messages);
            foreach (var call in requested)
            {
                var args = JsonSerializer.Serialize(call.Arguments, RunRecorder.Json);
                object? result = functions.TryGetValue(call.Name, out var f)
                    ? await f.InvokeAsync(new AIFunctionArguments(call.Arguments))
                    : new { error = $"没有名为 {call.Name} 的工具" };
                var json = JsonSerializer.Serialize(result, RunRecorder.Json);
                calls.Add(new ToolCall(call.Name, args, json));
                run.Record("tool.result", new { call.CallId, call.Name, arguments = call.Arguments, result });
                Say($"  工具：{call.Name} {args} ↳ {Shorten(json, 80)}");
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
            }
        }

        var trace = new Trace(calls, answer.Trim());
        var verdict = testCase.Check(trace);
        run.Record("run.end", new { answer = trace.Answer, pass = verdict.Pass, why = verdict.Why, modelCalls, tokens, firstInputTokens = firstInput });
        Say($"  回答：{trace.Answer.ReplaceLineEndings(" ")}");
        Say($"  核对：{(verdict.Pass ? "✓" : "✗")} {verdict.Why} · 模型调用 {modelCalls} 次 · 首次请求输入 {firstInput:N0} Token");
        return new AgentResult(run, trace, modelCalls, firstInput, tokens);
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
