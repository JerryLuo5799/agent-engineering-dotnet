namespace AgentEngineering.SampleData;

/// <summary>样例文档（会议纪要等），作为嵌入资源随 SampleData 一起发布，任何工作目录下都能读到同一份。</summary>
public static class SampleDocs
{
    /// <summary>APP 项目 2026-11-27 周会纪要（语音转写整理，其中一位负责人的名字转写错了）。</summary>
    public const string WeeklyMinutes = "minutes/2026-11-27-app-weekly.md";

    public static string Read(string name)
    {
        using var stream = typeof(SampleDocs).Assembly.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException($"找不到样例文档 {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
