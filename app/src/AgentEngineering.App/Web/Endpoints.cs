using System.Net.ServerSentEvents;
using System.Text.Json;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Artifacts;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Web;

public sealed record TurnRequest(string Text);

public sealed record ForgetRequest(string Request);

/// <summary>
/// 第 06 期：Web API。对话的运行事件用 SSE 推给页面（POST，因为要带问题；页面用 fetch 读流）。
/// 事件的 event 字段是类型（run.started / model.started / tool.started / …），id 是序号，data 是整个 AgentEvent。
/// </summary>
public static class Endpoints
{
    public static void MapAppApi(this WebApplication web, AppServices app, ChatService chat)
    {
        // 一轮对话（SSE）。会话 ID 由客户端带。
        web.MapPost("/api/sessions/{id}/turns", (string id, TurnRequest request, CancellationToken ct) =>
            TypedResults.ServerSentEvents(AsSse(chat.TurnAsync(id, request.Text, ct))));

        web.MapPost("/api/sessions/{id}/report", (string id, CancellationToken ct) =>
            TypedResults.ServerSentEvents(AsSse(chat.ReportAsync(id, ct))));

        // 会话历史：按整轮读回完整消息
        web.MapGet("/api/sessions/{id}", (string id) =>
        {
            var entries = app.Sessions.Entries(id);
            var turns = entries.GroupBy(e => e.Turn).Select(g => new
            {
                turn = g.Key,
                project = g.First().Project,
                kind = g.First().Kind,
                messages = g.Select(e => new { role = e.Message.Role.Value, text = e.Message.Text, parts = e.Message.Contents.Select(Describe) }),
            });
            return Results.Json(new { sessionId = id, turns, compression = app.Sessions.GetCompression(id) });
        });

        // 会话结束：从这次会话提取记忆（第 11 期）
        web.MapPost("/api/sessions/{id}/memory/extract", async (string id, CancellationToken ct) => Results.Json(await chat.EndSessionAsync(id, ct)));

        // 产物（第 16 期）
        web.MapGet("/api/artifacts", () => Results.Json(app.Artifacts.All().Select(Summary)));

        web.MapGet("/api/artifacts/{id}", (string id) =>
        {
            var a = app.Artifacts.Find(id);
            if (a is null)
            {
                return Results.NotFound(new { error = $"没有产物 {id}" });
            }

            try
            {
                return Results.Json(new { artifact = Summary(a), content = app.Artifacts.Read(a) });   // 读取先核对哈希
            }
            catch (ArtifactIntegrityException ex)
            {
                return Results.Json(new { artifact = Summary(a), error = ex.Message, refused = true }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        web.MapGet("/api/artifacts/{id}/download", (string id) =>
        {
            var a = app.Artifacts.Find(id);
            if (a is null)
            {
                return Results.NotFound(new { error = $"没有产物 {id}" });
            }

            try
            {
                return Results.File(app.Artifacts.ReadVerified(a), $"{a.MediaType}; charset=utf-8", a.Name);
            }
            catch (ArtifactIntegrityException ex)
            {
                return Results.Json(new { error = ex.Message, refused = true }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        // 记忆（第 11 期）
        web.MapGet("/api/memory", () => Results.Json(app.Memory.List(app.Options.UserId)));
        web.MapDelete("/api/memory/{itemId}", (string itemId) =>
            app.Memory.Remove(app.Options.UserId, itemId) ? Results.Json(new { removed = itemId }) : Results.NotFound(new { error = $"没有记忆 {itemId}" }));
        web.MapPost("/api/memory/forget", async (ForgetRequest request, CancellationToken ct) => Results.Json(await chat.ForgetAsync(request.Request, ct)));

        // 升级清单（第 12、13 期）和待办提取（第 02 期）：跑完返回事件和结果
        web.MapPost("/api/escalations", async (CancellationToken ct) =>
        {
            var events = new List<AgentEvent>();
            Escalation.EscalationResult? result = null;
            await foreach (var evt in new Escalation.EscalationService(app).RunAsync(r => result = r, ct))
            {
                events.Add(evt);
            }

            return Results.Json(new { result, events });
        });

        web.MapPost("/api/action-items", async (CancellationToken ct) =>
        {
            var events = new List<AgentEvent>();
            ActionItems.ActionItemsResult? result = null;
            await foreach (var evt in new ActionItems.ActionItemService(app).RunAsync(r => result = r, ct))
            {
                events.Add(evt);
            }

            return Results.Json(new
            {
                result = result is null ? null : new { result.RunId, result.Source, result.Stored, accepted = result.Accepted, rejected = result.Rejected.Select(r => new { r.Item, r.Problems }) },
                events,
            });
        });

        web.MapGet("/api/info", () => Results.Json(new { today = app.Options.Today.ToString("yyyy-MM-dd"), tools = app.Options.ToolsMode, model = app.ModelName, docs = app.Knowledge is not null }));
    }

    private static object Summary(Artifact a) => new { a.Id, a.RunId, a.Name, a.MediaType, a.Size, a.Sha256, createdAt = a.CreatedAt, a.Sources, download = $"/api/artifacts/{a.Id}/download" };

    private static string Describe(AIContent c) => c switch
    {
        TextContent t => t.Text,
        FunctionCallContent f => $"调用 {f.Name} {JsonSerializer.Serialize(f.Arguments)}",
        FunctionResultContent r => $"结果 {r.Result}",
        _ => c.GetType().Name,
    };

    private static async IAsyncEnumerable<SseItem<AgentEvent>> AsSse(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var evt in events)
        {
            yield return new SseItem<AgentEvent>(evt, evt.Type) { EventId = evt.Seq.ToString() };
        }
    }
}
