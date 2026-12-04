namespace AgentEngineering.App.Agent;

/// <summary>循环为什么停下来。每次 Run 结束都要能回答这个问题，原因写进 run.completed。</summary>
public enum StopReason
{
    FinalAnswer,   // 模型不再要工具，给出了最终回答
    MaxCalls,      // 模型调用次数用完
    TokenBudget,   // Token 预算用完
    NoProgress,    // 模型重复提出完全相同的调用，没有进展
}

/// <summary>
/// 第 04 期：手写循环的停止条件。三个预算都由应用决定，不交给模型：
///   MaxModelCalls  最多请求模型几次（含最后留给收尾回答的 1 次）
///   MaxTokens      输入 + 输出 Token 累计上限
///   重复调用       同一个工具、同样的参数第二次出现，就当作没有进展
/// 停下来不等于没有回答：循环会再请求一次（不带工具）让模型用已有信息收尾，并说明缺什么。
/// </summary>
public sealed class StopPolicy(int maxModelCalls, int maxTokens)
{
    private readonly HashSet<string> _seen = [];

    public int MaxModelCalls { get; } = maxModelCalls;

    public int MaxTokens { get; } = maxTokens;

    public int ModelCalls { get; private set; }

    public int Tokens { get; private set; }

    public int CallsLeft => MaxModelCalls - ModelCalls;

    public static string Describe(StopReason reason) => reason switch
    {
        StopReason.FinalAnswer => "模型给出最终回答",
        StopReason.MaxCalls => "达到模型调用上限",
        StopReason.TokenBudget => "达到 Token 预算",
        StopReason.NoProgress => "重复同样的调用，没有进展",
        _ => reason.ToString(),
    };

    public void Charge(long? inputTokens, long? outputTokens)
    {
        ModelCalls++;
        Tokens += (int)((inputTokens ?? 0) + (outputTokens ?? 0));
    }

    /// <summary>请求模型之前检查：要给收尾回答留 1 次调用。</summary>
    public StopReason? BeforeModelCall()
    {
        if (CallsLeft <= 1)
        {
            return StopReason.MaxCalls;
        }

        return Tokens >= MaxTokens ? StopReason.TokenBudget : null;
    }

    /// <summary>这一次的调用以前做过没有（同一个工具、同样的参数）；顺便记下来，之后再出现就算重复。</summary>
    public bool IsRepeat(string name, string arguments) => !_seen.Add($"{name} {arguments}");
}
