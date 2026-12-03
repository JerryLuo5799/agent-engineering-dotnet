using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEngineering.Ep15.Agent;
using AgentEngineering.Ep15.Tickets;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 15 期：工具什么时候该做成独立服务？
// 同一份只读工单查询（Tickets/TicketQueries.cs），两种接法：
//   inproc  进程内工具：AIFunctionFactory 直接包装方法
//   mcp     本地 MCP Server（TicketMcpServer，stdio）：Agent 启动它的进程，握手后列出工具再调用
//   mcp-tuned  同 mcp，但 Server 回包中文不转义、客户端只把文本交给模型（见 ToolHosts.cs 的 TextResultTool）
//
//   dotnet run --project src/Agent -- tools                     两种方式交给模型的工具定义是否一致
//   dotnet run --project src/Agent -- bench 200                 不调用模型：启动开销和单次调用耗时
//   dotnet run --project src/Agent -- run <inproc|mcp|mcp-tuned> [故障]   故障：crash-after:1 | throw | hang
//   dotnet run --project src/Agent -- matrix 5                  两种方式各跑 N 遍，比较结果、token 和耗时

Console.OutputEncoding = System.Text.Encoding.UTF8;
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var queries = new TicketQueries(TicketQueries.OpenStore());
const string Question = "APP-42 现在什么状态？它依赖的工单进展怎样？";
const string Instructions = """
    # 职责
    你是研发中心 APP、OPS 项目的助手。今天是 2026-12-01（周二）。

    # 工具使用
    工单信息用工具查，不要凭印象。工具出错时，说明哪些信息没查到，不要编造。
    """;
var callTimeout = TimeSpan.FromSeconds(5);

