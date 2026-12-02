using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep03.ToolDesign;

/// <summary>
/// 做法一：通用查询。一个工具包打天下，模型自己写 SQL。
/// 「上周」是哪几天、「没关闭」是哪几个状态、日期怎么比较，全部交给模型猜。
/// </summary>
public sealed class GenericTools(TicketStore store)
{
    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(QueryDatabase, name: "query_database",
            description: "对工单数据库执行 SQL 查询并返回结果。数据库是 SQLite，表 tickets 的列：id, project, title, status, priority, assignee, due_date, created_at, updated_at。"),
    ];

    /// <summary>应用这一侧能做的校验只有「是不是只读」：语句在业务上对不对，它判断不了。</summary>
    public object QueryDatabase([Description("要执行的 SQL 语句")] string sql)
    {
        try
        {
            using var connection = store.OpenReadOnly(); // 只读连接：写语句会被拒绝
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<object?[]>();
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount];
                reader.GetValues(row!);
                rows.Add(row.Select(v => v is DBNull ? null : v).ToArray());
            }

            return new { columns, rows };
        }
        catch (SqliteException e)
        {
            return new { error = e.Message };
        }
    }
}
