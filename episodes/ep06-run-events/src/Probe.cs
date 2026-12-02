using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;

namespace AgentEngineering.Ep06.RunEvents;

/// <summary>
/// 站在页面的角度计时：从发出请求开始，记下每一次「页面能多画一点东西」的时刻。
///   第一次有东西可看：第一次收到可以显示的内容
///   最长空白：相邻两次可显示内容之间最长的间隔（含开始到第一次、最后一次到结束）
/// 同时核对事件流：Run ID 一致、序号连续、每个 tool.started 都有 tool.completed、文字增量拼起来等于最终回答。
/// </summary>
public static class Probe
{
    /// <param name="FirstContentMs">第一次有实质内容：文字，或者工具状态（不算「已开始」「正在请求模型」这类事件）。</param>
    public sealed record Row(string Mode, long FirstVisibleMs, long FirstContentMs, long LongestGapMs, long TotalMs, int Updates, bool Ok, string Note)
    {
        public string Line() =>
            $"{Mode,-7} 第一次有东西可看 {FirstVisibleMs,6:N0} ms · 第一次有实质内容 {FirstContentMs,6:N0} ms · 最长空白 {LongestGapMs,6:N0} ms · 全部结束 {TotalMs,6:N0} ms · 更新 {Updates,3} 次 · {(Ok ? "✓" : "✗")} {Note}";
    }

    public static async Task<Row> RunAsync(HttpClient http, string mode, string question, bool verbose)
    {
        var watch = Stopwatch.StartNew();
        var times = new List<long>();
        long? content = null;
        var url = $"/api/{mode}?q={Uri.EscapeDataString(question)}";
        if (verbose)
        {
            Console.WriteLine($"--- GET {url}");
        }

        if (mode == "whole")
        {
            var json = await http.GetStringAsync(url);
            times.Add(watch.ElapsedMilliseconds);
            content = watch.ElapsedMilliseconds;
            var answer = JsonDocument.Parse(json).RootElement.GetProperty("answer").GetString() ?? "";
            if (verbose)
            {
                Console.WriteLine($"  {watch.ElapsedMilliseconds,6:N0} ms  整段回答（{answer.Length} 字）：{Short(answer)}");
            }

            return Make(mode, times, content, watch.ElapsedMilliseconds, answer.Length > 0, $"回答 {answer.Length} 字");
        }

        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        var text = new StringBuilder();
        var problems = new List<string>();
        string? runId = null;
        var seq = 0;
        var openTools = new HashSet<string>();
        string? final = null;
        string? lastType = null;

        await foreach (var item in SseParser.Create(stream).EnumerateAsync())
        {
            var at = watch.ElapsedMilliseconds;
            times.Add(at);
            if (mode == "text")
            {
                content ??= at;
                text.Append(item.Data);
                if (verbose && times.Count <= 3)
                {
                    Console.WriteLine($"  {at,6:N0} ms  文字增量「{item.Data}」");
                }

                continue;
            }

            var evt = JsonSerializer.Deserialize<AgentEvent>(item.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            lastType = evt.Type;
            if (evt.Type is "text.delta" or "tool.started" or "tool.completed")
            {
                content ??= at;
            }

            runId ??= evt.RunId;
            if (evt.RunId != runId)
            {
                problems.Add($"Run ID 不一致：{evt.RunId}");
            }

            if (evt.Seq != ++seq)
            {
                problems.Add($"序号不连续：期望 {seq}，收到 {evt.Seq}");
            }

            switch (evt.Type)
            {
                case "text.delta":
                    text.Append(evt.Data.GetProperty("text").GetString());
                    break;
                case "tool.started":
                    openTools.Add(evt.Data.GetProperty("callId").GetString()!);
                    break;
                case "tool.completed":
                    if (!openTools.Remove(evt.Data.GetProperty("callId").GetString()!))
                    {
                        problems.Add("tool.completed 前面没有 tool.started");
                    }

                    break;
                case "run.completed":
                    final = evt.Data.GetProperty("answer").GetString();
                    break;
            }

            if (verbose && evt.Type != "text.delta")
            {
                Console.WriteLine($"  {at,6:N0} ms  #{evt.Seq,-3} {evt.Type,-15} {Describe(evt)}");
            }
            else if (verbose && evt.Type == "text.delta" && text.Length == evt.Data.GetProperty("text").GetString()!.Length)
            {
                Console.WriteLine($"  {at,6:N0} ms  #{evt.Seq,-3} {evt.Type,-15} 第一段文字「{evt.Data.GetProperty("text").GetString()}」……");
            }
        }

        var total = watch.ElapsedMilliseconds;
        if (mode == "text")
        {
            if (verbose)
            {
                Console.WriteLine($"  {total,6:N0} ms  结束，共 {times.Count} 段文字：{Short(text.ToString())}");
            }

            return Make(mode, times, content, total, text.Length > 0, $"文字 {text.Length} 字");
        }

        if (openTools.Count > 0)
        {
            problems.Add($"{openTools.Count} 个工具没有 tool.completed");
        }

        if (lastType != "run.completed")
        {
            problems.Add($"最后一个事件是 {lastType}");
        }
        else if (final != text.ToString())
        {
            problems.Add("文字增量拼起来不等于最终回答");
        }

        if (verbose)
        {
            Console.WriteLine($"  {total,6:N0} ms  结束 · Run {runId} · 共 {times.Count} 个事件{(problems.Count == 0 ? "" : " · 问题：" + string.Join("；", problems))}");
        }

        return Make(mode, times, content, total, problems.Count == 0, problems.Count == 0 ? $"{times.Count} 个事件，{runId}" : string.Join("；", problems));
    }

    private static Row Make(string mode, List<long> times, long? content, long total, bool ok, string note)
    {
        var points = new List<long> { 0 };
        points.AddRange(times);
        points.Add(total);
        var gap = points.Zip(points.Skip(1), (a, b) => b - a).Max();
        return new Row(mode, times.Count > 0 ? times[0] : total, content ?? total, gap, total, times.Count, ok, note);
    }

    private static string Describe(AgentEvent e) => e.Type switch
    {
        "run.started" => $"问题：{e.Data.GetProperty("question").GetString()}",
        "model.started" => $"第 {e.Data.GetProperty("round").GetInt32()} 次请求模型",
        "tool.started" => $"{e.Data.GetProperty("name").GetString()} {e.Data.GetProperty("arguments").GetString()}",
        "tool.completed" => $"{e.Data.GetProperty("name").GetString()} {e.Data.GetProperty("ms").GetInt64()} ms ↳ {e.Data.GetProperty("summary").GetString()}",
        "run.completed" => $"模型 {e.Data.GetProperty("modelCalls").GetInt32()} 次 · 工具 {e.Data.GetProperty("toolCalls").GetInt32()} 次 · 回答 {e.Data.GetProperty("answer").GetString()!.Length} 字",
        _ => e.Data.ToString(),
    };

    private static string Short(string s)
    {
        var one = s.ReplaceLineEndings(" ");
        return one.Length > 60 ? one[..60] + "…" : one;
    }
}
