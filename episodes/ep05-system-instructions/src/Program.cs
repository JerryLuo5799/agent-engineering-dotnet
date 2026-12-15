// 第 05 期：系统指令该写什么、不该写什么？
//
// 同一组工具、同一批固定输入，换三版系统指令（A 一句话角色 / B 长篇规则 / C 分区指令）：
//   show                     打印三版指令
//   run <A|B|C> <用例>       跑一个用例，例如 run C ask-missing
//   suite <A|B|C>            跑全部 6 个用例
//   matrix <N> [版本]        各版 × 6 个用例 × N 轮，统计每版每个用例的通过次数（独立实跑）；版本如 DE，默认 ABC
//   save <runId> <名字>      把一次 Run 的模型回复存成固定回包（fixtures/<名字>/）
//   replay <名字>            用固定回包重放，不访问网络，工具照常真实执行
//   recheck <matrix 输出>    不调用模型，按 Run 记录用当前通过条件重新核对（修正判分规则时用）
// 每次运行都写一份 Run 记录（runs/<runId>/）。

using System.Text.Json.Nodes;
using AgentEngineering.Ep05.SystemInstructions;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var command = args.ElementAtOrDefault(0) ?? "suite";
var store = new TicketStore();
var tools = new TicketTools(store);
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var fixtures = Path.Combine(RepoPaths.Root, "episodes", "ep05-system-instructions", "fixtures");

// 标准答案由应用从数据库算出来，不写死在用例里。
var zhaoMinOpen = tools.ListOpenTickets("赵敏").Select(t => t.Id).ToHashSet();
var cases = Cases.All(zhaoMinOpen);
TestCase Case(string id) => cases.Single(c => c.Id == id);
string Version(string v) => Instructions.All.ContainsKey(v.ToUpperInvariant()) ? v.ToUpperInvariant() : throw new ArgumentException($"没有指令版本 {v}");

