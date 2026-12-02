using System.Text.RegularExpressions;
using AgentEngineering.Ep11.CrossSessionMemory;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 11 期：如何实现跨会话记忆？
// 两次以前的会话里，用户说了周报格式的三条偏好（只有一条明确说了「记住」）；今天开一个新会话让它写周报。
// 比较三种记忆做法（和不用记忆的对照）：记忆怎么写入、新会话命中了哪些、周报照没照偏好写；再删除偏好，看周报是否回到默认。
//
//   dotnet run --project src -- run          跑一遍：打印每次写入、命中、两份周报和检查结果
//   dotnet run --project src -- matrix 10    跑 10 遍，统计每条偏好在删除前后的生效次数
//   dotnet run --project src -- scores       只算语义检索的相似度（不调用模型）

Console.OutputEncoding = System.Text.Encoding.UTF8;
var settings = ModelSettings.Load();
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var dataRoot = Path.Combine(RepoPaths.Root, ".data", "ep11");
using var embeddings = new LocalEmbeddings(LocalEmbeddings.DefaultDirectory);
string[] strategies = ["manual", "auto", "retrieval"];
string[] prefNames = ["三段", "每条≤20字", "风险带负责人"];

switch (args.FirstOrDefault())
{
    case "run":
        await Scenario(verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    case "scores":
        await Scores();
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

(IChatClient Client, RunRecorder Run) NewClient()
{
    var run = new RunRecorder(runsRoot);
    var http = 0;
    var client = ChatClientFactory.Create(settings, exchange =>
    {
        http++;
        run.SaveFile($"http-{http:00}-request.json", exchange.RequestBody);
        run.SaveFile($"http-{http:00}-response.json", exchange.ResponseBody);
    });
    return (client, run);
}

async Task<Dictionary<string, (bool[] Before, bool[] After)>> Scenario(bool verbose)
{
    var (client, run) = NewClient();
    var dir = Path.Combine(dataRoot, run.RunId);
    var memories = strategies.ToDictionary(s => s, s => MemoryStrategy.Create(s, dir, embeddings));
    run.Record("run.start", new { model = settings.Model, dir, topK = RetrievalMemory.TopK, threshold = RetrievalMemory.Threshold });

    // 以前的两次会话：每次会话从空的历史开始，三种做法共用同一份会话记录（省调用）。
    // 「手动保存」在用户说话时写（「记住：」开头的话）；会话结束后，「自动提取」和「语义检索」各自写记忆。
    foreach (var session in Script.PastSessions)
    {
        List<ChatMessage> messages = [new(ChatRole.System, $"""
            你是周报助手。今天是 {session.Date}。回答简短。
            """)];
        if (verbose)
        {
            Console.WriteLine($"== 以前的会话 {session.Date}");
        }

        foreach (var text in session.UserMessages)
        {
            messages.Add(new ChatMessage(ChatRole.User, text));
            await memories["manual"].OnUserMessageAsync(session.Date, text);
            var response = await client.GetResponseAsync(messages);
            messages.AddRange(response.Messages);

            if (verbose)
            {
                Console.WriteLine($"   用户：{text}");
                Console.WriteLine($"   助手：{messages.Last(m => m.Role == ChatRole.Assistant && m.Text != "").Text.Trim().ReplaceLineEndings(" ")}");
            }
        }

        var transcript = messages.Where(m => m.Role != ChatRole.System).ToList();
        await memories["auto"].AfterSessionAsync(session.Date, transcript, client);
        await memories["retrieval"].AfterSessionAsync(session.Date, transcript, client);
        if (verbose)
        {
            foreach (var e in memories.Values.SelectMany(m => m.Events).Where(e => e.Source == session.Date && e.Kind != "delete"))
            {
                Console.WriteLine($"   [{e.Strategy}] {(e.Kind == "write" ? "写入" : "去掉")}：{(e.Category == "" ? "" : e.Category + "｜")}{e.Content}");
            }
        }
    }

    foreach (var e in memories.Values.SelectMany(m => m.Events))
    {
        run.Record("memory." + e.Kind, e);
    }

    // 今天的新会话：历史是空的，只有从记忆文件里取出来的东西
    var results = new Dictionary<string, (bool[] Before, bool[] After)>();
    var baseline = await Report(client, run, "none", [], verbose, "新会话");
    results["none"] = (baseline, baseline);
    foreach (var name in strategies)
    {
        var memory = memories[name];
        var hits = await memory.RecallAsync(Script.ReportRequest);
        var before = await Report(client, run, name, hits, verbose, "新会话");

        var removed = await memory.ForgetAsync(Script.ForgetRequest);
        run.Record("memory.forget", new { strategy = name, removed = removed.Select(r => r.Content), left = memory.Load().Select(i => i.Content) });
        if (verbose)
        {
            Console.WriteLine($"-- [{name}] 删除周报格式的偏好：删掉 {removed.Count} 条");
            foreach (var r in removed)
            {
                Console.WriteLine($"   删掉：{r.Content}");
            }

            foreach (var left in memory.Load())
            {
                Console.WriteLine($"   还在：{(left.Category == "" ? "" : left.Category + "｜")}{left.Content}");
            }
        }

        var after = await Report(client, run, name, await memory.RecallAsync(Script.ReportRequest), verbose, "删除之后的新会话");
        results[name] = (before, after);
    }

    return results;
}

async Task<bool[]> Report(IChatClient client, RunRecorder run, string name, List<Hit> hits, bool verbose, string label)
{
    var system = $"""
        # 职责
        你是周报助手，根据本周的工作记录帮用户写周报。今天是 {Script.Today}。

        # 本周工作记录
        {Script.WeekRecords}
        """;
    if (hits.Count > 0)
    {
        system += "\n\n# 关于这位用户的记忆\n下面是以前的会话里记下的内容；写周报时，照用户的偏好来：\n"
                  + string.Join("\n", hits.Select(h => "- " + h.Item.Content));
    }

    var response = await client.GetResponseAsync([new(ChatRole.System, system), new(ChatRole.User, Script.ReportRequest)]);
    var report = response.Text.Trim();
    var checks = Grade(report);
    run.Record("report", new { strategy = name, label, hits = hits.Select(h => new { h.Item.Content, h.Score }), report, checks });
    if (verbose)
    {
        Console.WriteLine($"== [{name}] {label}：命中 {hits.Count} 条记忆");
        foreach (var h in hits)
        {
            Console.WriteLine($"   命中{(h.Score is { } s ? $"（相似度 {s:0.00}）" : "")}：{h.Item.Content}");
        }

        Console.WriteLine("   周报：");
        Console.WriteLine("   | " + report.ReplaceLineEndings("\n   | "));
        Console.WriteLine($"   检查：{string.Join(" ", prefNames.Select((n, i) => (checks[i] ? "✓" : "✗") + n))}");
    }

    Console.WriteLine($"RESULT run={run.RunId} strategy={name} phase={(label.StartsWith("删除") ? "after" : "before")} hits={hits.Count} checks={string.Join("", checks.Select(c => c ? "1" : "0"))}");
    return checks;
}

async Task Matrix(int n)
{
    var rows = new List<Dictionary<string, (bool[] Before, bool[] After)>>();
    for (var i = 0; i < n; i++)
    {
        rows.Add(await Scenario(verbose: false));
    }

    Console.WriteLine();
    Console.WriteLine($"== 汇总（{n} 遍；每遍：两次以前的会话 → 新会话写周报 → 删除周报格式的偏好 → 再开新会话写周报）");
    Console.WriteLine($"{"做法",-10} {"阶段",-6} {string.Join(" ", prefNames.Select(p => p.PadRight(10)))} 三条都生效");
    foreach (var name in new[] { "none" }.Concat(strategies))
    {
        foreach (var phase in name == "none" ? new[] { "before" } : ["before", "after"])
        {
            var checks = rows.Select(r => phase == "before" ? r[name].Before : r[name].After).ToList();
            var per = Enumerable.Range(0, 3).Select(i => $"{checks.Count(c => c[i])}/{n}".PadRight(12));
            Console.WriteLine($"{name,-10} {(phase == "before" ? "删除前" : "删除后"),-6} {string.Join(" ", per)} {checks.Count(c => c.All(x => x))}/{n}");
        }
    }
}

async Task Scores()
{
    var dir = Path.Combine(dataRoot, "scores");
    if (Directory.Exists(dir))
    {
        Directory.Delete(dir, recursive: true);
    }

    var memory = (RetrievalMemory)MemoryStrategy.Create("retrieval", dir, embeddings);
    foreach (var session in Script.PastSessions)
    {
        await memory.AfterSessionAsync(session.Date, session.UserMessages.Select(t => new ChatMessage(ChatRole.User, t)).ToList(), null!);
    }

    foreach (var request in new[] { Script.ReportRequest, Script.ForgetRequest })
    {
        Console.WriteLine($"== 「{request}」和以前每句话的相似度（取前 {RetrievalMemory.TopK} 条、不低于 {RetrievalMemory.Threshold}）");
        foreach (var h in await memory.ScoreAllAsync(request))
        {
            Console.WriteLine($"   {h.Score:0.000}  {h.Item.Source}  {h.Item.Content}");
        }
    }
}

// 三条偏好分别检查：
// 三段：小标题只有「完成」「进行中」「风险」三类（「本周完成」「风险与阻塞」也算），没有别的小标题（比如「下周计划」）。
// 每条≤20字：每个条目（去掉开头的符号和结尾括号里的负责人）不超过 20 个字：汉字一个算一个字，连在一起的英文、数字（APP-38、22）算一个，标点不算。
// 风险带负责人：「风险」下面至少一条，而且每条最后都是括号里的负责人，比如（周强）。
static bool[] Grade(string report)
{
    var bullet = new Regex(@"^(?:[-*•·]|\d+[.、)）])\s*(.+)$");
    var owner = new Regex(@"[（(](?:李娜|陈晨|周强|王磊)(?:[、，,/](?:李娜|陈晨|周强|王磊))*[）)]$");
    var sections = new List<(string Kind, List<string> Items)>();
    foreach (var raw in report.Split('\n'))
    {
        var line = raw.Trim().Replace("**", "");
        if (line == "" || line.StartsWith("---") || line.StartsWith('>'))
        {
            continue;
        }

        var m = bullet.Match(line);
        if (m.Success)
        {
            if (sections.Count == 0)
            {
                sections.Add(("其他", []));
            }

            sections[^1].Items.Add(m.Groups[1].Value.Trim().TrimEnd('。', '；', ';'));
            continue;
        }

        var heading = line.TrimStart('#', ' ').TrimEnd('：', ':', ' ');
        if (heading.Length <= 12 && !heading.Contains("周报"))
        {
            var kind = heading.Contains("进行") ? "进行中" : heading.Contains("完成") ? "完成" : heading.Contains("风险") ? "风险" : "其他";
            sections.Add((kind, []));
        }
    }

    var kinds = sections.Select(s => s.Kind).ToList();
    var threeSections = kinds.Count == 3 && kinds.Distinct().Count() == 3 && !kinds.Contains("其他");
    var items = sections.SelectMany(s => s.Items).ToList();
    var short20 = items.Count > 0 && items.All(i => Words(owner.Replace(i, "")) <= 20);
    var risk = sections.Where(s => s.Kind == "风险").SelectMany(s => s.Items).ToList();
    var riskOwner = risk.Count > 0 && risk.All(i => owner.IsMatch(i));
    return [threeSections, short20, riskOwner];
}

static int Words(string text) => Regex.Matches(text, @"\p{IsCJKUnifiedIdeographs}|[A-Za-z0-9][A-Za-z0-9\-.:/%]*").Count;
