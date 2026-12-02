using System.Text.Json;
using AgentEngineering.SampleData;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep07.Sessions;

/// <summary>这次从库里取了哪些消息：第几轮到第几轮、第几条到第几条、各角色多少条、一共多少字符。</summary>
public sealed record LoadRange(string SessionId, int FirstTurn, int LastTurn, int FirstSeq, int LastSeq, int TotalTurns,
    IReadOnlyDictionary<string, int> ByRole, int Chars)
{
    public int Count => ByRole.Values.Sum();

    public override string ToString() => Count == 0
        ? $"会话 {SessionId}：库里没有消息"
        : $"会话 {SessionId}：第 {FirstTurn}–{LastTurn} 轮（共 {TotalTurns} 轮），第 {FirstSeq}–{LastSeq} 条，"
          + string.Join("、", ByRole.Select(kv => $"{kv.Key} {kv.Value}")) + $"，{Chars:N0} 字符";
}

/// <summary>
/// 服务端消息存储：每条消息一行，按会话 ID + 序号存进 SQLite。
/// 存的是完整消息（包括模型发起的工具调用和工具结果），不是只存问答文字。
/// 读的时候按「轮」取：一轮从用户的一句话开始，到 Agent 的最终回答结束，不会把工具调用和它的结果拆开。
/// </summary>
public sealed class SessionStore
{
    private readonly string _connectionString;

    public SessionStore(string? path = null)
    {
        path ??= Path.Combine(RepoPaths.Root, ".data", "ep07-sessions.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS messages (
              session_id TEXT NOT NULL,
              seq        INTEGER NOT NULL,
              turn       INTEGER NOT NULL,
              role       TEXT NOT NULL,
              json       TEXT NOT NULL,
              created_at TEXT NOT NULL,
              PRIMARY KEY (session_id, seq));
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>把一轮新增的消息追加到会话末尾，返回这是第几轮。</summary>
    public int AppendTurn(string sessionId, IEnumerable<ChatMessage> messages)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var (lastSeq, lastTurn) = Last(connection, sessionId);
        var turn = lastTurn + 1;
        foreach (var message in messages)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO messages VALUES ($s, $seq, $turn, $role, $json, $at)";
            command.Parameters.AddWithValue("$s", sessionId);
            command.Parameters.AddWithValue("$seq", ++lastSeq);
            command.Parameters.AddWithValue("$turn", turn);
            command.Parameters.AddWithValue("$role", message.Role.Value);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions));
            command.Parameters.AddWithValue("$at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            command.ExecuteNonQuery();
        }

        tx.Commit();
        return turn;
    }

    /// <summary>按轮读取：最近 maxTurns 轮的全部消息。</summary>
    public (List<ChatMessage> Messages, LoadRange Range) LoadTurns(string sessionId, int maxTurns = 20)
    {
        using var connection = Open();
        var (_, lastTurn) = Last(connection, sessionId);
        return Load(connection, sessionId, "turn > $n", Math.Max(0, lastTurn - maxTurns), lastTurn);
    }

    /// <summary>按条数读取：最近 maxMessages 条。这是错误示范，可能从一轮中间切开（见 README「按条数截断」）。</summary>
    public (List<ChatMessage> Messages, LoadRange Range) LoadLastMessages(string sessionId, int maxMessages)
    {
        using var connection = Open();
        var (lastSeq, lastTurn) = Last(connection, sessionId);
        return Load(connection, sessionId, "seq > $n", Math.Max(0, lastSeq - maxMessages), lastTurn);
    }

    public IEnumerable<(int Seq, int Turn, string Role, string Json)> Dump(string sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT seq, turn, role, json FROM messages WHERE session_id = $s ORDER BY seq";
        command.Parameters.AddWithValue("$s", sessionId);
        using var reader = command.ExecuteReader();
        var rows = new List<(int, int, string, string)>();
        while (reader.Read())
        {
            rows.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3)));
        }

        return rows;
    }

    private static (List<ChatMessage>, LoadRange) Load(SqliteConnection connection, string sessionId, string where, int after, int totalTurns)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT seq, turn, role, json FROM messages WHERE session_id = $s AND {where} ORDER BY seq";
        command.Parameters.AddWithValue("$s", sessionId);
        command.Parameters.AddWithValue("$n", after);
        using var reader = command.ExecuteReader();
        var messages = new List<ChatMessage>();
        var byRole = new Dictionary<string, int>();
        int firstSeq = 0, lastSeq = 0, firstTurn = 0, lastTurn = 0, chars = 0;
        while (reader.Read())
        {
            var (seq, turn, role, json) = (reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3));
            if (messages.Count == 0)
            {
                (firstSeq, firstTurn) = (seq, turn);
            }

            (lastSeq, lastTurn) = (seq, turn);
            byRole[role] = byRole.GetValueOrDefault(role) + 1;
            chars += json.Length;
            messages.Add(JsonSerializer.Deserialize<ChatMessage>(json, AIJsonUtilities.DefaultOptions)!);
        }

        return (messages, new LoadRange(sessionId, firstTurn, lastTurn, firstSeq, lastSeq, totalTurns, byRole, chars));
    }

    private static (int Seq, int Turn) Last(SqliteConnection connection, string sessionId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(seq), 0), COALESCE(MAX(turn), 0) FROM messages WHERE session_id = $s";
        command.Parameters.AddWithValue("$s", sessionId);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
