using System.Text.Json;
using System.Text.RegularExpressions;
using AgentEngineering.Ep07.Sessions;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 07 期：会话历史存在哪里，进程重启以后还能不能接着聊。
// 每条 turn 命令都是一个新进程——两条命令之间，就等于服务重启了一次。
//
//   dotnet run --project src -- turn <模式> <会话ID> "<问题>"
//     模式 none    不带历史，只发这一句
//          memory  服务端内存（进程里的字典）：同一进程里能接上，重启就没了
//          client  客户端回传：客户端自己保存完整历史，每次请求全部带上，服务端不存
//          server  服务端消息存储：客户端只带会话 ID，服务端按会话 ID 从 SQLite 取历史
//   dotnet run --project src -- chat <模式> <会话ID>      同一个进程里连问两句（不重启）
//   dotnet run --project src -- cut <会话ID> <条数>       按条数截断历史后追问（错误示范，不保存）
//   dotnet run --project src -- show <会话ID>             列出库里存的消息
//   dotnet run --project src -- recheck <起始RunID> <结束RunID>  用当前判定规则重判这段时间的追问（读 runs/ 里的记录，不调用模型）
//   dotnet run --project src -- reset                     清空会话库和客户端历史

Console.OutputEncoding = System.Text.Encoding.UTF8;
var store = new TicketStore();
var sessions = new SessionStore();
var clientDir = Path.Combine(RepoPaths.Root, ".data", "ep07-client");
var agent = new Agent(ModelSettings.Load(), new TicketTools(store), Path.Combine(RepoPaths.Root, "runs"));
var memory = new Dictionary<string, List<ChatMessage>>();   // 服务端内存：只活在这个进程里
const string Q1 = "APP-42 现在是什么情况？";
const string Q2 = "它还有哪些依赖？";

switch (args.FirstOrDefault())
{
    case "turn":
        await Turn(args[1], args[2], args[3]);
        break;
    case "chat":
        await Turn(args[1], args[2], Q1);
        await Turn(args[1], args[2], Q2);
        break;
    case "cut":
        await Cut(args[1], int.Parse(args[2]));
        break;
    case "show":
        foreach (var (seq, turn, role, json) in sessions.Dump(args[1]))
        {
            Console.WriteLine($"#{seq,-3} 第 {turn} 轮  {role,-9} {Summarize(json)}");
        }

        break;
    case "recheck":
        Recheck(args[1], args[2]);
        break;
    case "reset":
        File.Delete(Path.Combine(RepoPaths.Root, ".data", "ep07-sessions.db"));
        if (Directory.Exists(clientDir))
        {
            Directory.Delete(clientDir, recursive: true);
        }

        Console.WriteLine("已清空会话库和客户端历史");
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

async Task Turn(string mode, string sessionId, string text)
{
    // 1. 取历史：四种模式唯一的区别
    List<ChatMessage> history;
    object? range = null;
    switch (mode)
    {
        case "none":
            history = [];
            break;
        case "memory":
            history = memory.TryGetValue(sessionId, out var kept) ? [.. kept] : [];
            range = new { source = "进程内存", messages = history.Count };
            break;
        case "client":
            history = ClientLoad(sessionId);  // 这一段代码属于客户端：它把完整历史放进请求
            range = new { source = "客户端回传", messages = history.Count, requestChars = JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions).Length };
            break;
        case "server":
            (history, var loaded) = sessions.LoadTurns(sessionId);
            range = loaded;
            break;
        default:
            throw new ArgumentException($"未知模式 {mode}");
    }

    Console.WriteLine($"[{mode}] 会话 {sessionId} · 用户：{text}");
    Console.WriteLine($"  历史：{Describe(mode, history, range)}");

    // 2. 跑一轮
    var result = await agent.RunTurnAsync(mode, sessionId, history, text, range);
    foreach (var call in result.ToolCalls)
    {
        Console.WriteLine($"  工具：{call}");
    }

    Console.WriteLine(result.Error is null ? $"  回答：{result.Answer.ReplaceLineEndings(" ")}" : $"  出错：{result.Error}");

    // 3. 存回去（出错的这一轮不存）
    if (result.Error is null)
    {
        switch (mode)
        {
            case "memory":
                memory[sessionId] = [.. history, .. result.NewMessages];
                break;
            case "client":
                ClientSave(sessionId, [.. history, .. result.NewMessages]);
                break;
            case "server":
                var turn = sessions.AppendTurn(sessionId, result.NewMessages);
                Console.WriteLine($"  保存：第 {turn} 轮，{result.NewMessages.Count} 条消息（{string.Join("、", result.NewMessages.GroupBy(m => m.Role.Value).Select(g => $"{g.Key} {g.Count()}"))}）");
                break;
        }
    }

    var grade = text.Contains("依赖") ? Grade(result) : "-";
    Console.WriteLine($"  Run {result.RunId} · 历史 {result.HistoryMessages} 条 · 首次请求输入 {result.FirstInputTokens:N0} Token · 模型 {result.ModelCalls} 次");
    Console.WriteLine($"RESULT run={result.RunId} mode={mode} session={sessionId} history={result.HistoryMessages} input={result.FirstInputTokens} tools={result.ToolCalls.Count} grade={grade}");
}

