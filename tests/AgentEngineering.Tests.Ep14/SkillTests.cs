using AgentEngineering.Ep14.SkillsVsTools;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep14;

/// <summary>第 14 期的业务断言：不调用模型，只检查 Skill 的读取、两种给法、工具和检查器。</summary>
public class SkillTests
{
    private static readonly SkillLibrary Library = new(Path.Combine(AppContext.BaseDirectory, "Skills"));

    [Fact]
    public void SkillsLoadNameDescriptionInstructionsAndTemplate()
    {
        Assert.Equal(["incident-review", "release-notes", "weekly-report"], Library.All.Select(s => s.Name));
        var weekly = Library.All.Single(s => s.Name == "weekly-report");
        Assert.Contains("周报", weekly.Description);
        Assert.Contains("list_tickets_updated", weekly.Instructions);
        Assert.StartsWith("# APP/OPS 周报", weekly.Template);
        Assert.DoesNotContain("name:", weekly.Instructions);
    }

    [Fact]
    public void CatalogHasOnlyNamesAndDescriptions()
    {
        var catalog = Library.Catalog();
        Assert.Equal(3, catalog.Split('\n').Length);
        Assert.DoesNotContain("template.md", catalog);
        Assert.True(catalog.Length < Library.AllInline().Length / 5);
    }

    [Fact]
    public async Task LoadSkillReturnsInstructionsAndTemplateAndRecordsIt()
    {
        Library.Loaded.Clear();
        var tool = (AIFunction)Library.Tool();
        var result = (await tool.InvokeAsync(new AIFunctionArguments { ["name"] = "weekly-report" }))?.ToString() ?? "";
        Assert.Contains("### template.md", result);
        Assert.Contains("## 风险与阻塞", result);
        Assert.Equal(["weekly-report"], Library.Loaded);

        var missing = (await tool.InvokeAsync(new AIFunctionArguments { ["name"] = "nope" }))?.ToString() ?? "";
        Assert.Contains("没有名为 nope", missing);
    }

    [Fact]
    public void TicketsUpdatedLastWeekIncludeDoneAndBlocked()
    {
        var store = new TicketStore(Path.Combine(Path.GetTempPath(), $"ep14-{Guid.NewGuid():N}.db"));
        store.Reset();
        var tickets = new TicketTools(store).ListTicketsUpdated("2026-11-23", "2026-11-29");
        var ids = tickets.Select(t => t.Id).ToList();
        Assert.All(Grader.Done, id => Assert.Contains(id, ids));
        Assert.Equal("阻塞", tickets.Single(t => t.Id == "APP-42").Status);
    }

    private const string Good = """
        # APP/OPS 周报（2026-11-23 ~ 2026-11-29）
        ## 本周完成
        - APP-41 修复登录页（赵敏）
        - APP-45 报表导出（李娜）
        - OPS-10 主从切换演练（周强）
        ## 进行中
        - APP-46
        ## 风险与阻塞
        - APP-42 阻塞，依赖 APP-38、OPS-7
        ## 下周重点
        - APP-42
        """;

    [Fact]
    public void GraderAcceptsTemplateReport()
    {
        Assert.True(Grader.FollowsTemplate(Good));
        Assert.True(Grader.ContentRight(Good));
    }

    [Fact]
    public void SwappedHeadingFailsTemplateButContentStillRight()
    {
        var swapped = Good.Replace("## 风险与阻塞", "## 阻塞与风险");
        Assert.False(Grader.FollowsTemplate(swapped));
        Assert.True(Grader.ContentRight(swapped));
    }

    [Fact]
    public void ContentWrongWhenUnfinishedTicketListedAsDone()
    {
        var wrong = Good.Replace("- OPS-10 主从切换演练（周强）", "- OPS-10 主从切换演练（周强）\n- APP-38 驱动升级");
        Assert.False(Grader.ContentRight(wrong));
    }

    [Fact]
    public void BoldHeadingsCountForContentButNotTemplate()
    {
        var bold = "**本周完成**\n- APP-41\n- APP-45\n- OPS-10\n**风险**\n- APP-42";
        Assert.False(Grader.FollowsTemplate(bold));
        Assert.True(Grader.ContentRight(bold));
    }
}
