// 第 06 期：如何实时展示 Agent 的运行过程？
//
// 同一个问题「汇总本周的阻塞项」，三种交给页面的方式（同一个 StreamingAgent）：
//   GET /api/whole?q=    整段返回：Run 跑完才回一个 JSON
//   GET /api/text?q=     文本流式：SSE，只推文字增量
//   GET /api/events?q=   类型化运行事件：SSE，按同一个 Run ID 推 run / model / text / tool 事件
// 页面：wwwroot/index.html（原生 JS，EventSource）。
//
//   dotnet run --project src                  启动网站 http://127.0.0.1:5056
//   dotnet run --project src -- probe [N]     启动网站后，用 HttpClient 依次请求三个接口 N 轮，记录每个接口第一次有东西可看的时间、最长的空白时间
//   dotnet run --project src -- reset

using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Text.Json;
using AgentEngineering.Ep06.RunEvents;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var command = args.ElementAtOrDefault(0) ?? "serve";
var store = new TicketStore();
if (command == "reset")
{
    store.Reset();
    Console.WriteLine($"已按样例数据重建工单库：{store.DatabasePath}");
    return 0;
}

const string Url = "http://127.0.0.1:5056";
var today = new DateOnly(2026, 12, 3);
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var settings = ModelSettings.Load();

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls(Url);
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

// 每次请求新建一个 Agent；事件同时写进 Run 记录（runs/<runId>/events.jsonl），方便事后核对页面看到的东西。
async IAsyncEnumerable<AgentEvent> Run(string q, string mode, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
{
    var agent = new StreamingAgent(ChatClientFactory.Create(settings), new TicketTools(store), today);
    RunRecorder? run = null;
    await foreach (var evt in agent.RunAsync(q, ct))
    {
        run ??= new RunRecorder(runsRoot);
        run.Record(evt.Type, new { mode, agentRunId = evt.RunId, evt.Seq, evt.AtMs, data = evt.Data });
        yield return evt;
    }
}

// ① 整段返回：等 Run 结束，回一个 JSON。
app.MapGet("/api/whole", async (string q, CancellationToken ct) =>
{
    var events = new List<AgentEvent>();
    await foreach (var evt in Run(q, "whole", ct))
    {
        events.Add(evt);
    }

    var last = events[^1];
    return Results.Json(new { runId = last.RunId, answer = last.Data.GetProperty("answer").GetString(), elapsedMs = last.AtMs });
});

// ② 文本流式：只把文字增量推出去，工具在跑的时候页面什么也收不到。
app.MapGet("/api/text", (string q, CancellationToken ct) =>
    TypedResults.ServerSentEvents(TextOnly(Run(q, "text", ct))));

static async IAsyncEnumerable<string> TextOnly(IAsyncEnumerable<AgentEvent> events)
{
    await foreach (var evt in events)
    {
        if (evt.Type == "text.delta")
        {
            yield return evt.Data.GetProperty("text").GetString()!;
        }
    }
}

// ③ 类型化运行事件：每个事件带 Run ID、序号、类型；页面按类型决定怎么画。
app.MapGet("/api/events", (string q, CancellationToken ct) =>
    TypedResults.ServerSentEvents(Typed(Run(q, "events", ct))));

static async IAsyncEnumerable<SseItem<AgentEvent>> Typed(IAsyncEnumerable<AgentEvent> events)
{
    await foreach (var evt in events)
    {
        yield return new SseItem<AgentEvent>(evt, evt.Type) { EventId = evt.Seq.ToString() };
    }
}

if (command == "serve")
{
    Console.WriteLine($"打开 {Url} ；模型 {settings.Model}");
    await app.RunAsync();
    return 0;
}

if (command != "probe")
{
    Console.WriteLine("用法：dotnet run -- [serve] | probe [N] | reset");
    return 1;
}

// ---------------------------------------------------------------- probe：站在页面的角度计时
await app.StartAsync();
var n = int.Parse(args.ElementAtOrDefault(1) ?? "1");
const string Question = "汇总本周的阻塞项";
using var http = new HttpClient { BaseAddress = new Uri(Url), Timeout = TimeSpan.FromMinutes(5) };
var rows = new List<Probe.Row>();
for (var i = 1; i <= n; i++)
{
    foreach (var mode in new[] { "whole", "text", "events" })
    {
        var row = await Probe.RunAsync(http, mode, Question, verbose: i == 1);
        rows.Add(row);
        Console.WriteLine($"{i,2} {row.Line()}");
    }
}

Console.WriteLine();
Console.WriteLine($"{n} 轮汇总（毫秒，中位数 / 最小–最大）");
foreach (var g in rows.GroupBy(r => r.Mode))
{
    static string Stat(IEnumerable<long> xs)
    {
        var s = xs.Order().ToList();
        return $"{s[s.Count / 2],6:N0}（{s[0]:N0}–{s[^1]:N0}）";
    }

    Console.WriteLine($"{g.Key,-7} 第一次有东西可看 {Stat(g.Select(r => r.FirstVisibleMs))} · 第一次有实质内容 {Stat(g.Select(r => r.FirstContentMs))} · 最长空白 {Stat(g.Select(r => r.LongestGapMs))} · 全部结束 {Stat(g.Select(r => r.TotalMs))} · 核对 {g.Count(r => r.Ok)}/{g.Count()}");
}

await app.StopAsync();
return 0;