switch (args.FirstOrDefault())
{
    case "tools":
        await ShowTools();
        break;
    case "bench":
        await Bench(int.Parse(args[1]));
        break;
    case "run":
        await RunOnce(args[1], args.ElementAtOrDefault(2), verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

async Task ShowTools()
{
    var sw = Stopwatch.StartNew();
    await using var server = await McpTicketServer.StartAsync();
    var startMs = sw.Elapsed.TotalMilliseconds;
    var info = server.Client.ServerInfo!;
    Console.WriteLine($"MCP Server：{info.Name} {info.Version} · 协议 {server.Client.NegotiatedProtocolVersion} · 启动+握手+列工具 {startMs:0} ms");
    var inproc = InProcessTools.Create(queries).OfType<AIFunction>().ToList();
    foreach (var t in server.Tools)
    {
        var local = inproc.Single(f => f.Name == t.Name);
        var same = t.Description == local.Description
                   && JsonNode.DeepEquals(JsonNode.Parse(t.JsonSchema.GetRawText()), JsonNode.Parse(local.JsonSchema.GetRawText()));
        Console.WriteLine($"- {t.Name}：{t.Description}");
        Console.WriteLine($"  MCP 参数：   {JsonSerializer.Serialize(t.JsonSchema, RunRecorder.Json)}");
        Console.WriteLine($"  进程内参数：{JsonSerializer.Serialize(local.JsonSchema, RunRecorder.Json)}");
        Console.WriteLine($"  和进程内工具的定义{(same ? "一致" : "不一致")}");
    }
}

async Task Bench(int n)
{
    // 冷启动：每次新起一个 Server 进程，到列出工具为止
    var starts = new List<double>();
    for (var i = 0; i < 5; i++)
    {
        var sw = Stopwatch.StartNew();
        await using var s = await McpTicketServer.StartAsync();
        starts.Add(sw.Elapsed.TotalMilliseconds);
    }

    Console.WriteLine($"MCP Server 启动+握手+列工具（5 次）：{string.Join("、", starts.Select(x => x.ToString("0")))} ms");

    var inproc = InProcessTools.Create(queries).OfType<AIFunction>().Single(f => f.Name == TicketQueries.GetName);
    await using var server = await McpTicketServer.StartAsync();
    var mcp = server.Tools.Single(t => t.Name == TicketQueries.GetName);
    var app42 = new AIFunctionArguments { ["id"] = "APP-42" };

    async Task<List<double>> Time(AIFunction f)
    {
        await f.InvokeAsync(app42); // 预热
        var list = new List<double>();
        for (var i = 0; i < n; i++)
        {
            var sw = Stopwatch.StartNew();
            await f.InvokeAsync(app42);
            list.Add(sw.Elapsed.TotalMilliseconds);
        }

        return list;
    }

    static string Stat(List<double> xs)
    {
        var s = xs.Order().ToList();
        return $"中位数 {s[s.Count / 2]:0.00} ms · P95 {s[(int)(s.Count * 0.95)]:0.00} ms";
    }

    Console.WriteLine($"get_ticket APP-42 × {n}（同一个 Server 进程）");
    Console.WriteLine($"  进程内：{Stat(await Time(inproc))}");
    Console.WriteLine($"  MCP：   {Stat(await Time(mcp))}");

}

async Task<Result> RunOnce(string mode, string? fault, bool verbose)
{
    var run = new RunRecorder(runsRoot);
    var http = 0;
    string? toolsJson = null;
    var client = ChatClientFactory.Create(ModelSettings.Load(), exchange =>
    {
        http++;
        run.SaveFile($"http-{http:00}-request.json", exchange.RequestBody);
        run.SaveFile($"http-{http:00}-response.json", exchange.ResponseBody);
        toolsJson ??= JsonNode.Parse(exchange.RequestBody)?["tools"]?.ToJsonString();
    });

    void Say(string s)
    {
        if (verbose)
        {
            Console.WriteLine(s);
        }
    }

    var total = Stopwatch.StartNew();
    McpTicketServer? server = null;
    double startMs = 0;
    IList<AITool> tools;
    var tuned = mode == "mcp-tuned";
    if (mode.StartsWith("mcp"))
    {
        var sw = Stopwatch.StartNew();
        server = await McpTicketServer.StartAsync(fault, tuned);
        startMs = sw.Elapsed.TotalMilliseconds;
        tools = [.. server.Tools];
        Say($"-- 启动 MCP Server：{startMs:0} ms，发现工具：{string.Join("、", tools.Select(t => t.Name))}");
    }
    else
    {
        tools = InProcessTools.Create(queries, Fault.Parse(fault));
    }

    run.Record("run.start", new { mode, fault, question = Question, tools = tools.Select(t => t.Name), startMs });
    List<ChatMessage> messages = [new(ChatRole.System, Instructions), new(ChatRole.User, Question)];
    var answer = "";
    long inputTokens = 0;
    double toolMs = 0;
    var calls = new List<string>();
    var errors = 0;
    var restarts = 0;
    const int MaxCalls = 6;
    for (var call = 1; call <= MaxCalls; call++)
    {
        var last = call == MaxCalls;
        if (last)
        {
            messages.Add(new ChatMessage(ChatRole.User, "工具次数已用完，请根据已经查到的资料直接回答。"));
        }

        var response = await client.GetResponseAsync(messages, last ? null : new ChatOptions { Tools = tools });
        inputTokens += response.Usage?.InputTokenCount ?? 0;
        Say($"-- 第 {call} 次请求模型：输入 {response.Usage?.InputTokenCount} token");
        messages.AddRange(response.Messages);
        var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        if (requested.Count == 0 || last)
        {
            answer = response.Text.Trim();
            break;
        }

        foreach (var c in requested)
        {
            var label = $"{c.Name} {JsonSerializer.Serialize(c.Arguments, RunRecorder.Json)}";
            var sw = Stopwatch.StartNew();
            object? result;
            try
            {
                result = await Invoke(c);
            }
            catch (Exception ex)
            {
                errors++;
                if (ex is not OperationCanceledException && server is not null && !await Alive(server))
                {
                    // Server 进程已经退出：Agent 还活着。记下故障，重启 Server，同一个调用再试一次（重启后不再注入故障）
                    Say($"   工具：{label} → ✗ {ex.GetType().Name}，Server 进程已退出（{sw.Elapsed.TotalMilliseconds:0} ms 后发现）");
                    run.Record("tool.server_exited", new { c.Name, error = ex.Message });
                    await server.DisposeAsync();
                    var rs = Stopwatch.StartNew();
                    server = await McpTicketServer.StartAsync(tuned: tuned);
                    restarts++;
                    tools = [.. server.Tools];
                    Say($"   重启 MCP Server：{rs.Elapsed.TotalMilliseconds:0} ms，重试");
                    sw.Restart();
                    result = await Invoke(c);
                }
                else
                {
                    var why = ex is OperationCanceledException ? $"{callTimeout.TotalSeconds:0} 秒内没有返回，已放弃" : ex.Message;
                    result = new { error = $"工单服务出错：{why}" };
                    run.Record("tool.error", new { c.Name, error = why });
                }
            }

            toolMs += sw.Elapsed.TotalMilliseconds;
            var text = result as string ?? JsonSerializer.Serialize(result, RunRecorder.Json);
            calls.Add(label);
            Say($"   工具：{label} → {sw.Elapsed.TotalMilliseconds:0.0} ms · {Short(text)}");
            run.Record("tool.result", new { c.Name, arguments = c.Arguments, result = text, ms = sw.Elapsed.TotalMilliseconds });
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(c.CallId, result)]));
        }
    }

    if (server is not null)
    {
        foreach (var line in server.ServerLog)
        {
            Say($"   [Server stderr] {line}");
        }

        await server.DisposeAsync();
    }

    var r = new Result(mode, fault ?? "", Grader.Correct(answer), calls.Count, errors, restarts, inputTokens, http,
        startMs, toolMs, total.Elapsed.TotalMilliseconds, toolsJson?.Length ?? 0, Hash(toolsJson));
    run.Record("run.end", new { answer, result = r, calls });
    Say("== 回答：");
    Say("   " + answer.ReplaceLineEndings("\n   "));
    Say($"   检查：{(r.Correct ? "✓" : "✗")}状态和两个依赖都答对 · 工具调用 {r.ToolCalls} 次 · 出错 {r.Errors} 次 · 重启 Server {r.Restarts} 次");
    Say($"   输入合计 {r.InputTokens} token · 请求 {r.Requests} 次 · 工具定义 {r.ToolsChars} 字符（{r.ToolsHash}）");
    Say($"   耗时：启动 Server {r.StartMs:0} ms · 工具 {r.ToolMs:0} ms · 全程 {r.TotalMs:0} ms");
    Say($"   实际请求：runs/{run.RunId}/");
    Console.WriteLine($"RESULT run={run.RunId} mode={mode} fault={fault} correct={r.Correct} calls={r.ToolCalls} errors={r.Errors} restarts={r.Restarts} input={r.InputTokens} start={r.StartMs:0} tool={r.ToolMs:0} total={r.TotalMs:0} tools={r.ToolsHash}");
    return r;

    async Task<object?> Invoke(FunctionCallContent c)
    {
        using var cts = new CancellationTokenSource(callTimeout);
        var f = tools.OfType<AIFunction>().Single(t => t.Name == c.Name);
        // 进程内的方法是同步的，卡住时 CancellationToken 叫不停它，只能放到线程池上、等到超时就不再等它
        return await Task.Run(() => f.InvokeAsync(new AIFunctionArguments(c.Arguments), cts.Token).AsTask(), cts.Token).WaitAsync(cts.Token);
    }
}

