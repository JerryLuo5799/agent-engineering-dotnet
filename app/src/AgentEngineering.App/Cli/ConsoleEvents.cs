using System.Text.Json;
using AgentEngineering.App.Agent;

namespace AgentEngineering.App.Cli;

/// <summary>命令行里怎么显示运行事件：一个事件一行（编号、类型、一句话），文字增量攒起来，结束时打印回答。</summary>
public sealed class ConsoleEvents
{
    public string? RunId { get; private set; }

    public string Answer { get; private set; } = "";

    public bool Failed { get; private set; }

    public JsonElement? Completed { get; private set; }

    public void Print(AgentEvent e)
    {
        RunId ??= e.RunId;
        var d = e.Data;
        switch (e.Type)
        {
            case EventTypes.TextDelta:
                return;
            case EventTypes.RunStarted:
                Console.WriteLine($"Run {e.RunId} · 模型 {Str(d, "model")}{(Str(d, "toolsMode") is { Length: > 0 } mode ? $" · 工具 {mode}" : "")}");
                Line(e, $"问题：{Str(d, "question")}");
                if (d.TryGetProperty("context", out var ctx) && ctx.ValueKind == JsonValueKind.Object)
                {
                    var compression = ctx.TryGetProperty("compression", out var c) && c.ValueKind == JsonValueKind.Object ? $"，本轮触发压缩（第 {string.Join("、", c.GetProperty("turns").EnumerateArray())} 轮）" : "";
                    var facts = ctx.TryGetProperty("factsApplied", out var fa) && fa.ValueKind == JsonValueKind.True ? "，带会话事实" : "";
                    Console.WriteLine($"     上下文：会话 {Str(ctx, "sessionId")}，库里 {Int(ctx, "historyMessages")} 条历史 → 按任务装配（项目 {Str(ctx, "project")}）带 {Int(ctx, "assembledMessages")} 条{compression}{facts}；记忆 {Int(ctx, "memories")} 条");
                }

                break;
            case EventTypes.ModelStarted:
                var purpose = d.TryGetProperty("purpose", out var p) ? $"（{p.GetString()}）" : "";
                var est = d.TryGetProperty("estimatedInput", out var ei) ? $"，估算输入 {ei.GetInt32():N0} Token" : "";
                Line(e, $"第 {Int(d, "round")} 次请求模型{purpose}{est}");
                if (d.TryGetProperty("trims", out var trims))
                {
                    foreach (var t in trims.EnumerateArray())
                    {
                        Console.WriteLine($"     裁剪：{t.GetString()}");
                    }
                }

                break;
            case EventTypes.ToolStarted:
                Line(e, $"调用 {Str(d, "name")} {Str(d, "arguments")}");
                break;
            case EventTypes.ToolCompleted:
                Line(e, $"{Str(d, "name")} {(d.GetProperty("isError").GetBoolean() ? "✗" : "✓")} {Int(d, "ms")} ms · {Str(d, "summary")}");
                if (d.TryGetProperty("trimmed", out var tr) && tr.ValueKind == JsonValueKind.String)
                {
                    Console.WriteLine($"     裁剪：{tr.GetString()}");
                }

                break;
            case EventTypes.RunCompleted:
                Completed = d.Clone();
                Answer = Str(d, "answer");
                Line(e, $"完成：{Str(d, "stopReasonText", "—")} · 模型 {Int(d, "modelCalls")} 次 · 工具 {Int(d, "toolCalls")} 次 · Token {Int(d, "tokens"):N0}"
                        + (d.TryGetProperty("artifacts", out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > 0 ? $" · 产物 {string.Join("、", a.EnumerateArray())}" : ""));
                break;
            case EventTypes.RunFailed:
                Failed = true;
                Answer = Str(d, "error");
                Line(e, $"失败：{Str(d, "error")}");
                break;
            default:
                Line(e, $"{Raw(d)}");
                break;
        }
    }

    public void PrintAnswer()
    {
        Console.WriteLine();
        Console.WriteLine(Failed ? $"失败：{Answer}" : $"回答：\n{Answer}");
        if (RunId is not null)
        {
            Console.WriteLine();
            Console.WriteLine($"Run 记录：{RunId}");
        }
    }

    private static void Line(AgentEvent e, string text) => Console.WriteLine($"  #{e.Seq,-2} {e.Type,-15} {text}");

    private static string Str(JsonElement d, string name, string fallback = "") =>
        d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static int Int(JsonElement d, string name) =>
        d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static string Raw(JsonElement d)
    {
        var text = d.GetRawText();
        return text.Length <= 160 ? text : text[..160] + "…";
    }
}
