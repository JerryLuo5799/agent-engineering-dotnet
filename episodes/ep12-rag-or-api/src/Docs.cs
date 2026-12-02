namespace AgentEngineering.Ep12.RagOrApi;

/// <summary>本期的两份文档（手写样例，作为嵌入资源）：处理规范、11-26 导出的工单资料。</summary>
public static class Docs
{
    public static string Read(string name)
    {
        using var stream = typeof(Docs).Assembly.GetManifestResourceStream(name)
            ?? throw new FileNotFoundException($"找不到文档 {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
