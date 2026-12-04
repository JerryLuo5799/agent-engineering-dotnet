using AgentEngineering.App.ActionItems;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Artifacts;
using AgentEngineering.App.Context;
using AgentEngineering.App.Memory;
using AgentEngineering.App.Sessions;
using AgentEngineering.App.Tickets;
using AgentEngineering.App.Tools;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App;

/// <summary>
/// 应用里所有部件的集合：工单库、会话库、记忆、产物、Skill、知识库，以及模型客户端和工具宿主怎么创建。
/// 一个进程一份。测试里用假的 IChatClient 和临时数据目录创建。
/// </summary>
public sealed class AppServices : IAsyncDisposable
{
    private readonly Func<AppRun, IChatClient> _clientFactory;
    private readonly SemaphoreSlim _hostLock = new(1, 1);
    private ITicketHost? _host;

    private AppServices(AppOptions options, Func<AppRun, IChatClient> clientFactory, KnowledgeBase? knowledge, string modelName)
    {
        Options = options;
        ModelName = modelName;
        _clientFactory = clientFactory;
        Knowledge = knowledge;
        Directory.CreateDirectory(options.DataDir);
        Tickets = new TicketStore(options.TicketDb);
        Queries = new TicketQueries(Tickets, options.Today);
        Sessions = new SessionStore(options.SessionDb);
        Memory = new MemoryStore(options.MemoryDir);
        Artifacts = new ArtifactStore(options.ArtifactsDir);
        ActionItemStore = new ActionItemStore(options.ActionItemDb);
        Skills = new SkillLibrary(SkillLibrary.DefaultDirectory, options.Today);
    }

    public AppOptions Options { get; }

    public string ModelName { get; }

    public TicketStore Tickets { get; }

    public TicketQueries Queries { get; }

    public SessionStore Sessions { get; }

    public MemoryStore Memory { get; }

    public ArtifactStore Artifacts { get; }

    public ActionItemStore ActionItemStore { get; }

    public SkillLibrary Skills { get; }

    /// <summary>没有 embedding 模型文件时为 null，search_docs 不注册。</summary>
    public KnowledgeBase? Knowledge { get; }

    public TokenCounter Counter { get; } = new();

    /// <summary>模型端点有限流，不并发请求模型：同一时间只跑一个 Run。</summary>
    public SemaphoreSlim RunGate { get; } = new(1, 1);

    /// <param name="clientFactory">创建一次 Run 用的模型客户端；默认读 model.settings.json 并把原始 HTTP 存进 Run 目录。</param>
    /// <param name="knowledge">null 表示自动加载（有模型文件就建）；测试里可以直接给一个，或把 loadKnowledge 设为 false 跳过。</param>
    public static async Task<AppServices> CreateAsync(AppOptions options, Func<AppRun, IChatClient>? clientFactory = null,
        KnowledgeBase? knowledge = null, bool loadKnowledge = true, Action<string>? log = null)
    {
        var modelName = "scripted";
        if (clientFactory is null)
        {
            var settings = ModelSettings.Load();
            modelName = settings.Model;
            clientFactory = run => ModelHttp.CreateClient(settings, run, log);
        }

        if (knowledge is null && loadKnowledge)
        {
            if (LocalEmbeddings.Exists())
            {
                var embeddings = new LocalEmbeddings(LocalEmbeddings.DefaultDirectory);
                knowledge = await KnowledgeBase.BuildAsync(embeddings, ("policy", PolicyDocument.Read()));
            }
            else
            {
                log?.Invoke(LocalEmbeddings.DownloadHint);
            }
        }

        return new AppServices(options, clientFactory, knowledge, modelName);
    }

    public IChatClient CreateClient(AppRun run) => _clientFactory(run);

    /// <summary>工单查询的宿主：按 --tools 决定进程内还是 MCP；MCP 的 Server 进程第一次用到时才启动，之后复用。</summary>
    public async Task<ITicketHost> GetTicketHostAsync(CancellationToken ct = default)
    {
        await _hostLock.WaitAsync(ct);
        try
        {
            return _host ??= Options.ToolsMode == AppOptions.Mcp
                ? await McpTicketHost.StartAsync(Options.TicketDb, Options.Today, ct: ct)
                : new InProcTicketHost(Queries);
        }
        finally
        {
            _hostLock.Release();
        }
    }

    /// <summary>测试里直接换一个工具宿主（比如带故障注入的 MCP Server）。</summary>
    public void UseTicketHost(ITicketHost host) => _host = host;

    /// <summary>重建样例工单库，清空 app 自己的数据（会话、记忆、产物、待办、Run 记录）。</summary>
    public static void Reset(AppOptions options)
    {
        if (Directory.Exists(options.DataDir))
        {
            Directory.Delete(options.DataDir, recursive: true);
        }

        Directory.CreateDirectory(options.DataDir);
        new TicketStore(options.TicketDb);   // 第一次使用时按样例数据建库
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }
}

/// <summary>第 12 期的规范文档（手写样例，作为嵌入资源）。</summary>
public static class PolicyDocument
{
    public const string FileName = "escalation-policy.md";

    public static string Read()
    {
        using var stream = typeof(PolicyDocument).Assembly.GetManifestResourceStream(FileName)
            ?? throw new FileNotFoundException($"找不到文档 {FileName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
