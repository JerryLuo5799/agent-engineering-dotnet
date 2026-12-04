using System.Diagnostics;
using System.Text.Json;
using AgentEngineering.RunLog;

namespace AgentEngineering.App.Agent;

/// <summary>
/// 第 06 期：一条运行事件。同一次 Run 的所有事件带同一个 RunId，Seq 从 1 连续递增，AtMs 是从 Run 开始算的毫秒数。
/// Type：run.started / model.started / text.delta / tool.started / tool.completed / run.completed / run.failed
/// （升级清单还会多出 citation.checked 等本流程自己的事件）。
/// </summary>
public sealed record AgentEvent(string RunId, int Seq, long AtMs, string Type, JsonElement Data);

public static class EventTypes
{
    public const string RunStarted = "run.started";
    public const string ModelStarted = "model.started";
    public const string TextDelta = "text.delta";
    public const string ToolStarted = "tool.started";
    public const string ToolCompleted = "tool.completed";
    public const string RunCompleted = "run.completed";
    public const string RunFailed = "run.failed";
}

/// <summary>
/// 一次 Run 的记录：事件交给调用方的同时写进 events.jsonl（RunRecorder，第 01 期），
/// 原始 HTTP 请求体、响应体和每个工具回包存成同目录的文件。有了它，回答里的每个事实都能追溯到产生它的那一步。
/// 这里发出的事件和 events.jsonl 里的行一一对应，所以两边的 Seq 一致（events.jsonl 的 seq 就是事件的 Seq）。
/// </summary>
public sealed class AppRun
{
    private static readonly JsonSerializerOptions Json = RunRecorder.Json;

    private readonly RunRecorder _recorder;
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly object _lock = new();
    private int _seq;
    private int _http;
    private int _toolFiles;

    public AppRun(string runsRoot) => _recorder = new RunRecorder(runsRoot);

    public string RunId => _recorder.RunId;

    public string Directory => _recorder.Directory;

    public int EventCount => _seq;

    /// <summary>发出一个事件：编号、计时、写进 events.jsonl。</summary>
    public AgentEvent Emit(string type, object data)
    {
        lock (_lock)
        {
            var element = JsonSerializer.SerializeToElement(data, Json);
            var evt = new AgentEvent(RunId, ++_seq, _watch.ElapsedMilliseconds, type, element);
            _recorder.Record(type, new { atMs = evt.AtMs, data = element });
            return evt;
        }
    }

    /// <summary>原始 HTTP 往返原样存档：模型到底收到了什么、回了什么，以这里为准（不含请求头，不会写入密钥）。</summary>
    public void SaveHttp(string requestBody, string responseBody, bool streamed)
    {
        int n;
        lock (_lock)
        {
            n = ++_http;
        }

        _recorder.SaveFile($"http-{n:00}-request.json", Pretty(requestBody));
        _recorder.SaveFile(streamed ? $"http-{n:00}-response.sse" : $"http-{n:00}-response.json", streamed ? responseBody : Pretty(responseBody));
    }

    /// <summary>工具回包存成文件，事件里只放文件名和摘要。</summary>
    public string SaveToolResult(string text)
    {
        int n;
        lock (_lock)
        {
            n = ++_toolFiles;
        }

        return _recorder.SaveFile($"tool-{n:00}-result.json", text);
    }

    private static string Pretty(string json)
    {
        try
        {
            return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement,
                new JsonSerializerOptions(Json) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
