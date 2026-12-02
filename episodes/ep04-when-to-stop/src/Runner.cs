using System.Diagnostics;
using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.Replay;
using AgentEngineering.RunLog;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep04.WhenToStop;

public sealed record RunResult(string Mode, RunRecorder Run, string Answer, string StopReason, int ModelCalls, int ToolCalls, int Tokens, HashSet<string> ToolResultIds);

/// <summary>
/// 同一个问题，三种循环方式：
///   single     只给一轮工具：模型要的工具执行一次，然后不带工具让它回答
///   loop       手写循环 + 停止条件：每一轮都打印调用次数和剩余预算，停下时写明原因
///   framework  框架托管循环（UseFunctionInvocation）：只设最大轮数，循环在框架里面跑
/// </summary>
public sealed class Runner(ModelSettings settings, TicketTools tools, string runsRoot, DateOnly today)
{
    private string Instructions =>
        $"你是项目周报助手，用工具查询工单后回答。今天是 {today:yyyy-MM-dd}。判断延期风险时，要看截止日期、状态和依赖的工单。" +
        "回答用中文纯文本，不用 Markdown：第一行写「风险最大：工单编号」，第二行起用两三句话说明理由。";

    private const string CloseOut = "查询已停止：{0}。不要再调用工具，只根据上面已经查到的信息回答；如果有没查到的，说明还缺什么。";

    // ---------------------------------------------------------------- 只给一轮工具
    public async Task<RunResult> SingleAsync(string question)
    {
        var (run, client) = Start("single", question, null);
        var messages = Messages(question);
        var toolList = tools.All();
        var calls = 0;
        var tokens = 0;

        var first = await CallAsync(run, client, messages, toolList, round: 1);
        tokens += Tokens(first);
        messages.AddRange(first.Messages);
        calls += await ExecuteAsync(run, first, messages, toolList, policy: null);

        // 第二次不带工具：模型只能用第一轮拿到的东西回答。
        var second = await CallAsync(run, client, messages, null, round: 2);
        tokens += Tokens(second);
        return Finish(run, "single", second.Text, "只给一轮工具", 2, calls, tokens);
    }

    // ---------------------------------------------------------------- 手写循环 + 停止条件
    public async Task<RunResult> LoopAsync(string question, StopPolicy policy, string? replayFrom = null)
    {
        var (run, client) = Start("loop", question, replayFrom);
        run.Record("budget", new { policy.MaxModelCalls, policy.MaxTokens });
        Console.WriteLine($"  预算：模型调用 {policy.MaxModelCalls} 次（最后 1 次留给收尾回答），Token {policy.MaxTokens:N0}");
        var messages = Messages(question);
        var toolList = tools.All();
        var toolCalls = 0;

        StopReason reason;
        var round = 0;
        while (true)
        {
            if (policy.BeforeModelCall() is { } stop)
            {
                reason = stop;
                break;
            }

            round++;
            var response = await CallAsync(run, client, messages, toolList, round);
            policy.Charge(response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount);
            var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            Print(run.Record("round", new
                {
                    round,
                    tools = requested.Select(c => $"{c.Name} {Args(c)}"),
                    modelCalls = policy.ModelCalls,
                    callsLeft = policy.CallsLeft,
                    tokens = policy.Tokens,
                    tokensLeft = policy.TokensLeft,
                }),
                $"第 {round} 轮：已调用模型 {policy.ModelCalls} 次，剩 {policy.CallsLeft} 次；Token 已用 {policy.Tokens:N0}，剩 {policy.TokensLeft:N0}");

            if (requested.Count == 0)
            {
                reason = StopReason.FinalAnswer;
                return Finish(run, "loop", response.Text, StopPolicy.Describe(reason), policy.ModelCalls, toolCalls, policy.Tokens);
            }

            // 这一轮提出的调用全都做过：再执行也拿不到新信息。
            if (requested.All(c => policy.IsRepeat(c.Name, Args(c))))
            {
                reason = StopReason.NoProgress;
                Print(run.Record("loop.no_progress", new { calls = requested.Select(c => $"{c.Name} {Args(c)}") }),
                    $"重复调用：{string.Join("，", requested.Select(c => $"{c.Name} {Args(c)}"))}，不再执行");
                break;
            }

            messages.AddRange(response.Messages);
            toolCalls += await ExecuteAsync(run, response, messages, toolList, policy);
        }

        // 停下来不等于没有回答：不带工具再请求一次，让模型用已有信息收尾，并说明缺什么。
        var why = StopPolicy.Describe(reason);
        Print(run.Record("loop.stop", new { reason = reason.ToString(), why, policy.ModelCalls, policy.Tokens }), $"停止：{why}");
        if (messages[^1].Role == ChatRole.Assistant)
        {
            messages.RemoveAt(messages.Count - 1);
        }

        messages.Add(new ChatMessage(ChatRole.User, string.Format(CloseOut, why)));
        var close = await CallAsync(run, client, messages, null, round + 1);
        policy.Charge(close.Usage?.InputTokenCount, close.Usage?.OutputTokenCount);
        return Finish(run, "loop", close.Text, why, policy.ModelCalls, toolCalls, policy.Tokens);
    }

