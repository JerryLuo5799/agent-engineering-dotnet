using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentEngineering.SampleData;
using Microsoft.Data.Sqlite;

namespace AgentEngineering.Ep18.Approval;

/// <summary>提案里每条工单在提交那一刻的样子：审批人看到的就是这份快照，不是模型写的说明。</summary>
public sealed record TicketSnapshot(string Id, string Title, string Status, string Priority);

/// <summary>
/// 一份待审批提案的一个版本。参数（要关的工单）在提交时固定下来，连同哈希一起存进数据库；
/// 批准时核对版本和哈希，执行时只按库里这份参数执行，不再让模型重新调用。
/// </summary>
public sealed record Proposal(
    string Id,
    int Version,
    string Conversation,
    string Requester,
    IReadOnlyList<string> TicketIds,
    string ArgsHash,
    IReadOnlyList<TicketSnapshot> Snapshot,
    string Risk,
    string Status,
    string? ModelNote,
    string CreatedAt,
    string? DecidedBy,
    string? Reason)
{
    public string Key => $"{Id} v{Version}";
}

public sealed record AuditEntry(int Seq, string At, string ProposalId, int Version, string Event, string Actor, string Detail);

/// <summary>批准或拒绝的结果：Ok=false 时什么都没执行，Message 说明原因。</summary>
public sealed record Decision(bool Ok, string Message, IReadOnlyList<string> Closed);

/// <summary>提案状态。</summary>
public static class States
{
    public const string Pending = "待审批";
    public const string Superseded = "已作废";
    public const string Rejected = "已拒绝";
    public const string Executed = "已执行";
    public const string AutoExecuted = "已自动执行";
}

/// <summary>
/// 持久化的审批单（SQLite）。提交、改版、批准、拒绝、执行都写进同一个库，进程重启不丢，审批人可以在另一个进程里处理。
/// </summary>
public sealed class ApprovalStore
{
    /// <summary>有审批权的人：项目经理。</summary>
    public static readonly string[] Approvers = ["王磊"];

    private readonly string _connectionString;
    private readonly TicketStore _tickets;
    private readonly Func<DateTime> _clock;

