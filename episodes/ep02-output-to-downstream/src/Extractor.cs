using System.Diagnostics;
using System.Text.Json;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep02.OutputToDownstream;

/// <summary>一次抽取的结果：能不能变成 ActionItem 列表，不能的话原因是什么。</summary>
public sealed record Extraction(RunRecorder Run, string RawText, List<ActionItem>? Items, string? ParseError);

/// <summary>
/// 从会议纪要里抽待办，两种拿到结构化结果的做法：
///   prompt  在提示词里约定 JSON 格式，应用自己反序列化
///   schema  把 ActionItem 的 JSON Schema 随请求发给模型（response_format），由框架反序列化
/// 两种做法都只回答「格式对不对」，业务上对不对交给 BusinessValidator。
/// </summary>
public sealed class Extractor(ModelSettings settings, string runsRoot)
{
    private const string Role = "你是项目周报助手。从会议纪要里找出所有待办事项：谁、在什么日期之前、做什么。";

    // 做法一的格式约定全靠这段话。
    private const string FormatByPrompt = """
        只输出一个 JSON 数组，不要输出任何其他内容。每一项包含四个字段：
        title：要做的事，一句话；
        assignee：负责人姓名，照纪要原文填写；
        dueDate：截止日期，格式 yyyy-MM-dd；
        ticket：关联的工单编号，例如 APP-42，没有就填 null。
        """;

    public async Task<Extraction> ByPromptAsync(string minutes, bool verbose)
    {
        var (run, client) = Start("prompt", verbose);
        List<ChatMessage> messages = [new(ChatRole.System, $"{Role}\n{FormatByPrompt}"), new(ChatRole.User, $"会议纪要：\n\n{minutes}")];

        Log(run, verbose, run.Record("model.request", new { messages = messages.Count, responseFormat = "text" }), "请求模型：格式写在提示词里");
        var watch = Stopwatch.StartNew();
        var response = await client.GetResponseAsync(messages);
        LogResponse(run, verbose, response, watch.ElapsedMilliseconds);

        // 应用自己反序列化：模型多写一个字，这里就会失败。
        try
        {
            var items = JsonSerializer.Deserialize<List<ActionItem>>(response.Text, JsonSerializerOptions.Web);
            if (items is null)
            {
                return Parsed(run, verbose, response.Text, null, "回复是 null");
            }

            return Parsed(run, verbose, response.Text, items, null);
        }
        catch (JsonException ex)
        {
            return Parsed(run, verbose, response.Text, null, Describe(response.Text, ex));
        }
    }

    public async Task<Extraction> BySchemaAsync(string minutes, bool verbose)
    {
        var (run, client) = Start("schema", verbose);
        List<ChatMessage> messages = [new(ChatRole.System, Role), new(ChatRole.User, $"会议纪要：\n\n{minutes}")];

        Log(run, verbose, run.Record("model.request", new { messages = messages.Count, responseFormat = "json_schema: MeetingActions" }),
            "请求模型：附带 MeetingActions 的 JSON Schema");
        var watch = Stopwatch.StartNew();

        // 框架从 MeetingActions 生成 JSON Schema，放进请求的 response_format；拿到回复后再反序列化成 MeetingActions。
        var response = await client.GetResponseAsync<MeetingActions>(messages);
        LogResponse(run, verbose, response, watch.ElapsedMilliseconds);

        return response.TryGetResult(out var result) && result?.Items is not null
            ? Parsed(run, verbose, response.Text, result.Items, null)
            : Parsed(run, verbose, response.Text, null, "回复不符合 Schema，无法反序列化");
    }

    // ---------------------------------------------------------------- 公共部分
    private (RunRecorder Run, IChatClient Client) Start(string mode, bool verbose)
    {
        var run = new RunRecorder(runsRoot);
        var http = 0;
        var client = ChatClientFactory.Create(settings, exchange =>
        {
            http++;
            run.SaveFile($"http-{http:00}-request.json", Pretty(exchange.RequestBody));
            run.SaveFile($"http-{http:00}-response.json", Pretty(exchange.ResponseBody));
        });
        if (verbose)
        {
            Console.WriteLine($"Run {run.RunId} · {mode} · 模型 {settings.Model}");
        }

        Log(run, verbose, run.Record("run.start", new { mode, model = settings.Model, input = "2026-11-27 周会纪要" }), "输入：2026-11-27 周会纪要");
        return (run, client);
    }

    private static void LogResponse(RunRecorder run, bool verbose, ChatResponse response, long elapsedMs) =>
        Log(run, verbose, run.Record("model.response", new
        {
            finishReason = response.FinishReason?.Value,
            text = response.Text,
            inputTokens = response.Usage?.InputTokenCount,
            outputTokens = response.Usage?.OutputTokenCount,
            elapsedMs,
        }), $"模型回复：{response.Text.Length} 个字符，{elapsedMs} ms");

    private static Extraction Parsed(RunRecorder run, bool verbose, string raw, List<ActionItem>? items, string? error)
    {
        Log(run, verbose, run.Record("output.parse", new { ok = items is not null, count = items?.Count, error }),
            items is not null ? $"反序列化成功：{items.Count} 条 ActionItem" : $"反序列化失败：{error}");
        return new Extraction(run, raw, items, error);
    }

    // 把常见的失败说成人话：屏幕上一眼能看出模型多写了什么。
    private static string Describe(string text, JsonException ex)
    {
        var head = text.TrimStart();
        if (head.StartsWith("```", StringComparison.Ordinal))
        {
            return "回复包在 ``` 代码块里";
        }

        if (head.Length > 0 && head[0] is not '[' and not '{')
        {
            return $"JSON 前面多了文字「{Shorten(head, 12)}」";
        }

        return $"{ex.Message.Split('.')[0]}";
    }

    public static void Log(RunRecorder run, bool verbose, RunEvent evt, string text)
    {
        if (verbose)
        {
            Console.WriteLine($"  #{evt.Seq,-2} {evt.Type,-15}{text}");
        }
    }

    public static string Shorten(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }

    private static string Pretty(string json)
    {
        try
        {
            return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement, new JsonSerializerOptions(RunRecorder.Json) { WriteIndented = true });
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