async Task Cut(string sessionId, int max)
{
    var (history, range) = sessions.LoadLastMessages(sessionId, max);
    Console.WriteLine($"[cut] 只取最近 {max} 条：{range}");
    Console.WriteLine($"  第一条是：{history.FirstOrDefault()?.Role.Value ?? "（无）"} {(history.FirstOrDefault() is { } m ? Summarize(JsonSerializer.Serialize(m, AIJsonUtilities.DefaultOptions)) : "")}");
    var result = await agent.RunTurnAsync("cut", sessionId, history, Q2, range);
    Console.WriteLine(result.Error is null ? $"  回答：{result.Answer.ReplaceLineEndings(" ")}" : $"  出错：{result.Error}");
    // 这里不自动判定：截断后模型常常一边反问「它指哪张」、一边列出几张工单，要看原文。
    Console.WriteLine($"  Run {result.RunId} · 历史 {result.HistoryMessages} 条 · 首次请求输入 {result.FirstInputTokens:N0} Token · 工具 {result.ToolCalls.Count} 次");
}

// 追问「它还有哪些依赖」的判定：依赖以工单库为准（APP-42 → APP-38、OPS-7）
string Grade(TurnResult result) => GradeAnswer(result.Answer, result.Error);

string GradeAnswer(string answer, string? error)
{
    if (error is not null)
    {
        return "error";
    }

    // 答对：提到 APP-42 和它的全部依赖，而且没有混进别的工单（反问时列出一串工单的，不算）。
    // 答对之后顺口问一句「需要我再查哪张吗」也算答对，所以先判答对，再判反问。
    var expected = store.Find("APP-42")!.DependsOn;
    var mentioned = Regex.Matches(answer, @"\b[A-Z]+-\d+\b").Select(m => m.Value).Distinct().ToList();
    if (mentioned.Contains("APP-42") && expected.All(mentioned.Contains) && mentioned.All(id => id == "APP-42" || expected.Contains(id)))
    {
        return "correct";
    }

    if (Regex.IsMatch(answer, "哪张|哪一张|哪个工单|指的是|指哪|请提供|工单编号"))
    {
        return "asked";
    }

    return mentioned.Count > 0 ? "wrong" : "other";
}

string Describe(string mode, List<ChatMessage> history, object? range) => mode switch
{
    "none" => "不带",
    "server" => range!.ToString()!,
    _ => $"{history.Count} 条（{(mode == "memory" ? "进程内存" : "客户端回传")}）",
};

