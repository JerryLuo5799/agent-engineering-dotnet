using AgentEngineering.App;
using AgentEngineering.App.ActionItems;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Artifacts;
using AgentEngineering.App.Cli;
using AgentEngineering.App.Escalation;
using AgentEngineering.App.Web;

// 项目周报助手（第一季完整版）。
//   dotnet run --project app/src/AgentEngineering.App -- <命令> [参数] [--tools inproc|mcp] [--today yyyy-MM-dd] [--user 用户] [--url http://127.0.0.1:5058]
//
//   serve                          起 Web 页面和 API（默认命令）
//   ask <会话ID> "<问题>"           在这个会话里问一轮，打印事件和回答
//   report <会话ID>                 写这周的周报（load_skill → 查询 → save_report 登记产物）
//   artifacts                      产物列表
//   show <产物ID>                   登记信息、来源和内容（先核对哈希）
//   download <产物ID> <目录>        核对哈希后下载；文件被改过就拒绝
//   escalations                    升级清单：规范走检索，工单走业务查询，引用核验
//   action-items                   从周会纪要提取待办，业务校验后入库
//   memory [list]                  记忆列表
//   memory forget <条目ID|删除请求>  删除记忆（「周报格式的偏好都删掉」这种请求走模型，只说删哪几条）
//   memory extract <会话ID>         从这个会话提取记忆（等同 end）
//   end <会话ID>                    会话结束：提取记忆
//   reset                          重建样例工单库，清空 app 自己的数据（.data/app/）
Console.OutputEncoding = System.Text.Encoding.UTF8;

var (positional, options) = ParseArgs(args);
var command = positional.FirstOrDefault() ?? "serve";
var rest = positional.Skip(1).ToList();

var appOptions = AppOptions.Default with
{
    Today = options.TryGetValue("--today", out var today) ? AppOptions.ParseDate(today) : AppOptions.DefaultToday,
    ToolsMode = options.GetValueOrDefault("--tools", AppOptions.InProc),
    UserId = options.GetValueOrDefault("--user", "default"),
};
if (appOptions.ToolsMode is not (AppOptions.InProc or AppOptions.Mcp))
{
    Console.Error.WriteLine("--tools 只能是 inproc 或 mcp");
    return 2;
}

if (command == "reset")
{
    AppServices.Reset(appOptions);
    Console.WriteLine($"已重建样例工单库并清空 app 数据：{appOptions.DataDir}");
    return 0;
}

if (command is "help" or "--help" or "-h")
{
    Console.WriteLine("用法见 Program.cs 开头的注释，或 app/README.md。");
    return 0;
}

try
{
    await using var app = await AppServices.CreateAsync(appOptions, log: Console.Error.WriteLine);
    var chat = new ChatService(app);
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cancel.Cancel();
    };
    return await RunCommandAsync(command, rest, app, chat, options, cancel.Token);
}
catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FileNotFoundException)
{
    Console.Error.WriteLine($"出错：{ex.Message}");
    return 1;
}

static async Task<int> RunCommandAsync(string command, List<string> rest, AppServices app, ChatService chat, Dictionary<string, string> options, CancellationToken ct)
{
    switch (command)
    {
        case "serve":
            return await ServeAsync(app, chat, options.GetValueOrDefault("--url", "http://127.0.0.1:5058"));

        case "ask" when rest.Count >= 2:
            return await PrintRunAsync(chat.TurnAsync(rest[0], string.Join(" ", rest.Skip(1)), ct), app);

        case "report" when rest.Count >= 1:
            return await PrintRunAsync(chat.ReportAsync(rest[0], ct), app);

        case "artifacts":
            var all = app.Artifacts.All();
            Console.WriteLine(all.Count == 0 ? "（还没有产物）" : $"{"ID",-13}{"文件名",-34}{"大小",8}  {"创建时间",-19}  Run");
            foreach (var a in all)
            {
                Console.WriteLine($"{a.Id,-13}{a.Name,-34}{a.Size,8}  {a.CreatedAt:yyyy-MM-dd HH:mm:ss}  {a.RunId}");
            }

            return 0;

        case "show" when rest.Count >= 1:
            return Show(app, rest[0]);

        case "download" when rest.Count >= 2:
            return Download(app, rest[0], rest[1]);

        case "escalations":
            return await PrintEscalationsAsync(app, ct);

        case "action-items":
            return await PrintActionItemsAsync(app, ct);

        case "memory":
            return await MemoryAsync(app, chat, rest, ct);

        case "end" when rest.Count >= 1:
            return await ExtractMemoryAsync(chat, rest[0], ct);

        default:
            Console.Error.WriteLine("命令不对或缺参数。用法见 Program.cs 开头的注释，或 app/README.md。");
            return 2;
    }
}

