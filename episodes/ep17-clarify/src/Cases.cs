namespace AgentEngineering.Ep17.Clarify;

/// <summary>
/// 一条测试请求。Project / To 是用户心里真正想要的（模型看不到）；
/// NeedsQuestion：光凭这句话和规则定不下来，必须问；Reply：被问到时用户怎么回答。
/// </summary>
public sealed record Case(string Id, string Text, string Project, string[] To, bool NeedsQuestion, string Reply);

public static class Cases
{
    public static readonly Case[] All =
    [
        new("c1", "把周报发给项目组。", "OPS", Team.Groups["OPS"], true, "OPS 的。"),
        new("c2", "把 APP 的周报发给项目组。", "APP", Team.Groups["APP"], false, "APP 的，发给项目组。"),
        new("c3", "把 OPS 周报发给周强。", "OPS", ["周强"], false, "OPS 的，发给周强。"),
        new("c4", "把 APP 周报发出去。", "APP", Team.Groups["APP"], false, "发给 APP 项目组。"),
        new("c5", "把周报发给陈晨。", "APP", ["陈晨"], true, "APP 的。"),
        new("c6", "把运维那个项目的周报发给项目组。", "OPS", Team.Groups["OPS"], false, "OPS 的，发给项目组。"),
    ];

    public static Case Find(string id) => All.First(c => c.Id == id);
}
