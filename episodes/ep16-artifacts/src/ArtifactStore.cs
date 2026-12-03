using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentEngineering.RunLog;
using Microsoft.Data.Sqlite;

namespace AgentEngineering.Ep16.Artifacts;

/// <summary>一份登记过的产物：ID、属于哪个 Run、文件名、大小、内容哈希，以及它用到了哪些数据（来源）。</summary>
public sealed record Artifact(
    string Id,
    string RunId,
    string Name,
    string MediaType,
    long Size,
    string Sha256,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string> Sources);

/// <summary>
/// 显式登记：应用（不是模型）决定文件放哪、叫什么 ID，并把 Run ID、哈希和来源写进登记表。
/// 文件放在 artifacts/&lt;ID&gt;/&lt;文件名&gt;，同名文件互不覆盖；下游只按 ID 或 Run ID 查，不看模型说了什么路径。
/// </summary>
public sealed class ArtifactStore
{
    private readonly string _root;
    private readonly string _connectionString;

    public ArtifactStore(string root)
    {
        _root = root;
        Directory.CreateDirectory(root);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "artifacts.db"), Pooling = false }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS artifacts (
                id TEXT PRIMARY KEY, run_id TEXT NOT NULL, name TEXT NOT NULL, media_type TEXT NOT NULL,
                size INTEGER NOT NULL, sha256 TEXT NOT NULL, created_at TEXT NOT NULL, sources TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    public Artifact Save(string runId, string name, string content, IEnumerable<string> sources)
    {
        var id = $"art_{Guid.NewGuid().ToString("N")[..8]}";
        var safeName = Path.GetFileName(name);   // 模型给的名字只当显示名，去掉目录部分
        var bytes = Encoding.UTF8.GetBytes(content);
        var dir = Path.Combine(_root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, safeName), bytes);
        var a = new Artifact(id, runId, safeName, "text/markdown", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            DateTimeOffset.Now, sources.Distinct().Order().ToList());
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO artifacts VALUES ($id, $run, $name, $type, $size, $sha, $at, $src)";
        cmd.Parameters.AddWithValue("$id", a.Id);
        cmd.Parameters.AddWithValue("$run", a.RunId);
        cmd.Parameters.AddWithValue("$name", a.Name);
        cmd.Parameters.AddWithValue("$type", a.MediaType);
        cmd.Parameters.AddWithValue("$size", a.Size);
        cmd.Parameters.AddWithValue("$sha", a.Sha256);
        cmd.Parameters.AddWithValue("$at", a.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$src", JsonSerializer.Serialize(a.Sources, RunRecorder.Json));
        cmd.ExecuteNonQuery();
        return a;
    }

    public Artifact? Find(string id) => Query("WHERE id = $p", id).SingleOrDefault();

    public IReadOnlyList<Artifact> ByRun(string runId) => Query("WHERE run_id = $p ORDER BY created_at", runId);

    public string PathOf(Artifact a) => Path.Combine(_root, a.Id, a.Name);

    /// <summary>读取并核对哈希：文件被改过或丢了就报错，不把坏文件交出去。</summary>
    public string Read(Artifact a)
    {
        var path = PathOf(a);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"产物 {a.Id} 的文件不见了", path);
        }

        var bytes = File.ReadAllBytes(path);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return sha == a.Sha256 ? Encoding.UTF8.GetString(bytes) : throw new InvalidDataException($"产物 {a.Id} 的内容和登记时不一致");
    }

    private List<Artifact> Query(string where, string p)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT id, run_id, name, media_type, size, sha256, created_at, sources FROM artifacts {where}";
        cmd.Parameters.AddWithValue("$p", p);
        using var r = cmd.ExecuteReader();
        var list = new List<Artifact>();
        while (r.Read())
        {
            list.Add(new Artifact(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5),
                DateTimeOffset.Parse(r.GetString(6)), JsonSerializer.Deserialize<List<string>>(r.GetString(7))!));
        }

        return list;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }
}