static (List<string> Positional, Dictionary<string, string> Options) ParseArgs(string[] args)
{
    var positional = new List<string>();
    var options = new Dictionary<string, string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i].StartsWith("--", StringComparison.Ordinal))
        {
            options[args[i]] = i + 1 < args.Length ? args[++i] : "";
        }
        else
        {
            positional.Add(args[i]);
        }
    }

    return (positional, options);
}

static async Task<int> PrintRunAsync(IAsyncEnumerable<AgentEvent> events, AppServices app)
{
    var view = new ConsoleEvents();
    await foreach (var evt in events)
    {
        view.Print(evt);
    }

    view.PrintAnswer();
    if (view.Completed is { } done && done.TryGetProperty("artifacts", out var artifacts) && artifacts.GetArrayLength() > 0)
    {
        foreach (var id in artifacts.EnumerateArray().Select(a => a.GetString()!))
        {
            var a = app.Artifacts.Find(id)!;
            Console.WriteLine($"产物 {a.Id}：{a.Name}（{a.Size} 字节，SHA-256 {a.Sha256[..12]}…，来源 {a.Sources.Count} 项）");
        }
    }

    return view.Failed ? 1 : 0;
}

static int Show(AppServices app, string id)
{
    var a = app.Artifacts.Find(id);
    if (a is null)
    {
        Console.Error.WriteLine($"没有产物 {id}");
        return 1;
    }

    Console.WriteLine($"产物 {a.Id}");
    Console.WriteLine($"  文件：{a.Name}（{a.MediaType}，{a.Size} 字节）");
    Console.WriteLine($"  SHA-256：{a.Sha256}");
    Console.WriteLine($"  生成它的 Run：{a.RunId}（{Path.Combine(app.Options.RunsDir, a.RunId, "events.jsonl")}）");
    Console.WriteLine($"  创建时间：{a.CreatedAt:yyyy-MM-dd HH:mm:ss}");
    Console.WriteLine("  来源（应用在循环里记录的，不是模型自己说的）：");
    foreach (var s in a.Sources)
    {
        Console.WriteLine($"    - {s}");
    }

    try
    {
        var content = app.Artifacts.Read(a);   // 先核对哈希
        Console.WriteLine("  哈希核对：✓ 一致");
        Console.WriteLine("  ---- 内容 ----");
        Console.WriteLine(content);
        return 0;
    }
    catch (ArtifactIntegrityException ex)
    {
        Console.WriteLine($"  哈希核对：✗ {ex.Message}，拒绝读取");
        return 1;
    }
}

static int Download(AppServices app, string id, string directory)
{
    var a = app.Artifacts.Find(id);
    if (a is null)
    {
        Console.Error.WriteLine($"没有产物 {id}");
        return 1;
    }

    try
    {
        var dest = app.Artifacts.Download(a, directory);
        Console.WriteLine($"✓ 哈希一致，已下载到 {dest}（{a.Size} 字节）");
        return 0;
    }
    catch (ArtifactIntegrityException ex)
    {
        Console.WriteLine($"✗ {ex.Message}，拒绝下载");
        return 1;
    }
}

