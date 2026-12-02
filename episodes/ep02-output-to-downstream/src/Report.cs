namespace AgentEngineering.Ep02.OutputToDownstream;

public static class Report
{
    /// <summary>打印一次抽取的结果，并把结果交给下游（写待办表）。validate 模式下只写业务校验通过的。</summary>
    public static void Print(Extraction extraction, List<Verdict>? verdicts, bool gate, ActionItemStore store)
    {
        var run = extraction.Run;
        Console.WriteLine();
        if (extraction.Items is null || verdicts is null)
        {
            Console.WriteLine("模型原始回复（前 160 字）：");
            Console.WriteLine("  " + Extractor.Shorten(extraction.RawText, 160));
            Console.WriteLine();
            Console.WriteLine($"✗ 无法交给下游：{extraction.ParseError}");
            Console.WriteLine($"  Run 记录：runs/{run.RunId}/events.jsonl");
            return;
        }

        Console.WriteLine(gate ? "抽到的待办 + 业务校验：" : "抽到的待办（没有业务校验）：");
        foreach (var v in verdicts)
        {
            var i = v.Item;
            var mark = !gate ? "  ·" : v.Accepted ? "  ✓" : "  ✗";
            Console.WriteLine($"{mark} {i.Assignee,-3} {i.DueDate:MM-dd}  {i.Ticket ?? "—",-6} {i.Title}");
            if (gate)
            {
                foreach (var p in v.Problems)
                {
                    Console.WriteLine($"       ↳ {p}");
                }
            }
        }

        var toWrite = gate ? verdicts.Where(v => v.Accepted).Select(v => v.Item).ToList() : extraction.Items;
        var rejected = gate ? verdicts.Where(v => !v.Accepted).ToList() : [];
        foreach (var v in rejected)
        {
            Extractor.Log(run, false, run.Record("validation.reject", new { item = v.Item, problems = v.Problems }), "");
        }

        store.Clear(); // 每次演示从空表开始，表里就是这一次交给下游的东西
        var written = store.Insert(toWrite, run.RunId);
        run.Record("downstream.write", new { table = "action_items", written, rejected = rejected.Count });

        Console.WriteLine();
        Console.WriteLine(gate
            ? $"写入待办表 {written} 条，拦下 {rejected.Count} 条"
            : $"写入待办表 {written} 条（包括 {string.Join("、", extraction.Items.Select(x => x.Assignee).Distinct())}）");
        Console.WriteLine($"  Run 记录：runs/{run.RunId}/events.jsonl");
    }
}

/// <summary>重复运行时的统计：样本很小，只用来看「会不会发生」。</summary>
public sealed class Stats
{
    private int _parsed;
    private int _withTypo;
    private int _typoRejected;
    private readonly Dictionary<string, int> _errors = [];
    private readonly List<int> _counts = [];

    public void Add(Extraction e, List<Verdict>? verdicts)
    {
        if (e.Items is null)
        {
            _errors[e.ParseError!] = _errors.GetValueOrDefault(e.ParseError!) + 1;
            return;
        }

        _parsed++;
        _counts.Add(e.Items.Count);
        if (e.Items.Any(IsTypo))
        {
            _withTypo++;
        }

        if (verdicts?.Any(v => IsTypo(v.Item) && !v.Accepted) == true)
        {
            _typoRejected++;
        }
    }

    public static string OneLine(Extraction e, List<Verdict>? verdicts) => e.Items is null
        ? $"✗ {e.ParseError}"
        : $"✓ {e.Items.Count} 条，业务校验拦下 {verdicts!.Count(v => !v.Accepted)} 条：{string.Join("；", verdicts!.Where(v => !v.Accepted).SelectMany(v => v.Problems))}";

    public void Print(string mode, int total)
    {
        Console.WriteLine();
        Console.WriteLine($"{mode} × {total}：能反序列化 {_parsed} 次，失败 {total - _parsed} 次");
        foreach (var (error, count) in _errors)
        {
            Console.WriteLine($"  失败原因 {count} 次：{error}");
        }

        if (_parsed > 0)
        {
            Console.WriteLine($"  抽到的条数：{string.Join(" ", _counts)}");
            Console.WriteLine($"  含「陈辰」的 {_withTypo} 次，业务校验拦下 {_typoRejected} 次");
        }
    }

    private static bool IsTypo(ActionItem item) => item.Assignee == "陈辰";
}
