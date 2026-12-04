using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AgentEngineering.App.Agent;
using AgentEngineering.SampleData;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.ActionItems;

/// <summary>从会议纪要里抽出的一条待办。下游（待办表、提醒邮件）只认这个类型。</summary>
public sealed record ActionItem(
    [property: Description("要做的事，一句话")] string Title,
    [property: Description("负责人姓名，照纪要原文填写")] string Assignee,
    [property: Description("截止日期")] DateOnly DueDate,
    [property: Description("关联的工单编号，例如 APP-42；没有就填 null")] string? Ticket);

/// <summary>一次抽取的结果。Schema 约束要求顶层是对象，所以把列表包一层。</summary>
public sealed record MeetingActions(List<ActionItem> Items);

public sealed record Verdict(ActionItem Item, IReadOnlyList<string> Problems)
{
    public bool Accepted => Problems.Count == 0;
}

/// <summary>
/// 第 02 期：应用层业务校验。Schema 只管「长得对不对」，这里管「在业务上成不成立」：
/// 负责人在不在成员名单里（语音转写把「陈晨」写成「陈辰」，格式完全合法，但项目里没有这个人）、
/// 截止日期不能早于开会日期、关联的工单要存在。
/// 规则只依赖应用自己的数据（成员名单、工单库），和用哪个模型、哪个框架无关。
/// </summary>
public sealed class BusinessValidator(IReadOnlyDictionary<string, Member> members, Func<string, bool> ticketExists, DateOnly meetingDate)
{
    public static BusinessValidator For(TicketStore store, DateOnly meetingDate) =>
        new(store.Members(), id => store.Find(id) is not null, meetingDate);

    public Verdict Check(ActionItem item)
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(item.Title))
        {
            problems.Add("待办内容为空");
        }

        if (!members.ContainsKey(item.Assignee ?? ""))
        {
            var similar = members.Keys.FirstOrDefault(name => DiffersByOneChar(name, item.Assignee ?? ""));
            problems.Add(similar is null
                ? $"负责人「{item.Assignee}」不在项目成员名单中"
                : $"负责人「{item.Assignee}」不在项目成员名单中，是不是「{similar}」？");
        }

        if (item.DueDate < meetingDate)
        {
            problems.Add($"截止日期 {item.DueDate:yyyy-MM-dd} 早于开会日期 {meetingDate:yyyy-MM-dd}");
        }

        if (item.Ticket is { Length: > 0 } ticket && !ticketExists(ticket))
        {
            problems.Add($"关联工单 {ticket} 不存在");
        }

        return new Verdict(item, problems);
    }

    // 语音转写最常见的错：同音字。长度相同、只差一个字，就提示一下最可能的人。
    private static bool DiffersByOneChar(string a, string b) =>
        a.Length == b.Length && a.Zip(b).Count(p => p.First != p.Second) == 1;
}

/// <summary>下游：待办表。表不存在时自动创建；同一份纪要重新提取时，先清掉它上一次入库的待办。</summary>
public sealed class ActionItemStore(string databasePath)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();

    public int ReplaceFor(string source, IEnumerable<ActionItem> items, string runId)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM action_items WHERE source = $source";
            delete.Parameters.AddWithValue("$source", source);
            delete.ExecuteNonQuery();
        }

        var count = 0;
        foreach (var item in items)
        {
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO action_items (title, assignee, due_date, ticket, source, run_id)
                VALUES ($title, $assignee, $due, $ticket, $source, $run)
                """;
            command.Parameters.AddWithValue("$title", item.Title);
            command.Parameters.AddWithValue("$assignee", item.Assignee);
            command.Parameters.AddWithValue("$due", item.DueDate.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("$ticket", (object?)item.Ticket ?? DBNull.Value);
            command.Parameters.AddWithValue("$source", source);
            command.Parameters.AddWithValue("$run", runId);
            count += command.ExecuteNonQuery();
        }

        tx.Commit();
        return count;
    }

    public List<(string Title, string Assignee, string DueDate, string? Ticket, string Source, string RunId)> All()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT title, assignee, due_date, ticket, source, run_id FROM action_items ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string, string?, string, string)>();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        }

        return rows;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS action_items (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                title     TEXT NOT NULL,
                assignee  TEXT NOT NULL,
                due_date  TEXT NOT NULL,
                ticket    TEXT,
                source    TEXT NOT NULL,
                run_id    TEXT NOT NULL
            )
            """;
        command.ExecuteNonQuery();
        return connection;
    }
}