static async Task<int> PrintEscalationsAsync(AppServices app, CancellationToken ct)
{
    var view = new ConsoleEvents();
    EscalationResult? result = null;
    await foreach (var evt in new EscalationService(app).RunAsync(r => result = r, ct))
    {
        view.Print(evt);
    }

    if (result is null)
    {
        view.PrintAnswer();
        return 1;
    }

    Console.WriteLine();
    Console.WriteLine($"结论：{result.Conclusion}");
    Console.WriteLine($"（今天 {app.Options.Today:yyyy-MM-dd}；第一次核验没通过 {result.FirstPassFailed} 条{(result.Rewritten ? "，已让模型重写一次" : "")}）");
    foreach (var d in result.Decisions)
    {
        Console.WriteLine();
        Console.WriteLine($"{d.Action}｜{d.Ticket}｜{d.Reason}{(d.TicketSeen ? "" : "（注意：这次没有查到过这张工单）")}");
        foreach (var v in d.Verified)
        {
            Console.WriteLine($"    依据 ✓ [{v.MatchedId}] 「{v.Claim.Quote}」");
            Console.WriteLine($"         {v.Claim.Statement}");
        }

        if (d.Verified.Count == 0)
        {
            Console.WriteLine("    依据：（没有通过核验的引用）");
        }
    }

    if (result.Unverified.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("未核验（已从依据里拿掉）：");
        foreach (var u in result.Unverified)
        {
            Console.WriteLine($"  ✗ [{u.Claim.Source}]「{u.Claim.Quote}」——{u.Problem}");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"Run 记录：{result.RunId}");
    return view.Failed ? 1 : 0;
}

static async Task<int> PrintActionItemsAsync(AppServices app, CancellationToken ct)
{
    var view = new ConsoleEvents();
    ActionItemsResult? result = null;
    await foreach (var evt in new ActionItemService(app).RunAsync(r => result = r, ct))
    {
        view.Print(evt);
    }

    if (result is null)
    {
        view.PrintAnswer();
        return 1;
    }

    Console.WriteLine();
    Console.WriteLine($"纪要：{result.Source}（开会日期 {ActionItemService.MeetingDate:yyyy-MM-dd}）");
    Console.WriteLine($"入库 {result.Stored} 条：");
    foreach (var i in result.Accepted)
    {
        Console.WriteLine($"  ✓ {i.Assignee}｜{i.Title}｜{i.DueDate:yyyy-MM-dd}｜{i.Ticket ?? "-"}");
    }

    Console.WriteLine($"被拦下 {result.Rejected.Count} 条：");
    foreach (var r in result.Rejected)
    {
        Console.WriteLine($"  ✗ {r.Item.Assignee}｜{r.Item.Title}｜{r.Item.DueDate:yyyy-MM-dd}｜{r.Item.Ticket ?? "-"}");
        foreach (var p in r.Problems)
        {
            Console.WriteLine($"      原因：{p}");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"Run 记录：{result.RunId}");
    return 0;
}

static async Task<int> MemoryAsync(AppServices app, ChatService chat, List<string> rest, CancellationToken ct)
{
    switch (rest.FirstOrDefault() ?? "list")
    {
        case "list":
            PrintMemory(app);
            return 0;

        case "forget" when rest.Count >= 2:
            var target = string.Join(" ", rest.Skip(1));
            if (System.Text.RegularExpressions.Regex.IsMatch(target, @"^m\d+$"))
            {
                Console.WriteLine(app.Memory.Remove(app.Options.UserId, target) ? $"已删除 {target}" : $"没有记忆 {target}");
            }
            else
            {
                PrintMerge(await chat.ForgetAsync(target, ct));
            }

            PrintMemory(app);
            return 0;

        case "extract" when rest.Count >= 2:
            return await ExtractMemoryAsync(chat, rest[1], ct);

        default:
            Console.Error.WriteLine("用法：memory [list] | memory forget <条目ID|删除请求> | memory extract <会话ID>");
            return 2;
    }
}

static async Task<int> ExtractMemoryAsync(ChatService chat, string sessionId, CancellationToken ct)
{
    PrintMerge(await chat.EndSessionAsync(sessionId, ct));
    return 0;
}

static void PrintMerge(AgentEngineering.App.Memory.MergeResult r)
{
    foreach (var a in r.Added)
    {
        Console.WriteLine($"  + {a.Id} [{a.Category}] {a.Content}");
    }

    foreach (var d in r.Removed)
    {
        Console.WriteLine($"  - {d.Id} [{d.Category}] {d.Content}");
    }

    foreach (var i in r.Ignored)
    {
        Console.WriteLine($"  （忽略）{i}");
    }

    if (r.Added.Count + r.Removed.Count == 0)
    {
        Console.WriteLine("  记忆没有变化");
    }
}

static void PrintMemory(AppServices app)
{
    var items = app.Memory.List(app.Options.UserId);
    Console.WriteLine($"用户 {app.Options.UserId} 的记忆（{app.Memory.PathOf(app.Options.UserId)}）：{(items.Count == 0 ? "（空）" : "")}");
    foreach (var i in items)
    {
        Console.WriteLine($"  {i.Id,-5}[{i.Category}] {i.Content}（{i.Source}）");
    }
}

static async Task<int> ServeAsync(AppServices app, ChatService chat, string url)
{
    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, WebRootPath = "wwwroot" });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls(url);
    builder.Services.ConfigureHttpJsonOptions(o =>
    {
        o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });
    var web = builder.Build();
    web.UseDefaultFiles();
    web.UseStaticFiles();
    web.MapAppApi(app, chat);
    Console.WriteLine($"打开 {url} ；模型 {app.ModelName} ；今天 {app.Options.Today:yyyy-MM-dd} ；工具 {app.Options.ToolsMode} ；数据 {app.Options.DataDir}");
    await web.RunAsync();
    return 0;
}