    // ---------------------------------------------------------------- 框架托管循环
    public async Task<RunResult> FrameworkAsync(string question, int maxIterations)
    {
        var (run, inner) = Start("framework", question, null);
        var client = new ChatClientBuilder(inner)
            .UseFunctionInvocation(configure: f => f.MaximumIterationsPerRequest = maxIterations)
            .Build();
        Console.WriteLine($"  UseFunctionInvocation：MaximumIterationsPerRequest = {maxIterations}");
        run.Record("budget", new { maxIterations });

        var messages = Messages(question);
        Print(run.Record("model.request", new { messages = messages.Count, tools = tools.All().Select(t => t.Name) }), "交给框架：循环在框架里面跑");
        var watch = Stopwatch.StartNew();
        var response = await client.GetResponseAsync(messages, new ChatOptions { Tools = tools.All() });

        // 框架返回时，中间每一轮的工具调用和回包都在 response.Messages 里；应用事后才看得到。
        var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        var results = response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
        foreach (var c in calls)
        {
            run.Record("tool.call", new { c.CallId, c.Name, arguments = c.Arguments });
        }

        foreach (var r in results)
        {
            run.Record("tool.result", new { r.CallId, result = r.Result });
        }

        var http = Directory.GetFiles(run.Directory, "http-*-request.json").Length;
        var pending = calls.Count(c => results.All(r => r.CallId != c.CallId));
        Print(run.Record("model.response", new
            {
                finishReason = response.FinishReason?.Value,
                text = response.Text,
                httpRequests = http,
                toolCalls = calls.Count,
                unansweredToolCalls = pending,
                inputTokens = response.Usage?.InputTokenCount,
                outputTokens = response.Usage?.OutputTokenCount,
                elapsedMs = watch.ElapsedMilliseconds,
            }),
            $"框架返回：请求模型 {http} 次，工具调用 {calls.Count} 次，finishReason={response.FinishReason?.Value}，没执行的调用 {pending} 个");

        // 框架不返回停止原因。只能翻原始请求：最后一次请求没带工具，说明到了轮数上限，框架让模型不带工具收尾。
        var last = Directory.GetFiles(run.Directory, "http-*-request.json").Order(StringComparer.Ordinal).Last();
        var lastHadTools = JsonDocument.Parse(File.ReadAllText(last)).RootElement.TryGetProperty("tools", out _);
        var reason = lastHadTools
            ? "框架没返回原因（最后一次请求带着工具：模型自己不再要工具）"
            : "框架没返回原因（最后一次请求没带工具：到了轮数上限，框架让模型收尾）";
        run.Record("framework.inferred", new { lastRequest = Path.GetFileName(last), lastHadTools });
        return Finish(run, "framework", response.Text, reason, http, calls.Count, Tokens(response));
    }

    // ---------------------------------------------------------------- 公共部分
    private List<ChatMessage> Messages(string question) => [new(ChatRole.System, Instructions), new(ChatRole.User, question)];

