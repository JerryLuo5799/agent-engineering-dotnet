namespace AgentEngineering.SampleData;

/// <summary>定位仓库根目录（含 AgentEngineering.slnx 的目录），让每期从任何工作目录运行都能找到共享数据。</summary>
public static class RepoPaths
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AgentEngineering.slnx")))
                {
                    return dir.FullName;
                }
            }
        }

        throw new InvalidOperationException("找不到仓库根目录（AgentEngineering.slnx）。");
    }
}
