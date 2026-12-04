using System.Globalization;
using AgentEngineering.SampleData;

namespace AgentEngineering.App;

/// <summary>
/// 应用的配置：「今天」、工具放在哪、数据放在哪。
/// 「今天」默认 2026-12-01（周二）：样例工单的更新时间都在 2026-11-23 ~ 2026-11-29 这一周，周报覆盖上一个完整的自然周，
/// 正好是这一周（第 14、16 期用的就是这一天）。可以用 --today 改。
/// </summary>
public sealed record AppOptions(DateOnly Today, string ToolsMode, string DataDir, string UserId)
{
    public static readonly DateOnly DefaultToday = new(2026, 12, 1);

    public const string InProc = "inproc";
    public const string Mcp = "mcp";

    /// <summary>app 自己的数据都在这里，reset 命令清掉它就回到初始状态。</summary>
    public static string DefaultDataDir => Path.Combine(RepoPaths.Root, ".data", "app");

    public static AppOptions Default => new(DefaultToday, InProc, DefaultDataDir, "default");

    public string TicketDb => Path.Combine(DataDir, "tickets.db");

    public string SessionDb => Path.Combine(DataDir, "sessions.db");

    public string RunsDir => Path.Combine(DataDir, "runs");

    public string ArtifactsDir => Path.Combine(DataDir, "artifacts");

    public string MemoryDir => Path.Combine(DataDir, "memory");

    public string ActionItemDb => Path.Combine(DataDir, "action-items.db");

    public static DateOnly ParseDate(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
