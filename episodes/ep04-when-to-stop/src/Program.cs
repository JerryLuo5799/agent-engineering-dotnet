// 第 04 期：多步工具调用什么时候该停？
//
// 同一个问题「哪个任务延期风险最大？」，三种循环方式：
//   single                 只给一轮工具
//   loop [calls] [tokens]  手写循环 + 停止条件（默认 8 次模型调用、20000 Token）
//   framework [n]          框架托管循环 UseFunctionInvocation（MaximumIterationsPerRequest，默认 40）
//   stuck                  固定回包（构造的）：模型反复提出同一个调用，看手写循环怎么停
// 每次运行都写一份 Run 记录（runs/<runId>/），最后核对停止原因、预算和回答的出处。

using AgentEngineering.Ep04.WhenToStop;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var today = new DateOnly(2026, 12, 3);
const string Question = "哪个任务延期风险最大？";

var command = args.ElementAtOrDefault(0) ?? "loop";
var store = new TicketStore();
var tools = new TicketTools(store);
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
int Arg(int i, int fallback) => args.Length > i ? int.Parse(args[i]) : fallback;

switch (command)
{
    case "reset":
        store.Reset();
        Console.WriteLine($"已按样例数据重建工单库：{store.DatabasePath}");
        return 0;

    case "single":
    {
        var result = await new Runner(ModelSettings.Load(), tools, runsRoot, today).SingleAsync(Question);
        Verifier.Print(result, 2);
        return 0;
    }

    case "loop":
    {
        var policy = new StopPolicy(Arg(1, 8), Arg(2, 20000));
        var result = await new Runner(ModelSettings.Load(), tools, runsRoot, today).LoopAsync(Question, policy);
        Verifier.Print(result, policy.MaxModelCalls);
        return 0;
    }

    case "framework":
    {
        var result = await new Runner(ModelSettings.Load(), tools, runsRoot, today).FrameworkAsync(Question, Arg(1, 40));
        Verifier.Print(result, null);
        return 0;
    }

    case "stuck":
    {
        // 构造的固定回包：模型第 2、3 轮都要 get_ticket APP-38（见 fixtures/stuck/README.md）。不访问网络。
        var dir = Path.Combine(RepoPaths.Root, "episodes", "ep04-when-to-stop", "fixtures", "stuck");
        var settings = new ModelSettings("http://replay.local/v1", "replay", "fixture");
        var policy = new StopPolicy(8, 20000);
        var result = await new Runner(settings, tools, runsRoot, today).LoopAsync(Question, policy, replayFrom: dir);
        Verifier.Print(result, policy.MaxModelCalls);
        return 0;
    }

    case "repeat":
    {
        // repeat <single|loop|framework> <N>：每次一行，最后汇总（样本小，只看会不会发生）
        var mode = args[1];
        var n = int.Parse(args[2]);
        var runner = new Runner(ModelSettings.Load(), tools, runsRoot, today);
        var lines = new List<string>();
        for (var i = 1; i <= n; i++)
        {
            var writer = Console.Out;
            Console.SetOut(TextWriter.Null); // 只留汇总行
            var result = mode switch
            {
                "single" => await runner.SingleAsync(Question),
                "framework" => await runner.FrameworkAsync(Question, 40),
                _ => await runner.LoopAsync(Question, new StopPolicy(8, 20000)),
            };
            Console.SetOut(writer);
            var first = result.Answer.Trim().Split('\n')[0];
            var ok = first.StartsWith("风险最大：", StringComparison.Ordinal) && Verifier.Untraceable(result).Count == 0;
            var line = $"{i,2}. {(ok ? "✓" : "✗")} {result.StopReason} · 模型 {result.ModelCalls} 次 · 工具 {result.ToolCalls} 次 · Token {result.Tokens:N0} · {(first.Length > 40 ? first[..40] + "…" : first)} · {result.Run.RunId}";
            Console.WriteLine(line);
            lines.Add(line);
        }

        Console.WriteLine();
        Console.WriteLine($"{mode} × {n}：通过 {lines.Count(l => l.Contains(" ✓ "))} 次");
        return 0;
    }

    default:
        Console.WriteLine("用法：dotnet run -- single | loop [calls] [tokens] | framework [n] | stuck | repeat <mode> <N> | reset");
        return 1;
}
