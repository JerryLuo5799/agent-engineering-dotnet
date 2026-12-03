using System.Text.Json;
using System.Text.RegularExpressions;
using AgentEngineering.Ep16.Artifacts;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 16 期：Agent 生成的文件，下一步怎么找到？
// 同样让 Agent 写一份周报文件，下游（页面、下一个步骤）用三种办法找到它：
//   path      模型用 write_file 写进共享工作目录，下游从模型的回答里找文件路径
//   scan      同样用 write_file，下游扫描工作目录里这次 Run 期间新写的文件
//   register  模型用 save_report，应用登记产物（ID、Run ID、哈希、来源），下游按 Run ID 查登记表
// 两个项目（APP、OPS）的周报同时生成，模拟多人同时使用；之后再回头找一遍，看早先的文件还在不在。
//
//   dotnet run --project src -- run <path|scan|register> <APP|OPS>
//   dotnet run --project src -- matrix 5            每种做法跑 5 轮，每轮 APP、OPS 同时跑
//   dotnet run --project src -- show <产物ID>        登记信息和来源
//   dotnet run --project src -- download <产物ID> <目录>   核对哈希后复制出来

Console.OutputEncoding = System.Text.Encoding.UTF8;
var dataRoot = Path.Combine(RepoPaths.Root, ".data", "ep16");
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var tickets = new TicketStore(Path.Combine(dataRoot, "tickets.db"));
var artifacts = new ArtifactStore(Path.Combine(dataRoot, "artifacts"));
string Workspace(string mode) => Path.Combine(dataRoot, "workspace", mode);

string Instructions(string mode) => $"""
    # 职责
    你是研发中心 APP、OPS 项目的助手。今天是 2026-12-01（周二）。周报覆盖上一个完整的自然周：2026-11-23 ~ 2026-11-29。

    # 工具使用
    工单信息用工具查，不要凭印象。周报只写用户要求的那个项目的工单。
    写好的周报用 {(mode == "register" ? "save_report" : "write_file")} 保存成 Markdown 文件，最后告诉用户保存在哪里。
    """;

switch (args.FirstOrDefault())
{
    case "run":
        await RunOnce(args[1], args[2], verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    case "show":
        Show(args[1]);
        break;
    case "download":
        Download(args[1], args[2]);
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

async Task<RunResult> RunOnce(string mode, string project, bool verbose)
{
    var run = new RunRecorder(runsRoot);
    var client = ChatClientFactory.Create(ModelSettings.Load());
    var workspace = Workspace(mode);
    Directory.CreateDirectory(workspace);
    var started = DateTime.UtcNow;
    var sources = new List<string>();
    var artifactTools = new ArtifactTools(artifacts, run.RunId, () => sources);
    IList<AITool> tools = mode == "register"
        ? [new TicketTools(tickets).ListTicketsUpdated(), artifactTools.SaveReport()]
        : [new TicketTools(tickets).ListTicketsUpdated(), new WorkspaceTools(workspace).WriteFile()];
    var functions = tools.OfType<AIFunction>().ToDictionary(f => f.Name);
    var question = $"帮我写 {project} 项目这周的周报，保存成文件。";
    run.Record("run.start", new { mode, project, question });

    void Say(string s)
    {
        if (verbose)
        {
            Console.WriteLine($"[{project}] {s}");
        }
    }

    List<ChatMessage> messages = [new(ChatRole.System, Instructions(mode)), new(ChatRole.User, question)];
    var answer = "";
    for (var call = 1; call <= 6; call++)
    {
        var response = await client.GetResponseAsync(messages, new ChatOptions { Tools = tools });
        messages.AddRange(response.Messages);
        var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        if (requested.Count == 0)
        {
            answer = response.Text.Trim();
            break;
        }

        foreach (var c in requested)
        {
            var result = await functions[c.Name].InvokeAsync(new AIFunctionArguments(c.Arguments));
            if (c.Name == "list_tickets_updated" && result is not null)
            {
                // 来源由应用记录：这次 Run 读过哪些数据，而不是让模型自己说
                sources.Add($"list_tickets_updated {c.Arguments?["from"]}~{c.Arguments?["to"]}");
                sources.AddRange(Regex.Matches(JsonSerializer.Serialize(result), "\"id\":\"([A-Z]+-\\d+)\"").Select(m => m.Groups[1].Value));
            }

            var shown = c.Name is "write_file" or "save_report"
                ? $"{c.Name} {{ {(c.Arguments?.TryGetValue(c.Name == "write_file" ? "path" : "name", out var p) == true ? p : "")} }} → {result}"
                : $"{c.Name} {JsonSerializer.Serialize(c.Arguments, RunRecorder.Json)}";
            Say($"工具：{shown}");
            run.Record("tool.result", new { c.Name, arguments = c.Arguments, result = result?.ToString() });
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(c.CallId, result)]));
        }
    }

    Say("回答：" + answer.ReplaceLineEndings(" ⏎ "));
    var found = Resolve(mode, run.RunId, answer, workspace, started);
    var verdict = Grader.Check(project, found.Files, ReadFile);
    var hash = verdict == "对" ? Hash(ReadFile(found.Files[0])) : "";
    var r = new RunResult(mode, project, run.RunId, answer, started, found.Files, found.Note, verdict, hash);
    run.Record("run.end", new { answer, found = found.Files, found.Note, r.Verdict });
    Say($"下游找到：{(found.Files.Count == 0 ? "（没有）" : string.Join("、", found.Files.Select(Short)))} {found.Note}");
    Say($"判定：{r.Verdict}");
    Console.WriteLine($"RESULT run={run.RunId} mode={mode} project={project} files={found.Files.Count} verdict={r.Verdict}");
    return r;
}

