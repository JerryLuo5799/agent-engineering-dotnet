// 第 03 期：如何设计一个模型容易调用的工具？
//
// 同一个问题、同一个手写循环，两种工具定义：
//   generic   通用查询：query_database(sql)，模型自己写 SQL
//   business  按业务能力拆分：find_open_tickets(priority, week) + get_ticket(id)
// 每次运行都写一份 Run 记录（runs/<runId>/），最后用应用算出的标准答案核对回答里的工单编号。
//   generic|business N    重复 N 次，统计通过次数（样本小，只看会不会发生）
//   replay <runId>        用那次 Run 录下的模型回复（固定回包）重放，工具照常真实执行

using System.Text.Json.Nodes;
using AgentEngineering.Ep03.ToolDesign;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

Console.OutputEncoding = System.Text.Encoding.UTF8;

// 固定「今天」，让「上周」每次都指同一周，演示可以复现。
var today = new DateOnly(2026, 12, 3);
const string Question = "上周新建的 P1 工单里，哪些还没关闭？";

var command = args.ElementAtOrDefault(0) ?? "business";
var store = new TicketStore();
var runsRoot = Path.Combine(RepoPaths.Root, "runs");

switch (command)
{
    case "reset":
        store.Reset();
        Console.WriteLine($"已按样例数据重建工单库：{store.DatabasePath}");
        return 0;

    case "generic" or "business" when args.Length < 2:
    {
        var loop = new AgentLoop(ModelSettings.Load(), runsRoot, today);
        var result = await loop.RunAsync(command, ToolsFor(command), Question);
        Verifier.Print(Verifier.Check(result.Answer, Verifier.Expected(store, today)));
        return 0;
    }

    case "generic" or "business":
    {
        var n = int.Parse(args[1]);
        var loop = new AgentLoop(ModelSettings.Load(), runsRoot, today, quiet: true);
        var expected = Verifier.Expected(store, today);
        var passed = 0;
        for (var i = 1; i <= n; i++)
        {
            var result = await loop.RunAsync(command, ToolsFor(command), Question);
            var check = Verifier.Check(result.Answer, expected);
            passed += check.Passed ? 1 : 0;
            Console.WriteLine($"{i,2}. {(check.Passed ? "✓" : "✗ " + Verifier.Describe(check))} · 工具 {result.Calls.Count} 次 · {result.Run.RunId}");
            foreach (var c in result.Calls)
            {
                Console.WriteLine($"      {c.Name} {c.Arguments}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{command} × {n}：通过 {passed} 次（标准答案 {string.Join("、", expected)}）");
        return 0;
    }

    case "replay":
    {
        var dir = Path.Combine(runsRoot, args[1]);
        var start = JsonNode.Parse(File.ReadLines(Path.Combine(dir, "events.jsonl")).First())!;
        var mode = start["data"]!["mode"]!.GetValue<string>();
        // 固定回包不访问网络，端点和密钥用不上。
        var settings = new ModelSettings("http://replay.local/v1", "replay", start["data"]!["model"]!.GetValue<string>());
        var loop = new AgentLoop(settings, runsRoot, today);
        var result = await loop.RunAsync(mode, ToolsFor(mode), Question, replayFrom: dir);
        Verifier.Print(Verifier.Check(result.Answer, Verifier.Expected(store, today)));
        return 0;
    }

    default:
        Console.WriteLine("用法：dotnet run -- [generic|business] [N] | replay <runId> | reset");
        return 1;
}

IList<AITool> ToolsFor(string mode) =>
    mode == "generic" ? new GenericTools(store).All() : new BusinessTools(store, today).All();