List<ChatMessage> ClientLoad(string sessionId)
{
    var path = Path.Combine(clientDir, sessionId + ".json");
    return File.Exists(path) ? JsonSerializer.Deserialize<List<ChatMessage>>(File.ReadAllText(path), AIJsonUtilities.DefaultOptions)! : [];
}

void Recheck(string fromRunId, string toRunId)
{
    // matrix.sh 用会话 ID 的前缀区分做法：none- / mc- / mr- / c- / s-
    var cases = new Dictionary<string, string> { ["none"] = "none", ["mc"] = "memory-same-process", ["mr"] = "memory-restart", ["c"] = "client-restart", ["s"] = "server-restart" };
    var rows = new List<(string Case, string Grade, string RunId)>();
    foreach (var dir in Directory.GetDirectories(Path.Combine(RepoPaths.Root, "runs")).Order(StringComparer.Ordinal))
    {
        var runId = Path.GetFileName(dir);
        if (string.CompareOrdinal(runId, fromRunId) < 0 || string.CompareOrdinal(runId, toRunId) > 0 || !File.Exists(Path.Combine(dir, "events.jsonl")))
        {
            continue;
        }

        var events = File.ReadAllLines(Path.Combine(dir, "events.jsonl")).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var start = events.FirstOrDefault(e => e.GetProperty("type").GetString() == "run.start");
        var end = events.LastOrDefault(e => e.GetProperty("type").GetString() == "run.end");
        if (start.ValueKind == JsonValueKind.Undefined || end.ValueKind == JsonValueKind.Undefined
            || !start.GetProperty("data").TryGetProperty("sessionId", out var sid) || !start.GetProperty("data").GetProperty("input").GetString()!.Contains("依赖"))
        {
            continue;
        }

        var prefix = sid.GetString()!.Split('-')[0];
        if (!cases.TryGetValue(prefix, out var name))
        {
            continue;
        }

        var data = end.GetProperty("data");
        var err = data.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        rows.Add((name, GradeAnswer(data.GetProperty("answer").GetString() ?? "", err), runId));
    }

    foreach (var row in rows)
    {
        Console.WriteLine($"{row.RunId}  {row.Case,-20} {row.Grade}");
    }

    Console.WriteLine();
    Console.WriteLine($"{"做法",-20} 答对  反问  答错");
    foreach (var g in rows.GroupBy(r => r.Case))
    {
        Console.WriteLine($"{g.Key,-20} {g.Count(r => r.Grade == "correct"),2}/{g.Count(),-3} {g.Count(r => r.Grade == "asked"),3}  {g.Count(r => r.Grade is "wrong" or "other" or "error"),3}");
    }
}

void ClientSave(string sessionId, List<ChatMessage> history)
{
    Directory.CreateDirectory(clientDir);
    File.WriteAllText(Path.Combine(clientDir, sessionId + ".json"), JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions));
}

static string Summarize(string json)
{
    var message = JsonSerializer.Deserialize<ChatMessage>(json, AIJsonUtilities.DefaultOptions)!;
    var parts = message.Contents.Where(c => c is not TextContent { Text.Length: 0 }).Select(c => c switch
    {
        TextContent t when t.Text.Length > 0 => "「" + Shorten(t.Text, 40) + "」",
        TextContent => "",
        TextReasoningContent => "（推理）",
        FunctionCallContent f => $"调用 {f.Name}({string.Join(", ", f.Arguments?.Select(a => $"{a.Key}={a.Value}") ?? [])}) [{f.CallId}]",
        FunctionResultContent r => $"结果 [{r.CallId}] {Shorten(JsonSerializer.Serialize(r.Result, AgentEngineering.RunLog.RunRecorder.Json), 50)}",
        _ => c.GetType().Name,
    });
    return string.Join(" ", parts);
}

static string Shorten(string text, int max)
{
    var oneLine = text.ReplaceLineEndings(" ");
    return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
}
