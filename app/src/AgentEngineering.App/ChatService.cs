using System.Runtime.CompilerServices;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Context;
using AgentEngineering.App.Memory;
using AgentEngineering.App.Sessions;
using AgentEngineering.App.Tools;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App;

/// <summary>
/// 一轮对话怎么组装起来（按先后顺序）：
///   第 07 期  从会话库读出这个会话的全部历史（会话 ID 由客户端带），这一轮跑完整轮存回去
///   第 08 期  按任务装配：设定轮 + 当前项目的整轮 + 一条会话状态
///   第 10 期  装配后的历史超过阈值：较早的整轮压缩成事实（最近 6 轮原样保留），压缩结果存回会话库
///   第 09 期  分区预算：固定部分先算，工具结果按上限裁剪，剩下的给历史（整轮、从新到旧），预算表记进每次请求的事件
///   第 05 期  分区指令 + Skill 名录（第 14 期）+ 用户记忆（第 11 期）
///   第 01、04、06 期  手写循环、停止条件、流式的类型化事件
/// </summary>
public sealed class ChatService(AppServices app)
{
    public const string ReportRequest = "帮我写这周 APP 和 OPS 项目的周报，保存成文件。";

    public LoopSettings Limits { get; init; } = new();

    public BudgetOptions Budget { get; init; } = new();

    public int CompressionTrigger { get; init; } = FactsCompressor.Trigger;

    public async IAsyncEnumerable<AgentEvent> TurnAsync(string sessionId, string text, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await app.RunGate.WaitAsync(ct);   // 模型端点有限流：同一时间只跑一个 Run
        try
        {
            var run = new AppRun(app.Options.RunsDir);
            LoopInput? input = null;
            AgentLoop? loop = null;
            string? failure = null;
            try
            {
                var client = app.CreateClient(run);
                var host = await app.GetTicketHostAsync(ct);
                var toolbox = new ToolBox(host, app.Knowledge, app.Skills, app.Artifacts, run.RunId);

                // 第 08 期：按任务装配
                var history = app.Sessions.Entries(sessionId);
                var assembly = ContextAssembler.Assemble(history, text);

                // 第 10 期：超过阈值就压缩较早的整轮；压缩失败不影响这一轮（照常用没压缩的历史）
                Compressed compressed;
                string? compressionError = null;
                var state = app.Sessions.GetCompression(sessionId);
                try
                {
                    compressed = await FactsCompressor.ApplyAsync(assembly.Entries, state, app.Counter, client,
                        s => app.Sessions.SaveCompression(sessionId, s), CompressionTrigger, ct: ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    compressionError = ex.Message.ReplaceLineEndings(" ");
                    compressed = await FactsCompressor.ApplyAsync(assembly.Entries, state, app.Counter, null, _ => { }, ct: ct);
                }

                List<ChatMessage> fixedMessages = [assembly.State, .. compressed.FactsMessage is null ? Array.Empty<ChatMessage>() : new[] { compressed.FactsMessage }];
                var historyMessages = compressed.Recent.Select(e => new HistoryMessage(e.Turn, e.Message)).ToList();

                // 第 05、14、11 期：分区指令 + Skill 名录 + 用户记忆
                var memories = app.Memory.List(app.Options.UserId);
                var names = toolbox.Definitions.Select(t => t.Name).ToHashSet();
                var instructions = Instructions.Build(app.Options.Today, names, names.Contains(SkillLibrary.LoadName) ? app.Skills.Catalog() : null, memories);

                var context = new
                {
                    sessionId,
                    project = assembly.CurrentProject,
                    historyMessages = history.Count,
                    assembledMessages = assembly.Entries.Count,
                    assembledTurns = assembly.Entries.Select(e => e.Turn).Distinct().Count(),
                    compression = compressed.Event is null ? null : new { turns = compressed.Event.Turns, before = compressed.Event.Before, after = compressed.Event.After },
                    factsApplied = compressed.FactsMessage is not null,
                    compressionError,
                    memories = memories.Count,
                    manifest = assembly.Manifest.Select(m => new { m.Turn, m.Role, m.Project, m.Kind, m.Included, m.Reason, m.Preview }),
                };
                input = new LoopInput(instructions, fixedMessages, historyMessages, text, context);
                loop = new AgentLoop(client, toolbox, new TokenBudget(app.Counter, Budget), new StopPolicy(Limits.MaxModelCalls, Limits.MaxTokens),
                    run, app.ModelName, host.Mode)
                {
                    // 存好了才告诉调用方「完成」：紧接着的下一轮能读到这一轮
                    BeforeCompleted = result =>
                    {
                        app.Sessions.AppendTurn(sessionId, text, result.NewMessages);
                        return Task.CompletedTask;
                    },
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure = ex.Message.ReplaceLineEndings(" ");
            }

            if (loop is null || input is null)
            {
                yield return run.Emit(EventTypes.RunFailed, new { error = failure ?? "准备上下文失败" });
                yield break;
            }

            await foreach (var evt in loop.RunAsync(input, ct))
            {
                yield return evt;
            }
        }
        finally
        {
            app.RunGate.Release();
        }
    }

    /// <summary>周报：就是会话里的一轮，用户说「写周报并保存」，模型自己 load_skill、查询、save_report。</summary>
    public IAsyncEnumerable<AgentEvent> ReportAsync(string sessionId, CancellationToken ct = default) => TurnAsync(sessionId, ReportRequest, ct);

    /// <summary>第 11 期：会话结束（或用户要求时），从这次会话提取记忆。</summary>
    public async Task<MergeResult> EndSessionAsync(string sessionId, CancellationToken ct = default)
    {
        await app.RunGate.WaitAsync(ct);
        try
        {
            var run = new AppRun(app.Options.RunsDir);
            run.Emit(EventTypes.RunStarted, new { question = $"从会话 {sessionId} 提取记忆", model = app.ModelName });
            var transcript = app.Sessions.Entries(sessionId).Select(e => e.Message).ToList();
            var result = await new MemoryExtractor(app.CreateClient(run), app.Memory)
                .ExtractAsync(app.Options.UserId, transcript, app.Options.Today.ToString("yyyy-MM-dd"), ct);
            run.Emit(EventTypes.RunCompleted, new { added = result.Added, removed = result.Removed, ignored = result.Ignored });
            return result;
        }
        finally
        {
            app.RunGate.Release();
        }
    }

    /// <summary>删除请求（「周报格式的偏好都删掉」）和提取走同一条路：模型只说删哪几条，应用合并。</summary>
    public async Task<MergeResult> ForgetAsync(string request, CancellationToken ct = default)
    {
        await app.RunGate.WaitAsync(ct);
        try
        {
            var run = new AppRun(app.Options.RunsDir);
            run.Emit(EventTypes.RunStarted, new { question = $"删除记忆：{request}", model = app.ModelName });
            var result = await new MemoryExtractor(app.CreateClient(run), app.Memory)
                .ForgetAsync(app.Options.UserId, request, app.Options.Today.ToString("yyyy-MM-dd"), ct);
            run.Emit(EventTypes.RunCompleted, new { added = result.Added, removed = result.Removed, ignored = result.Ignored });
            return result;
        }
        finally
        {
            app.RunGate.Release();
        }
    }
}
