// 第 01 期：一次 Agent Run 到底发生了什么？
//
// 同一个问题，三种做法：
//   ask    直接问模型          —— 模型只能凭训练数据回答
//   fixed  应用固定查数据       —— 应用决定查什么，模型只负责组织语言
//   agent  模型决定是否调用工具 —— 模型提出调用，应用执行，再把回包交还给模型
// 每次运行都写一份 Run 记录（runs/<runId>/），最后验证回答里的状态能不能追溯到工具回包。

using AgentEngineering.Ep01.AgentRun;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var command = args.ElementAtOrDefault(0) ?? "agent";
var store = new TicketStore();

switch (command)
{
    case "reset":
        store.Reset();
        Console.WriteLine($"已按样例数据重建工单库：{store.DatabasePath}");
        return 0;

    case "set-status":
        // 模拟有人在工单系统里改了状态：用来验证回答跟着实时数据变。
        var (id, status) = (args[1], args[2]);
        store.SetStatus(id, status, DateTime.Now);
        Console.WriteLine($"已把 {id} 的状态改为「{status}」");
        return 0;

    case "ask" or "fixed" or "agent":
        var question = args.ElementAtOrDefault(1) ?? "APP-42 现在是什么状态？";
        var settings = ModelSettings.Load();
        var runner = new AgentRunner(settings, store, Path.Combine(RepoPaths.Root, "runs"));
        var result = command switch
        {
            "ask" => await runner.AskModelDirectlyAsync(question),
            "fixed" => await runner.AppFetchesFirstAsync(question),
            _ => await runner.ModelDecidesAsync(question),
        };
        Verifier.Print(result, store);
        return 0;

    default:
        Console.WriteLine("用法：dotnet run -- [ask|fixed|agent] \"问题\" | set-status <工单> <状态> | reset");
        return 1;
}
