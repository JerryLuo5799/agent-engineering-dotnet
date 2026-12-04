using AgentEngineering.App;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Artifacts;
using AgentEngineering.App.Memory;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.App;

/// <summary>第 11 期（记忆按增删合并）和第 16 期（产物登记、核对哈希、来源由应用记录）。</summary>
public class MemoryAndArtifactTests
{
    private static MemoryStore NewMemory() => new(Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N")));

    private static MemoryChanges Add(params (MemoryCategory, string)[] items) => new([.. items.Select(i => new NewMemory(i.Item1, i.Item2))], []);

    // ------------------------------------------------------------------ 记忆

    [Fact]
    public void AddingKeepsEveryOldItem()
    {
        var store = NewMemory();
        store.Apply("u", Add((MemoryCategory.周报格式, "周报只分三段：完成、进行中、风险"), (MemoryCategory.周报格式, "每条不超过 20 个字"), (MemoryCategory.工作信息, "我是报表组的")), "2026-11-26");

        // 第二次会话结束：模型只说了新增一条（第 11 期的失败是它重写整份列表时把旧的三条丢了）
        var merged = store.Apply("u", Add((MemoryCategory.周报格式, "风险每条最后用括号写负责人")), "2026-12-01");

        Assert.Single(merged.Added);
        Assert.Equal(4, store.List("u").Count);
        Assert.Contains(store.List("u"), i => i.Content == "每条不超过 20 个字");
        Assert.Equal(["m1", "m2", "m3", "m4"], store.List("u").Select(i => i.Id));   // Id 由应用分配，不重复
    }

    [Fact]
    public void RemoveOnlyRemovesTheNamedItemsAndIgnoresUnknownIds()
    {
        var store = NewMemory();
        store.Apply("u", Add((MemoryCategory.周报格式, "周报只分三段"), (MemoryCategory.工作信息, "我是报表组的"), (MemoryCategory.其他, "喜欢简短")), "d");

        var result = store.Apply("u", new MemoryChanges([], ["m1", "m99"]), "d");

        Assert.Equal(["m1"], result.Removed.Select(i => i.Id));
        Assert.Single(result.Ignored);
        Assert.Equal(["m2", "m3"], store.List("u").Select(i => i.Id));
    }

    [Fact]
    public void DuplicateOrEmptyAdditionsAreIgnoredAndChangedPreferenceReplacesTheOldOne()
    {
        var store = NewMemory();
        store.Apply("u", Add((MemoryCategory.周报格式, "每条不超过 20 个字")), "d");
        var again = store.Apply("u", Add((MemoryCategory.周报格式, "每条不超过 20 个字。"), (MemoryCategory.其他, "  ")), "d");
        Assert.Empty(again.Added);
        Assert.Equal(2, again.Ignored.Count);

        // 用户改了偏好：删旧的、加新的
        store.Apply("u", new MemoryChanges([new NewMemory(MemoryCategory.周报格式, "每条不超过 30 个字")], ["m1"]), "d");
        Assert.Equal(["每条不超过 30 个字"], store.List("u").Select(i => i.Content));
    }

    [Fact]
    public void MemoryIsInAFilePerUserAndSurvivesANewStoreObject()
    {
        var dir = Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N"));
        new MemoryStore(dir).Apply("jerry", Add((MemoryCategory.周报格式, "只分三段")), "d");
        new MemoryStore(dir).Apply("lina", Add((MemoryCategory.其他, "别的用户")), "d");

        var again = new MemoryStore(dir);
        Assert.Equal(["只分三段"], again.List("jerry").Select(i => i.Content));
        Assert.Equal(["别的用户"], again.List("lina").Select(i => i.Content));
        Assert.True(File.Exists(again.PathOf("jerry")));
    }

    [Fact]
    public async Task ExtractorAppliesOnlyWhatTheModelSaidAndKeepsTheRest()
    {
        var store = NewMemory();
        store.Apply("u", Add((MemoryCategory.周报格式, "周报只分三段"), (MemoryCategory.周报格式, "每条不超过 20 个字")), "d");
        // 模型只输出新增的一条，没提旧条目
        var client = new ScriptedClient(Step.Say("""{"add":[{"category":"周报格式","content":"风险每条最后用括号写负责人"}],"remove":[]}"""));

        var result = await new MemoryExtractor(client, store).ExtractAsync("u", [new ChatMessage(ChatRole.User, "风险那段每条最后写上负责人")], "2026-12-01");

        Assert.Single(result.Added);
        Assert.Equal(3, store.List("u").Count);
        // 已有记忆带着 id 交给了模型，让它能点名要删哪条
        Assert.Contains("\"m1\"", client.Requests[0][^1].Text);
    }

    [Fact]
    public async Task ForgetRequestRemovesByTheIdsTheModelNamesRegardlessOfCategory()
    {
        var store = NewMemory();
        // 第 11 期：模型常把周报偏好归到「工作信息」，按分类删就会漏——所以按 id 删
        store.Apply("u", Add((MemoryCategory.工作信息, "周报只分三段"), (MemoryCategory.周报格式, "每条不超过 20 个字"), (MemoryCategory.工作信息, "我是报表组的")), "d");
        var client = new ScriptedClient(Step.Say("""{"add":[],"remove":["m1","m2"]}"""));

        var result = await new MemoryExtractor(client, store).ForgetAsync("u", "周报格式的偏好都删掉吧", "2026-12-01");

        Assert.Equal(["m1", "m2"], result.Removed.Select(i => i.Id));
        Assert.Equal(["我是报表组的"], store.List("u").Select(i => i.Content));
    }

    [Fact]
    public async Task MemoryGoesIntoTheInstructionsOfANewSession()
    {
        var client = new ScriptedClient(Step.Say("好"));
        await using var t = await TestApp.CreateAsync(client);
        t.App.Memory.Apply(t.App.Options.UserId, Add((MemoryCategory.周报格式, "周报只分三段：完成、进行中、风险")), "d");

        await t.TurnAsync("new-session", "你好");

        var system = client.Requests[0][0].Text;
        Assert.Contains("# 关于这位用户的记忆", system);
        Assert.Contains("[周报格式] 周报只分三段：完成、进行中、风险", system);
    }

    // ------------------------------------------------------------------ 产物

    private static ArtifactStore NewArtifacts() => new(Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N")));

    [Fact]
    public void SameNameFromTwoRunsDoesNotOverwrite()
    {
        var store = NewArtifacts();
        var a = store.Save("run_a", "weekly.md", "APP-45", ["APP-45"]);
        var b = store.Save("run_b", "weekly.md", "OPS-10", ["OPS-10"]);

        Assert.NotEqual(a.Id, b.Id);
        Assert.Matches("^art_[0-9a-f]{8}$", a.Id);
        Assert.Equal("APP-45", store.Read(store.Find(a.Id)!));
        Assert.Equal("OPS-10", store.Read(store.Find(b.Id)!));
        Assert.Equal([a.Id], store.ByRun("run_a").Select(x => x.Id));
    }

    [Fact]
    public void ModelSuppliedDirectoriesAreDropped()
    {
        var store = NewArtifacts();
        foreach (var name in new[] { "../../etc/weekly.md", @"..\..\weekly.md", "reports/2026/weekly.md" })
        {
            var a = store.Save("run", name, "x", []);
            Assert.Equal("weekly.md", a.Name);
            Assert.StartsWith(Path.GetFullPath(Path.GetDirectoryName(Path.GetDirectoryName(store.PathOf(a)))!), Path.GetFullPath(store.PathOf(a)));
        }

        Assert.Equal("report.md", store.Save("run", "..", "x", []).Name);
    }

    [Fact]
    public void ChangedFileIsRefusedForReadAndDownload()
    {
        var store = NewArtifacts();
        var a = store.Save("run", "weekly.md", "APP-45 完成", []);
        var target = Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N"), "out");

        Assert.Equal(Path.Combine(target, "weekly.md"), store.Download(a, target));   // 没改过：能下载

        File.WriteAllText(store.PathOf(a), "改过了");
        Assert.Throws<ArtifactIntegrityException>(() => store.Read(a));
        Assert.Throws<ArtifactIntegrityException>(() => store.Download(a, Path.Combine(target, "again")));
        Assert.False(Directory.Exists(Path.Combine(target, "again")));   // 拒绝时不留下文件

        File.Delete(store.PathOf(a));
        Assert.Throws<ArtifactIntegrityException>(() => store.Read(a));
    }

    [Fact]
    public void RecordsRunSizeHashTimeAndSortedDistinctSources()
    {
        var store = NewArtifacts();
        var a = store.Save("run_x", "weekly.md", "你好", ["APP-45", "APP-41", "APP-45"]);
        var found = store.Find(a.Id)!;

        Assert.Equal("run_x", found.RunId);
        Assert.Equal(6, found.Size);   // UTF-8：两个汉字 6 字节
        Assert.Equal(64, found.Sha256.Length);
        Assert.Equal(["APP-41", "APP-45"], found.Sources);
        Assert.True((DateTimeOffset.Now - found.CreatedAt).TotalMinutes < 1);
        Assert.Equal("text/markdown", found.MediaType);
    }

    [Fact]
    public async Task SourcesAreRecordedByTheAppInTheLoopNotBySayingSo()
    {
        var client = new ScriptedClient(
            Step.Call("get_ticket", new { id = "APP-42" }, "c1"),
            Step.Call("save_report", new { name = "../weekly.md", content = "# 周报\nAPP-42 阻塞。参考了 APP-99（模型自己编的）。" }, "c2"),
            Step.Say("已保存。"));
        await using var t = await TestApp.CreateAsync(client);

        var events = await t.TurnAsync("s1", "写周报并保存");

        var runId = events[0].RunId;
        var done = events[^1];
        var id = Assert.Single(done.Data.GetProperty("artifacts").EnumerateArray()).GetString()!;
        var artifact = t.App.Artifacts.Find(id)!;
        Assert.Equal(runId, artifact.RunId);                     // 登记的是这次 Run
        Assert.Equal("weekly.md", artifact.Name);                // 目录部分去掉了
        Assert.Contains("APP-42", artifact.Sources);              // 工具真的回过的工单
        Assert.Contains(artifact.Sources, s => s.StartsWith("get_ticket"));
        Assert.DoesNotContain("APP-99", artifact.Sources);       // 模型自己说的不算
        Assert.DoesNotContain(artifact.Sources, s => s.Contains("save_report"));
        Assert.Contains("APP-99", t.App.Artifacts.Read(artifact));   // 内容照存，来源只认应用记的
    }
}
