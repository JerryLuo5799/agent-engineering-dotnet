using Microsoft.Data.Sqlite;

namespace AgentEngineering.SampleData;

public sealed record Ticket(
    string Id,
    string Project,
    string Title,
    string Status,
    string Priority,
    string Assignee,
    string DueDate,
    string UpdatedAt,
    IReadOnlyList<string> DependsOn);

public sealed record Member(string Name, string Role, string Email);

/// <summary>
/// 样例工单库（SQLite）。第一次使用时按 Data/tickets.sql 建库；数据库文件放在仓库根目录的 .data/ 下，不进版本管理。
/// </summary>
public sealed class TicketStore
{
    private readonly string _connectionString;

    public string DatabasePath { get; }

    public TicketStore(string? databasePath = null)
    {
        DatabasePath = databasePath ?? Path.Combine(RepoPaths.Root, ".data", "tickets.db");
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString();
        if (!File.Exists(DatabasePath))
        {
            Reset();
        }
    }

    /// <summary>删除并按样例数据重建。</summary>
    public void Reset()
    {
        if (File.Exists(DatabasePath))
        {
            File.Delete(DatabasePath);
        }

        using var stream = typeof(TicketStore).Assembly.GetManifestResourceStream("tickets.sql")!;
        using var reader = new StreamReader(stream);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = reader.ReadToEnd();
        command.ExecuteNonQuery();
    }

    public Ticket? Find(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, project, title, status, priority, assignee, due_date, updated_at
            FROM tickets WHERE id = $id COLLATE NOCASE
            """;
        command.Parameters.AddWithValue("$id", id.Trim());
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var ticketId = reader.GetString(0);
        return new Ticket(ticketId, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), reader.GetString(7), DependenciesOf(connection, ticketId));
    }

    /// <summary>项目成员名单（姓名 → 成员）。</summary>
    public IReadOnlyDictionary<string, Member> Members()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, role, email FROM members ORDER BY name";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, Member>(StringComparer.Ordinal);
        while (reader.Read())
        {
            result[reader.GetString(0)] = new Member(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }

        return result;
    }

    public void SetStatus(string id, string status, DateTime updatedAt)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE tickets SET status = $status, updated_at = $at WHERE id = $id COLLATE NOCASE";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$at", updatedAt.ToString("yyyy-MM-dd HH:mm"));
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() == 0)
        {
            throw new InvalidOperationException($"工单 {id} 不存在");
        }
    }

    private static List<string> DependenciesOf(SqliteConnection connection, string id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT depends_on FROM ticket_dependencies WHERE ticket_id = $id ORDER BY depends_on";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    /// <summary>只读连接：执行模型给出的查询时用它，写语句会被 SQLite 拒绝（第 03 期起）。</summary>
    public SqliteConnection OpenReadOnly()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString) { Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        return connection;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
