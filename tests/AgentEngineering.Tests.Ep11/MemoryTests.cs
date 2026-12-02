using AgentEngineering.Ep11.CrossSessionMemory;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep11;

/// <summary>
/// 第 11 期的业务断言：不调用模型，只检查记忆怎么存、怎么删、怎么检查周报。
/// 语义检索的用例要用本地 embedding 模型（.data/models/bge-small-zh-v1.5，见 README）；没下载时这几个用例直接返回、不做断言。
/// </summary>
public class MemoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ep11-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static bool HasEmbeddingModel => File.Exists(Path.Combine(LocalEmbeddings.DefaultDirectory, "model_quantized.onnx"));

    private static List<ChatMessage> UserMessages(Script.PastSession s) => s.UserMessages.Select(t => new ChatMessage(ChatRole.User, t)).ToList();

    [Fact]
    public async Task ManualSavesOnlyWhatTheUserAskedToRemember()
    {
        var manual = MemoryStrategy.Create("manual", _dir, null!);
        foreach (var s in Script.PastSessions)
        {
            foreach (var text in s.UserMessages)
            {
                await manual.OnUserMessageAsync(s.Date, text);
            }
        }

        var items = manual.Load();
        Assert.Single(items);
        Assert.Equal("以后我的周报只分三段：完成、进行中、风险。", items[0].Content);
    }

    [Fact]
    public async Task MemoryLivesInAFileSoANewSessionSeesIt()
    {
        await MemoryStrategy.Create("manual", _dir, null!).OnUserMessageAsync("2026-11-26", "记住：周报只分三段。");
        var later = MemoryStrategy.Create("manual", _dir, null!);   // 新的对象 = 新会话，只认文件
        var hits = await later.RecallAsync(Script.ReportRequest);
        Assert.Equal("周报只分三段。", Assert.Single(hits).Item.Content);
    }

    private sealed class FixedClient(string reply) : IChatClient
    {
        public List<List<ChatMessage>> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task AutoSendsTheForgetRequestToTheExtractorAndKeepsWhatItReturns()
    {
        var auto = MemoryStrategy.Create("auto", _dir, null!);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(auto.FilePath, """
            [{"id":"a1","category":"工作信息","content":"用户是报表组的","source":"2026-11-26"},
             {"id":"a2","category":"工作信息","content":"周报只分三段","source":"2026-11-26"},
             {"id":"a3","category":"周报格式","content":"每条不超过 20 字","source":"2026-11-26"}]
            """);
        var client = new FixedClient("""{"memories":[{"category":"工作信息","content":"用户是报表组的"}]}""");
        var removed = await auto.ForgetAsync(Script.ForgetRequest, client);
        Assert.Contains(Script.ForgetRequest, client.Calls.Single().Last().Text);   // 删除请求交给了提取那一步
        Assert.Equal(2, removed.Count);                                            // 分类标错的那条也删了
        Assert.Equal("用户是报表组的", Assert.Single(auto.Load()).Content);
    }

    [Fact]
    public async Task RetrievalMissesTheSentenceThatDependsOnContext()
    {
        if (!HasEmbeddingModel)
        {
            return;
        }

        using var embeddings = new LocalEmbeddings(LocalEmbeddings.DefaultDirectory);
        var retrieval = (RetrievalMemory)MemoryStrategy.Create("retrieval", _dir, embeddings);
        foreach (var s in Script.PastSessions)
        {
            await retrieval.AfterSessionAsync(s.Date, UserMessages(s), null!);
        }

        var hits = (await retrieval.RecallAsync(Script.ReportRequest)).Select(h => h.Item.Content).ToList();
        Assert.Contains("记住：以后我的周报只分三段：完成、进行中、风险。", hits);
        Assert.Contains(hits, h => h.Contains("负责人"));
        Assert.DoesNotContain("每条尽量短一点，别超过 20 个字。", hits);   // 单独看不出说的是周报

        var removed = (await retrieval.ForgetAsync(Script.ForgetRequest, null!)).Select(r => r.Content).ToList();
        Assert.Equal(2, removed.Count);
        Assert.Contains(retrieval.Load(), i => i.Content == "每条尽量短一点，别超过 20 个字。");   // 删除也没删到它
    }

    [Theory]
    [InlineData("""
        **完成**
        - APP-38 驱动升级上线，导出提速至22秒
        **进行中**
        - APP-42 导出超时处理中，依赖扩容
        **风险**
        - OPS-7 推迟至12月5日，APP-42顺延（周强）
        - 压测报告尚未开始，时间紧张（陈晨）
        """, true, true, true)]
    [InlineData("""
        ## 一、本周完成事项
        1. APP-40 导出按钮文案修正已发布（陈晨）
        ## 二、进行中事项
        1. APP-45 周报模板改版（陈晨）
        ## 三、计划与风险
        - OPS-7 扩容推迟
        ## 四、下周计划
        - 跟进 OPS-7
        """, false, true, false)]
    [InlineData("""
        ## 完成
        - APP-38 数据库驱动升级已上线，导出耗时从 30 秒降至 22 秒（李娜）
        ## 进行中
        - APP-45 改版（陈晨）
        ## 风险
        - OPS-7 扩容推迟至 12 月 5 日，连带 APP-42 解除阻塞顺延，存在进一步延期风险（周强）
        """, true, false, true)]
    public void GradeChecksEachPreference(string report, bool three, bool short20, bool riskOwner)
    {
        Assert.Equal([three, short20, riskOwner], ReportGrader.Grade(report));
    }

    [Fact]
    public void WordsCountsChineseCharactersAndEnglishOrNumberRuns()
    {
        Assert.Equal(15, ReportGrader.Words("APP-38 驱动升级上线，导出 30 秒降至 22 秒"));
    }
}
