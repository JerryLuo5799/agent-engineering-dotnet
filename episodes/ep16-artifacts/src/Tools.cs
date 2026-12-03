using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep16.Artifacts;

/// <summary>只读工单查询（同前几期）。</summary>
public sealed class TicketTools(TicketStore store)
{
    public AITool ListTicketsUpdated() => AIFunctionFactory.Create(
        ([Description("开始日期，yyyy-MM-dd，含")] string from, [Description("结束日期，yyyy-MM-dd，含")] string to) =>
        {
            var ids = new List<string>();
            using (var connection = store.OpenReadOnly())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT id FROM tickets WHERE substr(updated_at, 1, 10) BETWEEN $from AND $to ORDER BY id";
                command.Parameters.AddWithValue("$from", from);
                command.Parameters.AddWithValue("$to", to);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    ids.Add(reader.GetString(0));
                }
            }

            return ids.Select(id => store.Find(id)!).ToList();
        },
        name: "list_tickets_updated",
        description: "列出更新时间在某个日期范围内的工单：编号、项目、标题、状态、优先级、负责人、截止日期、依赖。");
}

/// <summary>
/// 做法一、三用的写文件工具：模型给相对路径，写进共享的工作目录，返回完整路径。
/// 文件叫什么、放哪个子目录，全由模型决定。
/// </summary>
public sealed class WorkspaceTools(string workspace)
{
    public AITool WriteFile() => AIFunctionFactory.Create(
        ([Description("相对工作目录的文件路径，例如 reports/weekly.md")] string path, [Description("文件内容")] string content) =>
        {
            var full = Path.GetFullPath(Path.Combine(workspace, path));
            if (!full.StartsWith(Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase))
            {
                return $"不能写到工作目录以外：{path}";
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return $"已写入 {full}";
        },
        name: "write_file",
        description: "把内容写成工作目录里的一个文件，返回文件的完整路径。");
}

/// <summary>做法二：登记产物。模型只给文件名和内容，ID、存放位置、来源由应用决定。</summary>
public sealed class ArtifactTools(ArtifactStore store, string runId, Func<IEnumerable<string>> sources)
{
    public List<Artifact> Saved { get; } = [];

    public AITool SaveReport() => AIFunctionFactory.Create(
        ([Description("文件名，例如 weekly-report.md")] string name, [Description("Markdown 内容")] string content) =>
        {
            var a = store.Save(runId, name, content, sources());
            Saved.Add(a);
            return $"已登记产物 {a.Id}（{a.Name}，{a.Size} 字节）";
        },
        name: "save_report",
        description: "把报告保存为一个产物并登记，返回产物 ID。");
}
