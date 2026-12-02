// 第 02 期：模型的输出什么时候可以交给下游？
//
// 同一份会议纪要，抽出待办，写进待办表（下游）。三道关：
//   prompt    提示词约定 JSON 格式，应用自己反序列化  —— 格式靠模型自觉
//   schema    把 ActionItem 的 JSON Schema 随请求发给模型 —— 格式有约束，内容没人管
//   validate  Schema + 应用层业务校验，通过的才入库      —— 不合格的拦下并给出原因
// 纪要是语音转写整理的，「陈晨」被转成了「陈辰」：格式完全合法，但项目里没有这个人。

using AgentEngineering.Ep02.OutputToDownstream;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var command = args.ElementAtOrDefault(0) ?? "validate";
var repeat = int.TryParse(args.ElementAtOrDefault(1), out var n) ? n : 1;
var meetingDate = new DateOnly(2026, 11, 27);
var store = new TicketStore();
var actionItems = new ActionItemStore(store.DatabasePath);

switch (command)
{
    case "reset":
        store.Reset();
        Console.WriteLine($"已按样例数据重建工单库：{store.DatabasePath}");
        return 0;

    case "minutes":
        Console.WriteLine(SampleDocs.Read(SampleDocs.WeeklyMinutes));
        return 0;

    case "prompt" or "schema" or "validate":
        var minutes = SampleDocs.Read(SampleDocs.WeeklyMinutes);
        var extractor = new Extractor(ModelSettings.Load(), Path.Combine(RepoPaths.Root, "runs"));
        var validator = BusinessValidator.For(store, meetingDate);
        var verbose = repeat == 1;
        var stats = new Stats();

        for (var i = 1; i <= repeat; i++)
        {
            var extraction = command == "prompt"
                ? await extractor.ByPromptAsync(minutes, verbose)
                : await extractor.BySchemaAsync(minutes, verbose);
            var verdicts = extraction.Items?.Select(validator.Check).ToList();
            stats.Add(extraction, verdicts);

            if (!verbose)
            {
                Console.WriteLine($"  {i,2}. {Stats.OneLine(extraction, verdicts)}");
                continue;
            }

            Report.Print(extraction, verdicts, command == "validate", actionItems);
        }

        if (!verbose)
        {
            stats.Print(command, repeat);
        }

        return 0;

    default:
        Console.WriteLine("用法：dotnet run -- [prompt|schema|validate] [重复次数] | minutes | reset");
        return 1;
}