    private (RunRecorder Run, IChatClient Client) Start(string mode, string question, string? replayFrom)
    {
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        }, replayFrom is null ? null : ReplayHandler.FromRunDirectory(replayFrom));

        var replay = replayFrom is null ? "" : $" · 固定回包 {Path.GetFileName(replayFrom)}";
        Console.WriteLine($"Run {run.RunId} · {mode} · 模型 {settings.Model}{replay}");
        Print(run.Record("run.start", new { mode, question, model = settings.Model, replayFrom = replayFrom is null ? null : Path.GetFileName(replayFrom) }), $"用户提问：{question}");
        return (run, client);
    }

    private static async Task<ChatResponse> CallAsync(RunRecorder run, IChatClient client, List<ChatMessage> messages, IList<AITool>? toolList, int round)
    {
        run.Record("model.request", new { round, messages = messages.Count, tools = toolList?.Select(t => t.Name) ?? [] });
        var watch = Stopwatch.StartNew();
        var response = await client.GetResponseAsync(messages, toolList is null ? null : new ChatOptions { Tools = toolList });
        var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        Print(run.Record("model.response", new
            {
                round,
                finishReason = response.FinishReason?.Value,
                text = response.Text,
                toolCalls = requested.Select(c => new { c.CallId, c.Name, arguments = c.Arguments }),
                inputTokens = response.Usage?.InputTokenCount,
                outputTokens = response.Usage?.OutputTokenCount,
                elapsedMs = watch.ElapsedMilliseconds,
            }),
            requested.Count > 0
                ? $"模型要调用 {string.Join("，", requested.Select(c => $"{c.Name} {Args(c)}"))}"
                : toolList is null ? "模型收尾回答（不带工具）" : "模型给出回答");
        return response;
    }

    private async Task<int> ExecuteAsync(RunRecorder run, ChatResponse response, List<ChatMessage> messages, IList<AITool> toolList, StopPolicy? policy)
    {
        var functions = toolList.OfType<AIFunction>().ToDictionary(f => f.Name);
        var count = 0;
        foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
        {
            object? result = functions.TryGetValue(call.Name, out var f)
                ? await f.InvokeAsync(new AIFunctionArguments(call.Arguments))
                : new { error = $"没有名为 {call.Name} 的工具" };
            policy?.IsRepeat(call.Name, Args(call)); // 单独执行的调用也记下来，之后再出现就算重复
            var json = JsonSerializer.Serialize(result, RunRecorder.Json);
            Print(run.Record("tool.result", new { call.CallId, call.Name, arguments = call.Arguments, result }), $"  {call.Name} {Args(call)} ↳ {Shorten(json, 70)}");
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
            count++;
        }

        return count;
    }

    private static RunResult Finish(RunRecorder run, string mode, string answer, string reason, int modelCalls, int toolCalls, int tokens)
    {
        var ids = ToolResultIds(run);
        Print(run.Record("run.end", new { answer, stopReason = reason, modelCalls, toolCalls, tokens }),
            $"结束：{reason} · 模型调用 {modelCalls} 次 · 工具调用 {toolCalls} 次 · Token {tokens:N0}");
        Console.WriteLine();
        Console.WriteLine($"回答：{answer}");
        return new RunResult(mode, run, answer, reason, modelCalls, toolCalls, tokens, ids);
    }

    /// <summary>工具回包里出现过的工单编号：回答里提到的工单必须在这里面，才算有出处。</summary>
    private static HashSet<string> ToolResultIds(RunRecorder run) =>
        run.Events.Where(e => e.Type == "tool.result")
            .SelectMany(e => System.Text.RegularExpressions.Regex.Matches(e.Data?["result"]?.ToJsonString() ?? "", @"[A-Z]{2,5}-\d+").Select(m => m.Value))
            .ToHashSet();

    private static int Tokens(ChatResponse r) => (int)((r.Usage?.InputTokenCount ?? 0) + (r.Usage?.OutputTokenCount ?? 0));

    private static string Args(FunctionCallContent c) => JsonSerializer.Serialize(c.Arguments, RunRecorder.Json);

    private static void Print(RunEvent evt, string text) => Console.WriteLine($"  #{evt.Seq,-2} {evt.Type,-15}{text}");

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
