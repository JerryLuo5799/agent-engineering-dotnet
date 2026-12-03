namespace AgentEngineering.Ep15.Tickets;

/// <summary>
/// 演示用的故障注入，进程内工具和 MCP Server 用同一份：
///   crash-after:N   处理完 N 次调用后，下一次调用时所在进程直接退出
///   throw           每次调用都抛异常
///   hang            每次调用都卡住不返回
/// </summary>
public sealed class Fault(string kind, int crashAfter)
{
    private int _calls;

    public static Fault None { get; } = new("", 0);

    public static Fault Parse(string? value)
    {
        value ??= "";
        return value.StartsWith("crash-after:")
            ? new Fault("crash", int.Parse(value["crash-after:".Length..]))
            : new Fault(value, 0);
    }

    public void BeforeCall(Action<string> log, string call)
    {
        _calls++;
        switch (kind)
        {
            case "crash" when _calls > crashAfter:
                log($"pid={Environment.ProcessId} {call}：模拟进程崩溃，退出");
                Environment.Exit(3);
                break;
            case "throw":
                throw new InvalidOperationException("工单库连接失败（模拟）");
            case "hang":
                Thread.Sleep(Timeout.Infinite);
                break;
        }
    }
}