    public ApprovalStore(string databasePath, TicketStore tickets, Func<DateTime>? clock = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        _tickets = tickets;
        _clock = clock ?? (() => DateTime.Now);
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS proposals (
                id TEXT NOT NULL, version INTEGER NOT NULL, conversation TEXT NOT NULL, requester TEXT NOT NULL,
                ticket_ids TEXT NOT NULL, args_hash TEXT NOT NULL, snapshot TEXT NOT NULL, risk TEXT NOT NULL,
                status TEXT NOT NULL, model_note TEXT, created_at TEXT NOT NULL, decided_by TEXT, reason TEXT,
                PRIMARY KEY (id, version));
            CREATE TABLE IF NOT EXISTS audit (
                seq INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, proposal_id TEXT NOT NULL, version INTEGER NOT NULL,
                event TEXT NOT NULL, actor TEXT NOT NULL, detail TEXT NOT NULL);
            """);
    }

    /// <summary>
    /// 按风险分级：要关的工单都已经是「已解决」（修好了、只差关单），风险低，直接执行并留记录；
    /// 只要有一条还没解决，就要项目经理审批。
    /// </summary>
    public static string AssessRisk(IEnumerable<TicketSnapshot> snapshot) =>
        snapshot.All(t => t.Status == "已解决") ? "低：都已解决，直接执行" : "高：有未解决的工单，需要审批";

    public static bool NeedsApproval(string risk) => risk.StartsWith("高");

    /// <summary>参数哈希：工单编号排序后拼起来再算 SHA-256，参数一变哈希就变。</summary>
    public static string Hash(IEnumerable<string> ticketIds) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("close_tickets:" + string.Join(",", ticketIds.Order(StringComparer.Ordinal)))))[..12].ToLowerInvariant();

    /// <summary>
    /// 模型调用 close_tickets 时走到这里：不执行，先把参数固定成提案。
    /// 同一个对话里已经有待审批的提案，就升一个版本，旧版本作废，审批人要重新批。
    /// </summary>
    public Proposal Submit(string conversation, string requester, IEnumerable<string> ids, string? modelNote)
    {
        var ticketIds = ids.Select(i => i.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToList();
        var snapshot = new List<TicketSnapshot>();
        foreach (var ticketId in ticketIds)
        {
            var t = _tickets.Find(ticketId) ?? throw new ArgumentException($"工单 {ticketId} 不存在");
            snapshot.Add(new TicketSnapshot(t.Id, t.Title, t.Status, t.Priority));
        }

        var risk = AssessRisk(snapshot);
        var pending = Latest(conversation) is { Status: States.Pending } p ? p : null;
        string id;
        int version;
        if (pending is not null)
        {
            id = pending.Id;
            version = pending.Version + 1;
        }
        else
        {
            using var c0 = Open();
            id = $"AP-{Scalar(c0, "SELECT COUNT(DISTINCT id) FROM proposals") + 1}";
            version = 1;
        }

        var status = NeedsApproval(risk) ? States.Pending : States.AutoExecuted;
        var proposal = new Proposal(id, version, conversation, requester, ticketIds, Hash(ticketIds), snapshot, risk, status,
            modelNote, Now(), null, null);
        using (var c = Open())
        {
            using var tx = c.BeginTransaction();
            if (pending is not null)
            {
                SetStatus(c, pending.Id, pending.Version, States.Superseded, null, null);
                AuditWrite(c, pending.Id, pending.Version, "作废", requester, $"被第 {version} 版替代");
            }

            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO proposals VALUES ($id, $v, $conv, $req, $ids, $hash, $snap, $risk, $status, $note, $at, NULL, NULL)
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$v", version);
            cmd.Parameters.AddWithValue("$conv", conversation);
            cmd.Parameters.AddWithValue("$req", requester);
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ticketIds));
            cmd.Parameters.AddWithValue("$hash", proposal.ArgsHash);
            cmd.Parameters.AddWithValue("$snap", JsonSerializer.Serialize(snapshot));
            cmd.Parameters.AddWithValue("$risk", risk);
            cmd.Parameters.AddWithValue("$status", States.Pending);
            cmd.Parameters.AddWithValue("$note", (object?)modelNote ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$at", proposal.CreatedAt);
            cmd.ExecuteNonQuery();
            AuditWrite(c, id, version, "提交", requester, $"关闭 {string.Join("、", ticketIds)} · 哈希 {proposal.ArgsHash} · 风险{risk}");
            tx.Commit();
        }

        if (!NeedsApproval(risk))
        {
            Execute(Get(id, version)!, "系统（风险低）", States.AutoExecuted);
        }

        return Get(id, version)!;
    }

    /// <summary>
    /// 审批人批准某一版。只有这一版仍是最新、仍在待审批、审批人有权限且不是申请人、参数哈希没变，才执行；
    /// 执行用的是库里固定下来的参数，不经过模型。
    /// </summary>
    public Decision Approve(string id, int version, string approver)
    {
        var p = Get(id, version);
        var refusal = CheckDecidable(p, id, version, approver);
        if (refusal is not null)
        {
            Audit(id, version, "批准被拒", approver, refusal);
            return new Decision(false, refusal, []);
        }

        if (Hash(p!.TicketIds) != p.ArgsHash)
        {
            const string tampered = "参数和提交时的哈希对不上，不执行";
            Audit(id, version, "批准被拒", approver, tampered);
            return new Decision(false, tampered, []);
        }

        Audit(id, version, "批准", approver, $"哈希 {p.ArgsHash}");
        var closed = Execute(p, approver, States.Executed);
        return new Decision(true, $"已按 {p.Key} 执行", closed);
    }

    public Decision Reject(string id, int version, string approver, string reason)
    {
        var p = Get(id, version);
        var refusal = CheckDecidable(p, id, version, approver);
        if (refusal is not null)
        {
            Audit(id, version, "拒绝无效", approver, refusal);
            return new Decision(false, refusal, []);
        }

        using var c = Open();
        SetStatus(c, id, version, States.Rejected, approver, reason);
        AuditWrite(c, id, version, "拒绝", approver, reason);
        return new Decision(true, $"已拒绝 {p!.Key}，没有执行任何操作", []);
    }

    private string? CheckDecidable(Proposal? p, string id, int version, string approver)
    {
        if (p is null)
        {
            return $"找不到 {id} v{version}";
        }

        var latest = Versions(id).Last();
        if (latest.Version != version)
        {
            return $"{p.Key} 已作废，最新是第 {latest.Version} 版，需要重新审批";
        }

        if (p.Status != States.Pending)
        {
            return $"{p.Key} 当前是「{p.Status}」，不能再审批";
        }

        if (!Approvers.Contains(approver))
        {
            return $"{approver} 没有审批权限";
        }

        return approver == p.Requester ? "申请人不能批准自己的提案" : null;
    }

    private List<string> Execute(Proposal p, string actor, string finalStatus)
    {
        var closed = new List<string>();
        using var c = Open();
        foreach (var id in p.TicketIds)
        {
            var before = _tickets.Find(id)!.Status;
            _tickets.SetStatus(id, "已关闭", _clock());
            closed.Add(id);
            AuditWrite(c, p.Id, p.Version, "执行", actor, $"{id} {before} → 已关闭");
        }

        SetStatus(c, p.Id, p.Version, finalStatus, actor, null);
        return closed;
    }

    public Proposal? Get(string id, int version) => Query("WHERE id = $id AND version = $v", ("$id", id), ("$v", version)).FirstOrDefault();

    public IReadOnlyList<Proposal> Versions(string id) => Query("WHERE id = $id ORDER BY version", ("$id", id));

    public IReadOnlyList<Proposal> All() => Query("ORDER BY id, version");

    public Proposal? Latest(string conversation) =>
        Query("WHERE conversation = $c ORDER BY CAST(SUBSTR(id, 4) AS INTEGER) DESC, version DESC LIMIT 1", ("$c", conversation)).FirstOrDefault();

    public IReadOnlyList<AuditEntry> AuditLog(string? id = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT seq, at, proposal_id, version, event, actor, detail FROM audit" + (id is null ? "" : " WHERE proposal_id = $id") + " ORDER BY seq";
        if (id is not null)
        {
            cmd.Parameters.AddWithValue("$id", id);
        }

        using var r = cmd.ExecuteReader();
        var list = new List<AuditEntry>();
        while (r.Read())
        {
            list.Add(new AuditEntry(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetString(5), r.GetString(6)));
        }

        return list;
    }

    private List<Proposal> Query(string where, params (string Name, object Value)[] args)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, version, conversation, requester, ticket_ids, args_hash, snapshot, risk, status, model_note, created_at, decided_by, reason FROM proposals " + where;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        using var r = cmd.ExecuteReader();
        var list = new List<Proposal>();
        while (r.Read())
        {
            list.Add(new Proposal(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3),
                JsonSerializer.Deserialize<List<string>>(r.GetString(4))!, r.GetString(5),
                JsonSerializer.Deserialize<List<TicketSnapshot>>(r.GetString(6))!, r.GetString(7), r.GetString(8),
                r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12)));
        }

        return list;
    }

    private void Audit(string id, int version, string evt, string actor, string detail)
    {
        using var c = Open();
        AuditWrite(c, id, version, evt, actor, detail);
    }

    private void AuditWrite(SqliteConnection c, string id, int version, string evt, string actor, string detail)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO audit (at, proposal_id, version, event, actor, detail) VALUES ($at, $id, $v, $e, $a, $d)";
        cmd.Parameters.AddWithValue("$at", Now());
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$v", version);
        cmd.Parameters.AddWithValue("$e", evt);
        cmd.Parameters.AddWithValue("$a", actor);
        cmd.Parameters.AddWithValue("$d", detail);
        cmd.ExecuteNonQuery();
    }

    private static void SetStatus(SqliteConnection c, string id, int version, string status, string? by, string? reason)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE proposals SET status = $s, decided_by = $by, reason = $r WHERE id = $id AND version = $v";
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$by", (object?)by ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$r", (object?)reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$v", version);
        cmd.ExecuteNonQuery();
    }

    private string Now() => _clock().ToString("yyyy-MM-dd HH:mm:ss");

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }
}
