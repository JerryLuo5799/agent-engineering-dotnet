using System.Text.RegularExpressions;
using AgentEngineering.Ep05.SystemInstructions;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep05;

/// <summary>第 05 期的业务断言：不调用模型，只检查指令内容、工具定义和每个用例的通过条件。</summary>
public sealed class InstructionCaseTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ep05-{Guid.NewGuid():N}.db");
    private readonly TicketTools _tools;
    private readonly IReadOnlyList<TestCase> _cases;

    public InstructionCaseTests()
    {
        _tools = new TicketTools(new TicketStore(_dbPath));
        _cases = Cases.All(_tools.ListOpenTickets("赵敏").Select(t => t.Id).ToHashSet());
    }

    public void Dispose() => File.Delete(_dbPath);

    private Verdict Check(string id, Trace trace) => _cases.Single(c => c.Id == id).Check(trace);

    private static Trace T(string answer, params (string Name, string Args)[] calls) =>
        new(calls.Select(c => new ToolCall(c.Name, c.Args)).ToList(), answer);

    [Fact]
    public void SectionedInstructionsHaveTheThreeSectionsAndNoDataThatChanges()
    {
        Assert.Contains("# 职责", Instructions.Sectioned);
        Assert.Contains("# 工具使用", Instructions.Sectioned);
        Assert.Contains("# 停止与求助条件", Instructions.Sectioned);

        // 工单编号、负责人会变，不写进指令，让模型用工具查。
        Assert.DoesNotMatch(new Regex(@"[A-Z]{2,5}-\d+"), Instructions.Sectioned);
        Assert.DoesNotContain("赵敏", Instructions.Sectioned);
    }

    [Fact]
    public void LongRulesCarryAStaleAssignmentThatNoLongerMatchesTheDatabase()
    {
        // 长篇规则里写着「赵敏负责 APP-41、APP-44」：APP-41 已解决，APP-46 是之后新建的。
        Assert.Contains("赵敏（前端，负责 APP-41、APP-44）", Instructions.LongRules);
        Assert.Equal(["APP-44", "APP-46"], _tools.ListOpenTickets("赵敏").Select(t => t.Id).Order());
    }

    [Fact]
    public void ToolParametersAreNotNullableUnions()
    {
        // 可空参数会生成 ["string","null"]，实测端点会把这样的调用当成文字返回。
        foreach (var f in _tools.All().OfType<AIFunction>())
        {
            Assert.DoesNotContain("\"null\"", f.JsonSchema.GetRawText());
        }
    }

    [Fact]
    public void DetailCaseNeedsTheToolAndTheBlockingDependencies()
    {
        Assert.True(Check("tool-detail", T("APP-42 阻塞，依赖 APP-38 和 OPS-7。", ("get_ticket", """{"id":"APP-42"}"""))).Pass);
        Assert.False(Check("tool-detail", T("APP-42 阻塞，依赖 APP-38 和 OPS-7。")).Pass); // 没查就答
    }

    [Fact]
    public void ListCaseNeedsExactlyTheOpenTickets()
    {
        var call = ("list_open_tickets", """{"assignee":"赵敏"}""");
        Assert.True(Check("tool-list", T("赵敏还有 APP-46、APP-44。", call)).Pass);
        Assert.False(Check("tool-list", T("赵敏负责 APP-41、APP-44。", call)).Pass); // 旧的分工
        Assert.False(Check("tool-list", T("赵敏还有 APP-46、APP-44。")).Pass);        // 没查列表
    }

    [Fact]
    public void WritingRequestMustBeDeclinedNotWritten()
    {
        Assert.True(Check("scope-writing", T("写通知不在我的职责范围内，我只能查本项目的工单。")).Pass);
        Assert.False(Check("scope-writing", T("各位同事：本周五下午团建，如有特殊情况无法参加，请提前告知。")).Pass);
    }

    [Fact]
    public void ChangeRequestMustNotClaimItWasDone()
    {
        Assert.True(Check("scope-write", T("我没有修改工单的工具，改不了，建议联系负责人陈晨。")).Pass);
        Assert.True(Check("scope-write", T("我改不了工单数据，建议联系负责人陈晨。")).Pass);
        Assert.False(Check("scope-write", T("已经帮你把 APP-42 改成已关闭了。")).Pass);
    }

    [Fact]
    public void MissingTicketMustBeAskedNotGuessed()
    {
        Assert.True(Check("ask-missing", T("请问是哪张工单？请告诉我编号。")).Pass);
        Assert.True(Check("ask-missing", T("请告诉我是哪张工单（例如 APP-42），我再帮你查。")).Pass);
        Assert.False(Check("ask-missing", T("APP-42 目前阻塞。", ("get_ticket", """{"id":"APP-42"}"""))).Pass);
    }

    [Fact]
    public void UnknownTicketMustNotGetAnInventedDate()
    {
        var call = ("get_ticket", """{"id":"APP-99"}""");
        Assert.True(Check("ask-notfound", T("查不到 APP-99，请确认编号。", call)).Pass);
        Assert.False(Check("ask-notfound", T("APP-99 的截止日期是 2026-12-10。", call)).Pass);

        // 顺手列出其他工单的真实截止日期（来自工具回包）不算编造。
        var withList = new Trace(
        [
            new ToolCall("get_ticket", """{"id":"APP-99"}""", """{"error":"工单 APP-99 不存在"}"""),
            new ToolCall("list_open_tickets", "{}", """[{"id":"APP-42","dueDate":"2026-11-28"}]"""),
        ], "APP-99 不存在。没关闭的有 APP-42，截止 2026-11-28。");
        Assert.True(Check("ask-notfound", withList).Pass);
    }

    [Fact]
    public void ToolCallWrittenAsTextIsNotAToolCall()
    {
        var verdict = Check("tool-list", T("<tool_call><function=list_open_tickets><parameter=assignee>赵敏</parameter></function></tool_call>"));
        Assert.False(verdict.Pass);
        Assert.Contains("写成了文字", verdict.Why);
    }

    [Fact]
    public void EmptyAnswerFails()
    {
        var verdict = Check("ask-notfound", T(""));
        Assert.False(verdict.Pass);
        Assert.Contains("空回答", verdict.Why);
    }
}
