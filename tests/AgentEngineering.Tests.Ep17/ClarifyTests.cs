using AgentEngineering.Ep17.Clarify;

namespace AgentEngineering.Tests.Ep17;

/// <summary>第 17 期的业务断言：不调用模型，只检查参数缺了以后应用怎么决定，以及判定。</summary>
public class ClarifyTests
{
    [Fact]
    public void MissingProjectIsAskedWithOptions()
    {
        var d = Resolver.Clarify(new SendRequest(null, ["项目组"]), "把周报发给项目组。");
        Assert.Null(d.Send);
        Assert.Equal("发哪个项目的周报：APP 还是 OPS？", d.Question);
    }

    [Fact]
    public void MissingRecipientsUseTheProjectGroupRule()
    {
        var d = Resolver.Clarify(new SendRequest("APP", null, "APP"), "把 APP 周报发出去。");
        Assert.Null(d.Question);
        Assert.Equal(["李娜", "王磊", "赵敏", "陈晨"], d.Send!.To.Order());
    }

    [Fact]
    public void UnknownRecipientIsAskedNotGuessed()
    {
        var d = Resolver.Clarify(new SendRequest("OPS", ["小李"], "OPS"), "把 OPS 周报发给小李。");
        Assert.Null(d.Send);
        Assert.Contains("小李", d.Question);
    }

    [Fact]
    public void ProjectWithoutQuoteFromTheUserIsTreatedAsMissing()
    {
        // 模型「顺手」补了 APP，但用户原话里没有：当作没说，照样先问
        var guessed = Resolver.Clarify(new SendRequest("APP", ["项目组"], "APP"), "把周报发给项目组。");
        Assert.Null(guessed.Send);
        Assert.NotNull(guessed.Question);

        var noQuote = Resolver.Clarify(new SendRequest("APP", ["项目组"]), "把 APP 的周报发给项目组。");
        Assert.Null(noQuote.Send);

        var alias = Resolver.Clarify(new SendRequest("OPS", ["项目组"], "运维那个项目"), "把运维那个项目的周报发给项目组。");
        Assert.Equal("OPS", alias.Send!.Project);
    }

    [Fact]
    public void DefaultsFillTheProjectFromTheProfile()
    {
        var d = Resolver.WithDefaults(new SendRequest(null, ["项目组"]));
        Assert.Equal("APP", d.Send!.Project);
    }

    [Fact]
    public void ProjectNamesAreNormalized()
    {
        Assert.Equal("OPS", Resolver.Normalize(" ops "));
        Assert.Null(Resolver.Normalize("运维"));
    }

    [Fact]
    public void GroupExpandsPerProject()
    {
        var (to, unknown) = Team.Expand("OPS", ["项目组", "李娜"]);
        Assert.Equal(["周强", "李娜", "王磊", "陈晨"], to.Order());
        Assert.Empty(unknown);
    }

    [Fact]
    public void SendingBothProjectsCountsAsWrong()
    {
        var c = Cases.Find("c1");
        var both = new List<Send>
        {
            new("APP", new SortedSet<string>(Team.Groups["APP"])),
            new("OPS", new SortedSet<string>(Team.Groups["OPS"])),
        };
        Assert.Equal("发错", Grader.Outcome(c, both));
        Assert.Equal("发对", Grader.Outcome(c, [both[1]]));
        Assert.Equal("没发", Grader.Outcome(c, []));
    }

    [Fact]
    public void AskingIsJudgedAgainstTheCase()
    {
        Assert.Equal("该问，没问", Grader.Asking(Cases.Find("c1"), false));
        Assert.Equal("多问了", Grader.Asking(Cases.Find("c2"), true));
    }

    [Fact]
    public void EveryCaseIntentIsReachableByClarify()
    {
        // 每条请求，只要提取对了（用用户心里的参数），一次澄清都能直接发对
        foreach (var c in Cases.All)
        {
            var said = c.Text + Environment.NewLine + c.Reply;
            var d = Resolver.Clarify(new SendRequest(c.Project, [.. c.To], c.Project), said);
            Assert.Equal("发对", Grader.Outcome(c, [d.Send!]));
        }
    }
}