public sealed record ActionItemsResult(string RunId, string Source, List<ActionItem> Accepted, List<Verdict> Rejected, int Stored);

/// <summary>
/// 第 02 期（validate）：纪要 → 待办。Schema 约束（GetResponseAsync&lt;T&gt; 把 MeetingActions 的 JSON Schema 随请求发出）
/// 只管格式；业务校验通过的才入库，被拦下的带着原因交出来。第 02 期实测：只有 Schema 时，「陈辰」这种格式合法、
/// 内容不成立的负责人会原样进入待办表。
/// </summary>
public sealed class ActionItemService(AppServices app)
{
    private const string Role = "你是项目周报助手。从会议纪要里找出所有待办事项：谁、在什么日期之前、做什么。";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary>样例纪要的开会日期（2026-11-27 周会）。</summary>
    public static readonly DateOnly MeetingDate = new(2026, 11, 27);

    public async IAsyncEnumerable<AgentEvent> RunAsync(Action<ActionItemsResult>? onResult = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await app.RunGate.WaitAsync(ct);
        try
        {
            var run = new AppRun(app.Options.RunsDir);
            var source = SampleDocs.WeeklyMinutes;
            var minutes = SampleDocs.Read(source);
            yield return run.Emit(EventTypes.RunStarted, new { question = "从 2026-11-27 周会纪要提取待办", source, model = app.ModelName });

            yield return run.Emit(EventTypes.ModelStarted, new { round = 1, purpose = "结构化输出：MeetingActions" });
            ActionItemsResult? result = null;
            string? error = null;
            long tokens = 0;
            try
            {
                var client = app.CreateClient(run);
                var response = await client.GetResponseAsync<MeetingActions>(
                    [new(ChatRole.System, Role), new(ChatRole.User, $"会议纪要：\n\n{minutes}")], Json, cancellationToken: ct);
                tokens = (response.Usage?.InputTokenCount ?? 0) + (response.Usage?.OutputTokenCount ?? 0);
                var validator = BusinessValidator.For(app.Tickets, MeetingDate);
                var verdicts = (response.Result?.Items ?? []).Select(validator.Check).ToList();
                var accepted = verdicts.Where(v => v.Accepted).Select(v => v.Item).ToList();
                var stored = app.ActionItemStore.ReplaceFor(source, accepted, run.RunId);
                result = new ActionItemsResult(run.RunId, source, accepted, [.. verdicts.Where(v => !v.Accepted)], stored);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message.ReplaceLineEndings(" ");
            }

            if (result is null)
            {
                yield return run.Emit(EventTypes.RunFailed, new { error });
                yield break;
            }

            onResult?.Invoke(result);
            yield return run.Emit(EventTypes.RunCompleted, new
            {
                answer = $"提取 {result.Accepted.Count + result.Rejected.Count} 条，入库 {result.Stored} 条，拦下 {result.Rejected.Count} 条",
                modelCalls = 1,
                toolCalls = 0,
                stopReason = "FinalAnswer",
                stopReasonText = "模型给出结构化回答，应用做了业务校验",
                tokens,
                result.Accepted,
                rejected = result.Rejected.Select(r => new { r.Item, r.Problems }),
            });
        }
        finally
        {
            app.RunGate.Release();
        }
    }
}
