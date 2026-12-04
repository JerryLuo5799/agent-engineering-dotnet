using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using AgentEngineering.App.Context;
using AgentEngineering.App.Tickets;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace AgentEngineering.App.Tools;

/// <summary>
/// 第 15 期：只读工单查询放在哪个进程里。两种方式拿到的都是一组 AIFunction 定义和一个「按名字调用，返回文本」的入口，
/// Agent 循环不关心工具在哪。单次调用超时 5 秒；超时、出错都变成给模型看的错误回包，Agent 进程不会因此退出。
/// </summary>
public interface ITicketHost : IAsyncDisposable
{
    string Mode { get; }

    /// <summary>交给模型的工具定义（名字、描述、参数 Schema）。</summary>
    IReadOnlyList<AIFunction> Tools { get; }

    /// <summary>调用一个工具，返回回包文本（JSON）。</summary>
    Task<string> InvokeAsync(string name, IDictionary<string, object?>? arguments, CancellationToken ct);
}

/// <summary>默认：进程内。AIFunctionFactory 直接包装 TicketQueries 的方法，名字、描述、参数说明用共用常量。</summary>
public sealed class InProcTicketHost(TicketQueries queries, TimeSpan? timeout = null) : ITicketHost
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public string Mode => AppOptions.InProc;

    public IReadOnlyList<AIFunction> Tools { get; } = Create(queries);

    public static List<AIFunction> Create(TicketQueries q) =>
    [
        AIFunctionFactory.Create(([Description(TicketQueries.IdDescription)] string id) => q.GetTicket(id),
            name: TicketQueries.GetName, description: TicketQueries.GetDescription),
        AIFunctionFactory.Create(
            ([Description(TicketQueries.PriorityDescription)] Priority priority, [Description(TicketQueries.WeekDescription)] Week week) =>
                q.FindOpenTickets(priority, week),
            name: TicketQueries.FindOpenName, description: TicketQueries.FindOpenDescription),
        AIFunctionFactory.Create(
            ([Description(TicketQueries.FromDescription)] string from, [Description(TicketQueries.ToDescription)] string to) =>
                q.ListTicketsUpdated(from, to),
            name: TicketQueries.ListUpdatedName, description: TicketQueries.ListUpdatedDescription),
        AIFunctionFactory.Create(() => q.ListOverdueTickets(),
            name: TicketQueries.OverdueName, description: TicketQueries.OverdueDescription),
    ];

    public async Task<string> InvokeAsync(string name, IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var function = Tools.FirstOrDefault(t => t.Name == name) ?? throw new KeyNotFoundException($"没有名为 {name} 的工具");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        // 进程内的方法是同步的，卡住时 CancellationToken 叫不停它，只能放到线程池上、等到超时就不再等它
        var result = await Task.Run(() => function.InvokeAsync(new AIFunctionArguments(arguments), cts.Token).AsTask(), cts.Token).WaitAsync(cts.Token);
        return ToolText.From(result);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// --tools mcp：只读工单查询由 app 自己的 TicketServer（独立进程，stdio）提供。
/// 握手后 ListTools，把 Server 报告的工具定义原样交给模型；回包只把文本交给模型（SDK 默认交出整个内容块，
/// 里面的 JSON 还是转义的字符串，第 15 期实测多约 15% 的输入 Token）。
/// 调用时 Server 进程已经退出的：Agent 还活着，重启 Server，同一个调用重试一次。
/// </summary>
public sealed class McpTicketHost : ITicketHost
{
    private readonly string _dbPath;
    private readonly DateOnly _today;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private McpClient _client = null!;
    private IList<McpClientTool> _tools = [];

    private McpTicketHost(string dbPath, DateOnly today, TimeSpan timeout)
    {
        _dbPath = dbPath;
        _today = today;
        _timeout = timeout;
    }

    public string Mode => AppOptions.Mcp;

    public IReadOnlyList<AIFunction> Tools => [.. _tools];

    /// <summary>Server 写到 stderr 的调用记录（pid=…）和工具异常的第一行。</summary>
    public ConcurrentQueue<string> ServerLog { get; } = new();

    /// <summary>Server 进程被重启过几次。</summary>
    public int Restarts { get; private set; }

    public static async Task<McpTicketHost> StartAsync(string dbPath, DateOnly today, string? fault = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var host = new McpTicketHost(dbPath, today, timeout ?? InProcTicketHost.DefaultTimeout);
        (host._client, host._tools) = await ConnectAsync(dbPath, today, fault, host.ServerLog, ct);
        return host;
    }

    private static async Task<(McpClient, IList<McpClientTool>)> ConnectAsync(string dbPath, DateOnly today, string? fault, ConcurrentQueue<string> log, CancellationToken ct)
    {
        var options = new StdioClientTransportOptions
        {
            Name = "ticket-server",
            Command = "dotnet",
            Arguments = [ServerDll(), "--relaxed-json", "--today", today.ToString("yyyy-MM-dd"), "--db", dbPath],
            EnvironmentVariables = new Dictionary<string, string?> { ["TICKET_FAULT"] = fault },
            // 只收调用记录（pid=…）和工具异常的第一行，略去堆栈
            StandardErrorLines = line =>
            {
                if (line.Contains("pid=") || line.Contains("threw an unhandled exception") || line.Contains("Exception:"))
                {
                    log.Enqueue(line.Trim());
                }
            },
        };
        var client = await McpClient.CreateAsync(new StdioClientTransport(options), cancellationToken: ct);
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        return (client, tools);
    }

    /// <summary>Server 的构建输出，和当前进程同一个配置（Debug / Release）。测试项目也从这里找。</summary>
    public static string ServerDll()
    {
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        return Path.Combine(RepoPaths.Root, "app", "src", "AgentEngineering.App.TicketServer", "bin", config, "net10.0",
            "AgentEngineering.App.TicketServer.dll");
    }

    public async Task<string> InvokeAsync(string name, IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            try
            {
                return await InvokeOnceAsync(name, arguments, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 超时：这个 Server 可能卡住了，换一个新的，这次调用不再重试，模型会看到「没返回」
                await RestartAsync(ct);
                throw new TimeoutException($"{_timeout.TotalSeconds:0} 秒内没有返回，已放弃（Server 已重启）");
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (await AliveAsync())
                {
                    throw;   // Server 还活着：是工具自己出的错，交给上层变成错误回包
                }

                // Server 进程已经退出：Agent 还活着。重启 Server，同一个调用再试一次（重启后不再注入故障）
                await RestartAsync(ct);
                return await InvokeOnceAsync(name, arguments, ct);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<string> InvokeOnceAsync(string name, IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var tool = _tools.FirstOrDefault(t => t.Name == name) ?? throw new KeyNotFoundException($"没有名为 {name} 的工具");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        var result = await tool.InvokeAsync(new AIFunctionArguments(arguments), cts.Token);
        return ToolText.From(result);
    }

    private async Task<bool> AliveAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _client.PingAsync(cancellationToken: cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RestartAsync(CancellationToken ct)
    {
        try
        {
            await _client.DisposeAsync();
        }
        catch
        {
            // 进程已经没了，释放时报错没关系
        }

        (_client, _tools) = await ConnectAsync(_dbPath, _today, null, ServerLog, ct);
        Restarts++;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _client.DisposeAsync();
        }
        catch
        {
            // 同上
        }
    }
}

/// <summary>把一个工具的返回值变成发给模型的文本：字符串原样；MCP 的内容块只取文本；其他按紧凑 JSON（中文不转义）。</summary>
public static class ToolText
{
    public static string From(object? result) => result switch
    {
        null => "null",
        string s => s,
        TextContent t => t.Text,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
        IEnumerable<AIContent> contents when contents.All(c => c is TextContent) => string.Join("\n", contents.OfType<TextContent>().Select(c => c.Text)),
        _ => JsonSerializer.Serialize(result, TokenCounter.Compact),
    };
}
