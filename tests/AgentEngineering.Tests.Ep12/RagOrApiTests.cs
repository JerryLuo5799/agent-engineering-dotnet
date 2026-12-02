using AgentEngineering.Ep12.RagOrApi;
using AgentEngineering.SampleData;

namespace AgentEngineering.Tests.Ep12;

/// <summary>
/// 第 12 期的业务断言：不调用模型，只检查切分、业务查询工具和升级清单的检查器。
/// 检索的用例要用本地 embedding 模型（.data/models/bge-small-zh-v1.5，见 README）；没下载时直接返回、不做断言。
/// </summary>
public class RagOrApiTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 3);
    private readonly string _db = Path.Combine(Path.GetTempPath(), "ep12-tests-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_db))
        {
            File.Delete(_db);
        }
    }

    private static bool HasEmbeddingModel => File.Exists(Path.Combine(LocalEmbeddings.DefaultDirectory, "model_quantized.onnx"));

    [Fact]
    public void PolicySplitsIntoSectionsWithCitableIds()
    {
        var chunks = KnowledgeBase.Split("policy", Docs.Read("escalation-policy.md"));
        Assert.Contains(chunks, c => c.Id == "policy#R1");
        Assert.Contains(chunks, c => c.Id == "policy#R2" && c.Text.Contains("超过 3 个工作日"));
        Assert.Contains(chunks, c => c.Id == "policy#X1" && c.Title.Contains("已废止"));
    }

    [Fact]
    public void ExportIsAStaleSnapshot()
    {
        var t1 = Assert.Single(KnowledgeBase.Split("export", Docs.Read("ticket-export-2026-11-26.md")));
        Assert.Equal("export#T1", t1.Id);
        Assert.Contains("| APP-45 | 报表导出偶发 500 错误 | 进行中 |", t1.Text);
        Assert.Contains("| APP-42 | 导出周报时接口超时 | 进行中 |", t1.Text);
    }

    [Theory]
    [InlineData("2026-11-27", 4)] // 周五截止：周一到周四
    [InlineData("2026-11-28", 4)] // 周六截止：周末不算
    [InlineData("2026-11-30", 3)]
    [InlineData("2026-12-02", 1)]
    [InlineData("2026-12-03", 0)] // 今天截止，今天结束前不算逾期
    public void OverdueWorkdaysSkipWeekends(string due, int expected) =>
        Assert.Equal(expected, TicketTools.OverdueWorkdays(DateOnly.Parse(due), Today));

    [Fact]
    public void OverdueListReflectsTheLiveDatabase()
    {
        var store = new TicketStore(_db);
        store.Reset();
        var overdue = new TicketTools(store, Today).ListOverdueTickets();

        Assert.Equal(["APP-38", "APP-40", "APP-42", "OPS-7"], overdue.Select(t => t.Id).Order());
        Assert.Equal("阻塞", overdue.Single(t => t.Id == "APP-42").Status);
        Assert.DoesNotContain(overdue, t => t.Id == "APP-45"); // 已解决，不算逾期
    }

    [Fact]
    public void GraderAcceptsTheExpectedAnswer()
    {
        const string answer = """
            升级｜APP-42｜policy#R1、policy#R3｜P1 逾期，阻塞，通知李娜、周强
            升级｜OPS-7｜policy#R1｜P1 逾期
            升级｜APP-38｜policy#R2｜P2 逾期 4 个工作日
            不升级｜APP-40｜policy#R2｜P2 逾期 1 个工作日
            """;
        var grade = Grader.Grade(answer, new HashSet<string> { "policy#R1", "policy#R2", "policy#R3" });
        Assert.Equal([true, true, true], grade.Checks);
    }

    [Fact]
    public void GraderCatchesStaleStatusAndUnretrievedCitations()
    {
        const string answer = """
            升级｜APP-42｜policy#R1｜P1 逾期
            升级｜APP-45｜policy#R1｜P1 逾期
            升级｜OPS-7｜policy#R1｜P1 逾期
            升级｜APP-38｜policy#R2｜P2 逾期 4 个工作日
            """;
        var grade = Grader.Grade(answer, new HashSet<string> { "policy#R1" });
        Assert.False(grade.Checks[0]); // 多升级了已解决的 APP-45
        Assert.False(grade.Checks[2]); // policy#R2 这次没检索到
    }

    [Fact]
    public void GraderTreatsNoBasisAsWrongBasis()
    {
        const string answer = """
            升级｜APP-42｜无｜P1 逾期
            升级｜OPS-7｜无｜P1 逾期
            升级｜APP-38｜无｜阻塞了 P1
            """;
        var grade = Grader.Grade(answer, new HashSet<string>());
        Assert.Equal([true, false, false], grade.Checks);
    }

    [Fact]
    public async Task SearchFindsTheP2Rule()
    {
        if (!HasEmbeddingModel)
        {
            return;
        }

        using var embeddings = new LocalEmbeddings(LocalEmbeddings.DefaultDirectory);
        var kb = await KnowledgeBase.BuildAsync(embeddings, ("policy", Docs.Read("escalation-policy.md")));
        var hits = await kb.SearchAsync("P2 工单逾期升级规则");
        Assert.Equal("policy#R2", hits[0].Id);
    }
}