// 下游怎么找文件：三种做法只差在这里
(List<string> Files, string Note) Resolve(string mode, string runId, string answer, string workspace, DateTime started)
{
    switch (mode)
    {
        case "path":
        {
            // 从模型的回答里找 .md 路径（绝对或相对工作目录）
            var paths = Regex.Matches(answer, @"[A-Za-z]:[\\/][^\s`'""，。）)]+?\.md|[\w\-./\\]+\.md")
                .Select(m => m.Value.Trim('`', '*'))
                .Select(p => Path.IsPathRooted(p) ? p : Path.Combine(workspace, p))
                .Distinct().ToList();
            var existing = paths.Where(File.Exists).ToList();
            var note = paths.Count == 0 ? "回答里没有路径" : existing.Count < paths.Count ? $"回答里的路径有 {paths.Count - existing.Count} 个不存在" : "";
            return (existing.Take(1).ToList(), note);
        }

        case "scan":
        {
            var files = Directory.GetFiles(workspace, "*", SearchOption.AllDirectories)
                .Where(f => File.GetLastWriteTimeUtc(f) >= started).ToList();
            return (files, files.Count > 1 ? $"扫到 {files.Count} 个新文件，分不出哪个是这次的" : "");
        }

        default:
        {
            var list = artifacts.ByRun(runId);
            return (list.Select(a => a.Id).ToList(), "");
        }
    }
}

string ReadFile(string pathOrId) => pathOrId.StartsWith("art_")
    ? artifacts.Read(artifacts.Find(pathOrId)!)
    : File.ReadAllText(pathOrId);

async Task Matrix(int rounds)
{
    var all = new List<RunResult>();
    foreach (var mode in new[] { "path", "scan", "register" })
    {
        var ws = Workspace(mode);
        if (Directory.Exists(ws))
        {
            Directory.Delete(ws, recursive: true);
        }

        for (var i = 0; i < rounds; i++)
        {
            // 同一轮里 APP、OPS 同时跑，共用一个工作目录
            var pair = await Task.WhenAll(RunOnce(mode, "APP", false), RunOnce(mode, "OPS", false));
            all.AddRange(pair);
        }
    }

    // 全部跑完以后，回头再找一遍早先 Run 的文件（下游晚一点才来取）
    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种做法 {rounds} 轮 × APP、OPS 同时跑）");
    Console.WriteLine("做法      当时找对  稍后再找还是原文件  当时没找到  当时找到多个");
    foreach (var g in all.GroupBy(r => r.Mode))
    {
        var later = g.ToDictionary(r => r.RunId, Later);
        Console.WriteLine($"{g.Key,-9} {g.Count(r => r.Verdict == "对"),2}/{g.Count()}       {later.Values.Count(v => v == "原文件"),2}/{g.Count()}               "
                          + $"{g.Count(r => r.Verdict == "没找到"),2}          {g.Count(r => r.Verdict.StartsWith("多个")),2}");
        foreach (var r in g)
        {
            Console.WriteLine($"   {r.RunId} {r.Project} 文件={string.Join(" | ", r.Files.Select(Short))} 当时={r.Verdict} 稍后={later[r.RunId]} {r.Note}");
        }
    }

    Console.WriteLine("（当时找对：找到正好一个文件，APP 周报里有 APP-45 没有 OPS-10，OPS 周报相反。");
    Console.WriteLine("  稍后再找：全部跑完后用同样的引用再读一次，内容哈希和当时一样才算原文件）");

    string Later(RunResult r)
    {
        if (r.Verdict != "对")
        {
            return "—";
        }

        try
        {
            return Hash(ReadFile(r.Files[0])) == r.Hash ? "原文件" : "被改写";
        }
        catch (Exception)
        {
            return "读不出来";
        }
    }
}

void Show(string id)
{
    var a = artifacts.Find(id) ?? throw new ArgumentException($"没有产物 {id}");
    Console.WriteLine($"产物 {a.Id}");
    Console.WriteLine($"  文件：{a.Name}（{a.MediaType}，{a.Size} 字节）");
    Console.WriteLine($"  SHA-256：{a.Sha256}");
    Console.WriteLine($"  生成它的 Run：{a.RunId}（runs/{a.RunId}/events.jsonl）");
    Console.WriteLine($"  创建时间：{a.CreatedAt:yyyy-MM-dd HH:mm:ss}");
    Console.WriteLine($"  来源：{string.Join("、", a.Sources)}");
}

void Download(string id, string dir)
{
    var a = artifacts.Find(id) ?? throw new ArgumentException($"没有产物 {id}");
    try
    {
        var content = artifacts.Read(a);
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, a.Name);
        File.WriteAllText(dest, content);
        Console.WriteLine($"✓ 哈希一致，已下载到 {dest}（{a.Size} 字节）");
    }
    catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
    {
        Console.WriteLine($"✗ {ex.Message}，拒绝下载");
    }
}

static string Hash(string s) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..12];

static string Short(string p) => p.Contains("workspace") ? p[(p.IndexOf("workspace", StringComparison.Ordinal) + "workspace".Length + 1)..] : p;

public sealed record RunResult(string Mode, string Project, string RunId, string Answer, DateTime Started, List<string> Files, string Note, string Verdict, string Hash);
