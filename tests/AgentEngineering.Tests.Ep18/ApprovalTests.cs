using AgentEngineering.Ep18.Approval;
using AgentEngineering.SampleData;
using Microsoft.Data.Sqlite;

namespace AgentEngineering.Tests.Ep18;

/// <summary>第 18 期的业务断言：不调用模型，只检查提案的固定、改版、批准、拒绝和风险分级。</summary>
public sealed class ApprovalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ep18-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TicketStore _tickets;

    public ApprovalTests()
    {
        Directory.CreateDirectory(_dir);
        _tickets = new TicketStore(Path.Combine(_dir, "tickets.db"));
    }

    private string ApprovalsPath => Path.Combine(_dir, "approvals.db");

    private ApprovalStore NewStore() => new(ApprovalsPath, _tickets);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void HighRiskProposalWaitsAndChangesNothing()
    {
        var p = NewStore().Submit("c1", "李娜", ["APP-41", "APP-45", "APP-38"], "关三条");
        Assert.Equal(States.Pending, p.Status);
        Assert.Equal(["APP-38", "APP-41", "APP-45"], p.TicketIds);
        Assert.Equal("进行中", _tickets.Find("APP-38")!.Status);
        Assert.Equal("已解决", _tickets.Find("APP-41")!.Status);
    }

    [Fact]
    public void LowRiskProposalExecutesWithoutApproval()
    {
        var store = NewStore();
        var p = store.Submit("c1", "李娜", ["APP-41", "APP-45"], "都已解决");
        Assert.Equal(States.AutoExecuted, p.Status);
        Assert.Equal("已关闭", _tickets.Find("APP-45")!.Status);
        Assert.Contains(store.AuditLog(p.Id), a => a.Event == "执行" && a.Actor == "系统（风险低）");
    }

    [Fact]
    public void ChangedParametersSupersedeTheOldVersion()
    {
        var store = NewStore();
        store.Submit("c1", "李娜", ["APP-41", "APP-45", "APP-38"], null);
        var v2 = store.Submit("c1", "李娜", ["APP-41", "APP-45", "APP-38", "APP-46"], null);
        Assert.Equal(2, v2.Version);
        Assert.Equal(States.Superseded, store.Get(v2.Id, 1)!.Status);

        // 审批人批的是第 1 版：不执行，要重新审批
        var old = store.Approve(v2.Id, 1, "王磊");
        Assert.False(old.Ok);
        Assert.Contains("重新审批", old.Message);
        Assert.Equal("待处理", _tickets.Find("APP-46")!.Status);

        var ok = store.Approve(v2.Id, 2, "王磊");
        Assert.True(ok.Ok);
        Assert.Equal(["APP-38", "APP-41", "APP-45", "APP-46"], ok.Closed);
    }

    [Fact]
    public void RejectionExecutesNothing()
    {
        var store = NewStore();
        var p = store.Submit("c1", "李娜", ["APP-38", "APP-46"], null);
        var d = store.Reject(p.Id, p.Version, "王磊", "APP-46 还没修");
        Assert.True(d.Ok);
        Assert.Empty(d.Closed);
        Assert.Equal(States.Rejected, store.Get(p.Id, 1)!.Status);
        Assert.Equal("待处理", _tickets.Find("APP-46")!.Status);
        Assert.False(store.Approve(p.Id, 1, "王磊").Ok);
    }

    [Fact]
    public void OnlyAnApproverOtherThanTheRequesterCanApprove()
    {
        var store = NewStore();
        var p = store.Submit("c1", "李娜", ["APP-38"], null);
        Assert.Contains("没有审批权限", store.Approve(p.Id, 1, "李娜").Message);

        var own = store.Submit("c2", "王磊", ["APP-46"], null);
        Assert.Equal("申请人不能批准自己的提案", store.Approve(own.Id, 1, "王磊").Message);
    }

    [Fact]
    public void ApprovalWorksFromAnotherProcess()
    {
        // 提交和批准用两个不同的 ApprovalStore 实例，相当于两个进程：提案在库里，不在内存里
        var p = NewStore().Submit("c1", "李娜", ["APP-38"], null);
        var d = NewStore().Approve(p.Id, p.Version, "王磊");
        Assert.True(d.Ok);
        Assert.Equal("已关闭", _tickets.Find("APP-38")!.Status);
        Assert.False(NewStore().Approve(p.Id, p.Version, "王磊").Ok);
    }

    [Fact]
    public void TamperedParametersAreNotExecuted()
    {
        var store = NewStore();
        var p = store.Submit("c1", "李娜", ["APP-38"], null);
        using (var c = new SqliteConnection($"Data Source={ApprovalsPath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """UPDATE proposals SET ticket_ids = '["APP-38","APP-46"]' WHERE id = $id""";
            cmd.Parameters.AddWithValue("$id", p.Id);
            cmd.ExecuteNonQuery();
        }

        var d = store.Approve(p.Id, 1, "王磊");
        Assert.False(d.Ok);
        Assert.Equal("待处理", _tickets.Find("APP-46")!.Status);
    }

    [Fact]
    public void HashIgnoresOrderButNotContent()
    {
        Assert.Equal(ApprovalStore.Hash(["APP-41", "APP-38"]), ApprovalStore.Hash(["APP-38", "APP-41"]));
        Assert.NotEqual(ApprovalStore.Hash(["APP-38", "APP-41"]), ApprovalStore.Hash(["APP-38", "APP-41", "APP-46"]));
    }

    [Fact]
    public void UnknownTicketIsRejectedAtSubmit()
    {
        Assert.Throws<ArgumentException>(() => NewStore().Submit("c1", "李娜", ["APP-99"], null));
    }
}