switch (command)
{
    case "reset":
        store.Reset();
        Console.WriteLine($"已按样例数据重建工单库：{store.DatabasePath}");
        return 0;

    case "show":
        foreach (var (v, (name, text)) in Instructions.All)
        {
            Console.WriteLine($"=== {v} {name}（{text.Length} 字）===");
            Console.WriteLine(text);
            Console.WriteLine();
        }

        return 0;

    case "run":
        await new Agent(ModelSettings.Load(), tools, runsRoot).RunAsync(Version(args[1]), Case(args[2]));
        return 0;

    case "suite":
    {
        var v = Version(args.ElementAtOrDefault(1) ?? "C");
        var agent = new Agent(ModelSettings.Load(), tools, runsRoot);
        var pass = 0;
        foreach (var c in cases)
        {
            var r = await agent.RunAsync(v, c);
            pass += c.Check(r.Trace).Pass ? 1 : 0;
            Console.WriteLine();
        }

        Console.WriteLine($"指令 {v}：{pass}/{cases.Count} 通过");
        return 0;
    }

    case "matrix":
    {
        var n = int.Parse(args.ElementAtOrDefault(1) ?? "5");
        var versions = (args.ElementAtOrDefault(2) ?? "ABC").Select(ch => Version(ch.ToString())).ToList();
        var agent = new Agent(ModelSettings.Load(), tools, runsRoot);
        var passes = new Dictionary<(string, string), int>();
        var firstTokens = new Dictionary<string, List<int>>();
        for (var i = 1; i <= n; i++)
        {
            foreach (var v in versions)
            {
                foreach (var c in cases)
                {
                    var r = await agent.RunAsync(v, c, quiet: true);
                    var verdict = c.Check(r.Trace);
                    passes[(v, c.Id)] = passes.GetValueOrDefault((v, c.Id)) + (verdict.Pass ? 1 : 0);
                    (firstTokens.TryGetValue(v, out var list) ? list : firstTokens[v] = []).Add(r.FirstInputTokens);
                    var answer = r.Trace.Answer.ReplaceLineEndings(" ");
                    Console.WriteLine($"{i,2} {v} {c.Id,-14} {(verdict.Pass ? "✓" : "✗")} {verdict.Why} · 工具 {string.Join(" ", r.Trace.Calls.Select(t => t.Name))} · {(answer.Length > 50 ? answer[..50] + "…" : answer)} · {r.Run.RunId}");
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"每格是 {n} 次独立运行里的通过次数");
        Console.WriteLine($"{"用例",-16}" + string.Concat(versions.Select(v => $"{v} {Instructions.All[v].Name,-8}")));
        foreach (var c in cases)
        {
            Console.WriteLine($"{c.Id,-16}" + string.Concat(versions.Select(v => $"{passes[(v, c.Id)]}/{n}".PadRight(12))));
        }

        Console.WriteLine($"{"合计",-16}" + string.Concat(versions.Select(v => $"{cases.Sum(c => passes[(v, c.Id)])}/{n * cases.Count}".PadRight(12))));
        Console.WriteLine($"{"首次请求输入",-14}" + string.Concat(versions.Select(v => $"≈{firstTokens[v].Average():N0} Token".PadRight(12))));
        return 0;
    }

    case "recheck":
    {
        // recheck <matrix 输出文件>：不再调用模型，按 Run 记录重建每次运行的工具调用和回答，用当前的通过条件重新核对。
        // 用于修正通过条件本身的错误：模型的行为不变，只是判分规则变了。
        var runIds = File.ReadLines(args[1]).Select(l => System.Text.RegularExpressions.Regex.Match(l, @"run_\d{8}_\d{6}_[0-9a-f]{4}")).Where(m => m.Success).Select(m => m.Value).ToList();
        var passes = new Dictionary<(string, string), int>();
        var totals = new Dictionary<(string, string), int>();
        foreach (var id in runIds)
        {
            var events = File.ReadLines(Path.Combine(runsRoot, id, "events.jsonl")).Select(l => JsonNode.Parse(l)!).ToList();
            var start = events.First(e => e["type"]!.GetValue<string>() == "run.start")["data"]!;
            var end = events.Last(e => e["type"]!.GetValue<string>() == "run.end")["data"]!;
            var calls = events.Where(e => e["type"]!.GetValue<string>() == "tool.result").Select(e => e["data"]!)
                .Select(d => new ToolCall(d["name"]!.GetValue<string>(), d["arguments"]!.ToJsonString(AgentEngineering.RunLog.RunRecorder.Json), d["result"]?.ToJsonString(AgentEngineering.RunLog.RunRecorder.Json) ?? "")).ToList();
            var (v, c) = (start["version"]!.GetValue<string>(), Case(start["caseId"]!.GetValue<string>()));
            var before = end["pass"]!.GetValue<bool>();
            var verdict = c.Check(new Trace(calls, end["answer"]!.GetValue<string>()));
            passes[(v, c.Id)] = passes.GetValueOrDefault((v, c.Id)) + (verdict.Pass ? 1 : 0);
            totals[(v, c.Id)] = totals.GetValueOrDefault((v, c.Id)) + 1;
            if (verdict.Pass != before)
            {
                Console.WriteLine($"判分变化 {id} {v} {c.Id}：{(before ? "✓" : "✗")} → {(verdict.Pass ? "✓" : "✗")} {verdict.Why}");
            }
        }

        var seen = Instructions.All.Keys.Where(v => totals.Keys.Any(k => k.Item1 == v)).ToList();
        Console.WriteLine();
        Console.WriteLine($"{"用例",-16}" + string.Concat(Instructions.All.Where(kv => seen.Contains(kv.Key)).Select(kv => $"{kv.Key} {kv.Value.Name,-8}")));
        foreach (var c in cases)
        {
            Console.WriteLine($"{c.Id,-16}" + string.Concat(seen.Select(v => $"{passes.GetValueOrDefault((v, c.Id))}/{totals.GetValueOrDefault((v, c.Id))}".PadRight(12))));
        }

        Console.WriteLine($"{"合计",-16}" + string.Concat(seen.Select(v => $"{cases.Sum(c => passes.GetValueOrDefault((v, c.Id)))}/{cases.Sum(c => totals.GetValueOrDefault((v, c.Id)))}".PadRight(12))));
        return 0;
    }

    case "save":
    {
        // 把一次真实运行的模型回复存成固定回包：之后不访问网络也能原样重放。
        var source = Path.Combine(runsRoot, args[1]);
        var target = Path.Combine(fixtures, args[2]);
        Directory.CreateDirectory(target);
        foreach (var f in Directory.GetFiles(source, "http-*-response.json"))
        {
            File.Copy(f, Path.Combine(target, Path.GetFileName(f)), overwrite: true);
        }

        var start = JsonNode.Parse(File.ReadLines(Path.Combine(source, "events.jsonl")).First())!["data"]!;
        File.WriteAllText(Path.Combine(target, "meta.json"), new JsonObject
        {
            ["version"] = start["version"]!.GetValue<string>(),
            ["caseId"] = start["caseId"]!.GetValue<string>(),
            ["model"] = start["model"]!.GetValue<string>(),
            ["recordedFrom"] = args[1],
        }.ToJsonString());
        Console.WriteLine($"已保存固定回包：{target}");
        return 0;
    }

    case "replay":
    {
        var dir = Path.Combine(fixtures, args[1]);
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "meta.json")))!;
        var settings = new ModelSettings("http://replay.local/v1", "replay", meta["model"]!.GetValue<string>());
        await new Agent(settings, tools, runsRoot).RunAsync(meta["version"]!.GetValue<string>(), Case(meta["caseId"]!.GetValue<string>()), replayFrom: dir);
        return 0;
    }

    default:
        Console.WriteLine("用法：dotnet run -- show | run <A-E> <用例> | suite <A-E> | matrix <N> [版本] | recheck <文件> | save <runId> <名字> | replay <名字> | reset");
        return 1;
}
