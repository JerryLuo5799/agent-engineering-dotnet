using AgentEngineering.Ep04.WhenToStop;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;

namespace AgentEngineering.Tests.Ep04;

/// <summary>
/// 第 04 期的业务断言：手写循环的停止条件。不调用模型；「没有进展」用仓库里构造的固定回包跑完整个循环。
/// </summary>
public sealed class StopPolicyTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ep04-{Guid.NewGuid():N}.db");
    private readonly string _runsRoot = Path.Combine(Path.GetTempPath(), $"ep04-runs-{Guid.NewGuid():N}");

    public void Dispose()
    {
        File.Delete(_dbPath);
        if (Directory.Exists(_runsRoot))
        {
            Directory.Delete(_runsRoot, recursive: true);
        }
    }

    [Fact]
    public void 最后一次模型调用留给收尾回答()
    {
        var policy = new StopPolicy(maxModelCalls: 3, maxTokens: 100_000);
        Assert.Null(policy.BeforeModelCall());
        policy.Charge(100, 10);
        Assert.Null(policy.BeforeModelCall());
        policy.Charge(100, 10);
        Assert.Equal(StopReason.MaxCalls, policy.BeforeModelCall()); // 用了 2 次，剩下 1 次只能用来收尾
    }

    [Fact]
    public void Token用完就停()
    {
        var policy = new StopPolicy(maxModelCalls: 8, maxTokens: 1200);
        policy.Charge(300, 21);
        Assert.Null(policy.BeforeModelCall());
        policy.Charge(850, 69);
        Assert.Equal(StopReason.TokenBudget, policy.BeforeModelCall());
        Assert.Equal(0, policy.TokensLeft);
    }

    [Fact]
    public void 同一工具同样参数第二次出现算重复()
    {
        var policy = new StopPolicy(8, 20_000);
        Assert.False(policy.IsRepeat("get_ticket", """{"id":"APP-38"}"""));
        Assert.False(policy.IsRepeat("get_ticket", """{"id":"OPS-7"}"""));
        Assert.True(policy.IsRepeat("get_ticket", """{"id":"APP-38"}"""));
    }

    [Fact]
    public async Task 模型反复提出同一个调用时循环停下并收尾()
    {
        var fixtures = Path.Combine(RepoPaths.Root, "episodes", "ep04-when-to-stop", "fixtures", "stuck");
        var runner = new Runner(new ModelSettings("http://replay.local/v1", "replay", "fixture"),
            new TicketTools(new TicketStore(_dbPath)), _runsRoot, new DateOnly(2026, 12, 3));

        var result = await runner.LoopAsync("哪个任务延期风险最大？", new StopPolicy(8, 20_000), replayFrom: fixtures);

        Assert.Equal(StopPolicy.Describe(StopReason.NoProgress), result.StopReason);
        Assert.Equal(2, result.ToolCalls);   // 第二次 APP-38 没有执行
        Assert.Equal(4, result.ModelCalls);  // 3 轮 + 1 次收尾
        Assert.StartsWith("风险最大：", result.Answer);
        Assert.Empty(Verifier.Untraceable(result));
    }

    [Fact]
    public void 回答里编出来的工单编号会被查出来()
    {
        var result = new RunResult("loop", null!, "风险最大：APP-99\n它依赖 APP-42。", "模型给出最终回答", 3, 5, 2000, ["APP-42", "APP-38"]);
        Assert.Equal(["APP-99"], Verifier.Untraceable(result));
    }
}