async Task Matrix(int n)
{
    var results = new List<Result>();
    for (var i = 0; i < n; i++)
    {
        foreach (var mode in new[] { "inproc", "mcp", "mcp-tuned" })
        {
            results.Add(await RunOnce(mode, null, verbose: false));
        }
    }

    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种 {n} 遍，无故障）");
    Console.WriteLine("方式     答对   工具调用  输入token  启动Server  工具耗时  全程      工具定义");
    foreach (var g in results.GroupBy(r => r.Mode))
    {
        double Med(Func<Result, double> f)
        {
            var s = g.Select(f).Order().ToList();
            return s[s.Count / 2];
        }

        Console.WriteLine($"{g.Key,-8} {g.Count(r => r.Correct)}/{g.Count()}   {Med(r => r.ToolCalls),4:0}     {Med(r => r.InputTokens),7:0}    {Med(r => r.StartMs),6:0} ms  {Med(r => r.ToolMs),5:0} ms  {Med(r => r.TotalMs),6:0} ms  {string.Join(",", g.Select(r => r.ToolsHash).Distinct())}");
    }

    Console.WriteLine("（中位数；工具定义 = 第一次请求里 tools 字段的 SHA-256 前 8 位）");
}

static async Task<bool> Alive(McpTicketServer server)
{
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await server.Client.PingAsync(cancellationToken: cts.Token);
        return true;
    }
    catch
    {
        return false;
    }
}

static string Short(string s) => s.Length <= 90 ? s : s[..90] + "…";

static string Hash(string? s) => s is null ? "-"
    : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..8];

public sealed record Result(string Mode, string Fault, bool Correct, int ToolCalls, int Errors, int Restarts, long InputTokens, int Requests,
    double StartMs, double ToolMs, double TotalMs, int ToolsChars, string ToolsHash);
