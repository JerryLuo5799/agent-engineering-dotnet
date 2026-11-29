using System.Text.Json.Nodes;
using AgentEngineering.SampleData;

namespace AgentEngineering.Ep01.AgentRun;

/// <summary>
/// 通过条件：回答里提到的工单状态，必须能在本次 Run 记录里找到出处（工具回包或应用查询），并且和数据库当前状态一致。
/// </summary>
public static class Verifier
{
    private static readonly string[] Statuses = ["待处理", "进行中", "阻塞", "已解决", "已关闭"];

    public static bool Print(RunResult result, TicketStore store)
    {
        var current = store.Find("APP-42")!.Status;
        var mentioned = Statuses.Where(s => result.Answer.Contains(s, StringComparison.Ordinal)).ToList();

        // 本次 Run 里，哪些事件带回了 APP-42 的数据？
        var evidence = result.Run.Events
            .Where(e => e.Type is "tool.result" or "app.query")
            .Select(e => (e.Seq, e.Type, Status: (e.Data?["result"] as JsonObject)?["status"]?.GetValue<string>()))
            .Where(e => e.Status is not null)
            .ToList();

        Console.WriteLine();
        Console.WriteLine($"验证（数据库当前状态：{current}）");
        Console.WriteLine($"  回答提到的状态：{(mentioned.Count > 0 ? string.Join("、", mentioned) : "无")}");

        bool pass;
        if (evidence.Count == 0)
        {
            Console.WriteLine("  ✗ 本次 Run 没有任何数据回包，回答里的状态无从追溯");
            pass = false;
        }
        else
        {
            var (seq, type, status) = evidence[^1];
            var traced = mentioned.Contains(status!);
            Console.WriteLine(traced
                ? $"  ✓ 「{status}」来自事件 #{seq} {type}"
                : $"  ✗ 事件 #{seq} {type} 返回「{status}」，回答里没有用它");
            pass = traced && status == current;
            if (status != current)
            {
                Console.WriteLine($"  ✗ 回包里的状态「{status}」与数据库当前状态「{current}」不一致");
            }
        }

        Console.WriteLine(pass ? "  结果：通过" : "  结果：不通过");
        Console.WriteLine($"  Run 记录：runs/{result.Run.RunId}/events.jsonl");
        return pass;
    }
}
