using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentEngineering.App.Artifacts;
using AgentEngineering.App.Context;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Tools;

/// <summary>
/// 第 16 期：产物的「来源」由应用在循环里记录——这次 Run 调过哪些查询、读到了哪些工单和规范片段，不让模型自己说。
/// 模型说「我参考了 APP-99」不算数；只有工具真的回过的编号才算。
/// </summary>
public sealed partial class SourceTracker
{
    private readonly List<string> _queries = [];
    private readonly SortedSet<string> _items = new(StringComparer.Ordinal);

    /// <summary>读到的工单编号（工具回包里出现过的 id 字段）。</summary>
    public IReadOnlySet<string> TicketIds => _items.Where(i => !i.Contains('#')).ToHashSet();

    /// <summary>检索到过的规范片段 id（policy#R1 这种）。</summary>
    public IReadOnlySet<string> ChunkIds => _items.Where(i => i.Contains('#')).ToHashSet();

    public void Record(string toolName, IDictionary<string, object?>? arguments, string resultText)
    {
        _queries.Add($"{toolName} {JsonSerializer.Serialize(arguments ?? new Dictionary<string, object?>(), TokenCounter.Compact)}".TrimEnd());
        try
        {
            Collect(JsonNode.Parse(resultText));
        }
        catch (JsonException)
        {
            // 不是 JSON（比如 Skill 的文字）：只记查询
        }
    }

    /// <summary>登记产物时写进去的来源：查询 + 读到的工单和片段，去重排序。</summary>
    public IReadOnlyList<string> All() => [.. _queries.Concat(_items).Distinct().Order(StringComparer.Ordinal)];

    private void Collect(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    if (name == "id" && value is JsonValue v && v.TryGetValue<string>(out var id) && (TicketIdRegex().IsMatch(id) || ChunkIdRegex().IsMatch(id)))
                    {
                        _items.Add(id);
                    }
                    else
                    {
                        Collect(value);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Collect(item);
                }

                break;
        }
    }

    [GeneratedRegex(@"^[A-Z]{2,5}-\d+$")]
    private static partial Regex TicketIdRegex();

    [GeneratedRegex(@"^[a-z]+#[A-Z]\d+$")]
    private static partial Regex ChunkIdRegex();
}

/// <summary>哪些工具这次 Run 可以用。</summary>
public sealed record ToolSet(bool Docs = true, bool Skills = true, bool SaveReport = true)
{
    public static readonly ToolSet Everything = new();

    /// <summary>升级清单：只要查询和规范检索。</summary>
    public static readonly ToolSet QueriesOnly = new(Docs: true, Skills: false, SaveReport: false);
}

public sealed record ToolResult(string Text, bool IsError, long Ms);

/// <summary>
/// 一次 Run 用的工具：把工单查询（进程内或 MCP，第 15 期）、检索（第 12 期）、Skill（第 14 期）、登记产物（第 16 期）放在一起，
/// 给循环一个入口：交给模型的工具定义，和「按名字调用，返回回包文本」。出错和超时都变成回包里的 error，循环照常往下走。
/// </summary>
public sealed class ToolBox
{
    public const string SaveReportName = "save_report";
    public const string SaveReportDescription = "把报告保存为一个产物并登记，返回产物 ID。";

    private readonly ITicketHost _tickets;
    private readonly Dictionary<string, AIFunction> _local = [];
    private readonly List<AITool> _definitions = [];

    public ToolBox(ITicketHost tickets, KnowledgeBase? knowledge, SkillLibrary? skills, ArtifactStore? artifacts, string runId, ToolSet? set = null)
    {
        set ??= ToolSet.Everything;
        _tickets = tickets;
        _definitions.AddRange(tickets.Tools);
        if (set.Docs && knowledge is not null)
        {
            Add(knowledge.Tool());
        }

        if (set.Skills && skills is not null)
        {
            Add(skills.Tool(name => Sources.Record(SkillLibrary.LoadName, new Dictionary<string, object?> { ["name"] = name }, "")));
        }

        if (set.SaveReport && artifacts is not null)
        {
            Add(AIFunctionFactory.Create(
                ([Description("文件名，例如 weekly-report.md")] string name, [Description("Markdown 内容")] string content) =>
                {
                    // 存放位置、ID、来源都由应用决定；模型只给显示名和内容
                    var a = artifacts.Save(runId, name, content, Sources.All());
                    Saved.Add(a);
                    return $"已登记产物 {a.Id}（{a.Name}，{a.Size} 字节）";
                },
                name: SaveReportName, description: SaveReportDescription));
        }
    }

    public SourceTracker Sources { get; } = new();

    public List<Artifact> Saved { get; } = [];

    public IList<AITool> Definitions => _definitions;

    public async Task<ToolResult> InvokeAsync(string name, IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            string text;
            if (_local.TryGetValue(name, out var function))
            {
                text = ToolText.From(await function.InvokeAsync(new AIFunctionArguments(arguments), ct));
            }
            else if (_tickets.Tools.Any(t => t.Name == name))
            {
                text = await _tickets.InvokeAsync(name, arguments, ct);
            }
            else
            {
                return new ToolResult(Error($"没有名为 {name} 的工具"), true, watch.ElapsedMilliseconds);
            }

            if (name != SaveReportName)
            {
                Sources.Record(name, arguments, text);
            }

            return new ToolResult(text, false, watch.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var why = ex is OperationCanceledException ? $"{(int)InProcTicketHost.DefaultTimeout.TotalSeconds} 秒内没有返回，已放弃" : ex.Message;
            return new ToolResult(Error($"工具 {name} 出错：{why}"), true, watch.ElapsedMilliseconds);
        }
    }

    private void Add(AIFunction function)
    {
        _local[function.Name] = function;
        _definitions.Add(function);
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message }, TokenCounter.Compact);
}
