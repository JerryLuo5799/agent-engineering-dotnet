using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace AgentEngineering.RunLog;

/// <summary>
/// 一次 Agent Run 的记录：每个事件带 Run ID、序号和时间，按行写入 runs/&lt;runId&gt;/events.jsonl。
/// 有了它，回答里的每个事实都能追溯到产生它的那一步。
/// </summary>
public sealed class RunRecorder
{
    public static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly List<RunEvent> _events = [];
    private readonly string _eventsPath;

    public string RunId { get; }

    public string Directory { get; }

    public IReadOnlyList<RunEvent> Events => _events;

    public RunRecorder(string runsRoot)
    {
        RunId = $"run_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}";
        Directory = Path.Combine(runsRoot, RunId);
        System.IO.Directory.CreateDirectory(Directory);
        _eventsPath = Path.Combine(Directory, "events.jsonl");
    }

    public RunEvent Record(string type, object? data = null)
    {
        var node = data is null ? null : JsonSerializer.SerializeToNode(data, Json);
        var evt = new RunEvent(RunId, _events.Count + 1, DateTimeOffset.Now, type, node);
        _events.Add(evt);
        File.AppendAllText(_eventsPath, JsonSerializer.Serialize(evt, Json) + Environment.NewLine);
        return evt;
    }

    /// <summary>把一份原始内容（如 HTTP 请求体）存成文件，返回相对 Run 目录的文件名。</summary>
    public string SaveFile(string name, string content)
    {
        File.WriteAllText(Path.Combine(Directory, name), content);
        return name;
    }
}

public sealed record RunEvent(string RunId, int Seq, DateTimeOffset At, string Type, JsonNode? Data);
