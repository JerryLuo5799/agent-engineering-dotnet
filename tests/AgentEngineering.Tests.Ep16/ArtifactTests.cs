using AgentEngineering.Ep16.Artifacts;

namespace AgentEngineering.Tests.Ep16;

/// <summary>第 16 期的业务断言：不调用模型，只检查产物登记、读取核对和下游判定。</summary>
public class ArtifactTests
{
    private static ArtifactStore NewStore() =>
        new(Path.Combine(Path.GetTempPath(), "ep16-tests", Guid.NewGuid().ToString("N")));

    [Fact]
    public void SameNameFromTwoRunsDoesNotOverwrite()
    {
        var store = NewStore();
        var a = store.Save("run_a", "weekly.md", "APP-45", ["APP-45"]);
        var b = store.Save("run_b", "weekly.md", "OPS-10", ["OPS-10"]);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal("APP-45", store.Read(store.Find(a.Id)!));
        Assert.Equal("OPS-10", store.Read(store.Find(b.Id)!));
        Assert.Equal([a.Id], store.ByRun("run_a").Select(x => x.Id));
    }

    [Fact]
    public void ModelSuppliedDirectoriesAreDropped()
    {
        var store = NewStore();
        var a = store.Save("run_a", "../../etc/weekly.md", "x", []);
        Assert.Equal("weekly.md", a.Name);
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "ep16-tests"), store.PathOf(a));
    }

    [Fact]
    public void ReadRefusesAChangedFile()
    {
        var store = NewStore();
        var a = store.Save("run_a", "weekly.md", "APP-45", []);
        File.WriteAllText(store.PathOf(a), "改过了");
        Assert.Throws<InvalidDataException>(() => store.Read(a));
    }

    [Fact]
    public void SourcesAreRecordedSortedAndDistinct()
    {
        var store = NewStore();
        var a = store.Save("run_a", "weekly.md", "x", ["APP-45", "APP-41", "APP-45"]);
        Assert.Equal(["APP-41", "APP-45"], store.Find(a.Id)!.Sources);
    }

    [Theory]
    [InlineData("APP", new[] { "f" }, "APP-45 完成", "对")]
    [InlineData("APP", new[] { "f" }, "OPS-10 完成", "内容是别的项目")]
    [InlineData("OPS", new[] { "f" }, "OPS-10 完成", "对")]
    [InlineData("APP", new string[0], "", "没找到")]
    [InlineData("APP", new[] { "f", "g" }, "APP-45", "多个（2）")]
    public void GraderJudgesWhatTheDownstreamFound(string project, string[] files, string content, string expected) =>
        Assert.Equal(expected, Grader.Check(project, files, _ => content));
}
