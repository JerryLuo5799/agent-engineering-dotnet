using Microsoft.Data.Sqlite;

namespace AgentEngineering.Ep02.OutputToDownstream;

/// <summary>下游：待办表。和工单库放在同一个 SQLite 文件里，表不存在时自动创建。</summary>
public sealed class ActionItemStore(string databasePath)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();

    public int Insert(IEnumerable<ActionItem> items, string runId)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var count = 0;
        foreach (var item in items)
        {
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO action_items (title, assignee, due_date, ticket, run_id)
                VALUES ($title, $assignee, $due, $ticket, $run)
                """;
            command.Parameters.AddWithValue("$title", item.Title);
            command.Parameters.AddWithValue("$assignee", item.Assignee);
            command.Parameters.AddWithValue("$due", item.DueDate.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("$ticket", (object?)item.Ticket ?? DBNull.Value);
            command.Parameters.AddWithValue("$run", runId);
            count += command.ExecuteNonQuery();
        }

        tx.Commit();
        return count;
    }

    public void Clear()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM action_items";
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS action_items (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                title     TEXT NOT NULL,
                assignee  TEXT NOT NULL,
                due_date  TEXT NOT NULL,
                ticket    TEXT,
                run_id    TEXT NOT NULL
            )
            """;
        command.ExecuteNonQuery();
        return connection;
    }
}
