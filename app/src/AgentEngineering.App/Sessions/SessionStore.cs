using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Sessions;

/// <summary>历史里的一条消息，带上保存时打的标签：第几轮、属于哪个项目、是不是用户的设定（第 08 期）。</summary>
public sealed record HistoryEntry(int Turn, string Project, string Kind, ChatMessage Message);

/// <summary>这次从库里取了哪些消息：第几轮到第几轮、各角色多少条、一共多少字符（第 07 期）。</summary>
public sealed record LoadRange(string SessionId, int FirstTurn, int LastTurn, int TotalTurns, IReadOnlyDictionary<string, int> ByRole, int Chars)
{
    public int Count => ByRole.Values.Sum();
}

/// <summary>压缩的状态（第 10 期）：哪些轮已经压缩进事实，事实 JSON 是什么。会话库里存着，下次接着用。</summary>
public sealed record CompressionState(IReadOnlyList<int> Turns, string FactsJson)
{
    public static readonly CompressionState None = new([], "");
}

public static partial class Tagger
{
    public const string General = "通用";
    public const string All = "全部";

    /// <summary>
    /// 第 08 期：保存时打标签（应用自己的规则，不靠模型）：
    /// 用户这句提到 APP / OPS 就是那个项目，没提就沿用上一轮；「以后……格式」算设定。
    /// 同时提到两个项目（比如写两个项目的周报）算「全部」：这一轮要看所有项目的数据。
    /// </summary>
    public static (string Project, string Kind) Tag(string userText, string previousProject)
    {
        var ops = OpsRegex().IsMatch(userText);
        var app = AppRegex().IsMatch(userText);
        var project = ops && app ? All : ops ? "OPS" : app ? "APP" : previousProject is "" ? General : previousProject;
        var kind = PreferenceRegex().IsMatch(userText) ? "设定" : project != previousProject && previousProject is not ("" or General) ? "切换" : "对话";
        return (project, kind);
    }

    [GeneratedRegex(@"(?<![A-Za-z])OPS(?![A-Za-z])")]
    private static partial Regex OpsRegex();

    [GeneratedRegex(@"(?<![A-Za-z])APP(?![A-Za-z])")]
    private static partial Regex AppRegex();

    [GeneratedRegex("以后.*格式")]
    private static partial Regex PreferenceRegex();
}

/// <summary>
/// 第 07 期：服务端消息存储。每条消息一行，按会话 ID + 序号存进 SQLite；会话 ID 由客户端带。
/// 存的是完整消息（包括模型发起的工具调用和工具结果），不是只存问答文字。
/// 读的时候按「轮」取：一轮从用户的一句话开始，到 Agent 的最终回答结束，不会把工具调用和它的结果拆开。
/// 第 08 期加的标签（项目、种类）和第 10 期的压缩状态也存在这里。
/// </summary>
public sealed class SessionStore
{
    private readonly string _connectionString;

    public SessionStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS messages (
              session_id TEXT NOT NULL,
              seq        INTEGER NOT NULL,
              turn       INTEGER NOT NULL,
              project    TEXT NOT NULL,
              kind       TEXT NOT NULL,
              role       TEXT NOT NULL,
              json       TEXT NOT NULL,
              created_at TEXT NOT NULL,
              PRIMARY KEY (session_id, seq));
            CREATE TABLE IF NOT EXISTS compression (
              session_id TEXT PRIMARY KEY,
              turns      TEXT NOT NULL,
              facts_json TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>把一轮新增的消息追加到会话末尾（整轮一个事务），返回这是第几轮。标签由应用按规则打。</summary>
    public int AppendTurn(string sessionId, string userText, IEnumerable<ChatMessage> messages)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var (lastSeq, lastTurn) = Last(connection, sessionId);
        var (project, kind) = Tagger.Tag(userText, LastProject(connection, sessionId));
        var turn = lastTurn + 1;
        foreach (var message in messages)
        {
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "INSERT INTO messages VALUES ($s, $seq, $turn, $project, $kind, $role, $json, $at)";
            command.Parameters.AddWithValue("$s", sessionId);
            command.Parameters.AddWithValue("$seq", ++lastSeq);
            command.Parameters.AddWithValue("$turn", turn);
            command.Parameters.AddWithValue("$project", project);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$role", message.Role.Value);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions));
            command.Parameters.AddWithValue("$at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            command.ExecuteNonQuery();
        }

        tx.Commit();
        return turn;
    }

    /// <summary>上一轮的项目标签（没有历史时为空）。</summary>
    public string LastProject(string sessionId)
    {
        using var connection = Open();
        return LastProject(connection, sessionId);
    }

    /// <summary>带标签的全部历史（按消息顺序），第 08 期的装配从这里挑。</summary>
    public List<HistoryEntry> Entries(string sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT turn, project, kind, json FROM messages WHERE session_id = $s ORDER BY seq";
        command.Parameters.AddWithValue("$s", sessionId);
        using var reader = command.ExecuteReader();
        var entries = new List<HistoryEntry>();
        while (reader.Read())
        {
            entries.Add(new HistoryEntry(reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                JsonSerializer.Deserialize<ChatMessage>(reader.GetString(3), AIJsonUtilities.DefaultOptions)!));
        }

        return entries;
    }

    /// <summary>按轮读取：最近 maxTurns 轮的全部消息，一轮不会被从中间切开。</summary>
    public (List<ChatMessage> Messages, LoadRange Range) LoadTurns(string sessionId, int maxTurns = 20)
    {
        var entries = Entries(sessionId);
        var total = entries.Count == 0 ? 0 : entries.Max(e => e.Turn);
        var selected = entries.Where(e => e.Turn > total - maxTurns).ToList();
        var byRole = selected.GroupBy(e => e.Message.Role.Value).ToDictionary(g => g.Key, g => g.Count());
        var chars = selected.Sum(e => JsonSerializer.Serialize(e.Message, AIJsonUtilities.DefaultOptions).Length);
        return ([.. selected.Select(e => e.Message)],
            new LoadRange(sessionId, selected.Count == 0 ? 0 : selected.Min(e => e.Turn), selected.Count == 0 ? 0 : selected.Max(e => e.Turn), total, byRole, chars));
    }

    public CompressionState GetCompression(string sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT turns, facts_json FROM compression WHERE session_id = $s";
        command.Parameters.AddWithValue("$s", sessionId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new CompressionState(JsonSerializer.Deserialize<List<int>>(reader.GetString(0))!, reader.GetString(1))
            : CompressionState.None;
    }

    public void SaveCompression(string sessionId, CompressionState state)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO compression VALUES ($s, $turns, $facts)";
        command.Parameters.AddWithValue("$s", sessionId);
        command.Parameters.AddWithValue("$turns", JsonSerializer.Serialize(state.Turns));
        command.Parameters.AddWithValue("$facts", state.FactsJson);
        command.ExecuteNonQuery();
    }

    private static string LastProject(SqliteConnection connection, string sessionId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT project FROM messages WHERE session_id = $s ORDER BY seq DESC LIMIT 1";
        command.Parameters.AddWithValue("$s", sessionId);
        return command.ExecuteScalar() as string ?? "";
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
