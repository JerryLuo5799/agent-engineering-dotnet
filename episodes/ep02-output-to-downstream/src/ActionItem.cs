using System.ComponentModel;

namespace AgentEngineering.Ep02.OutputToDownstream;

/// <summary>从会议纪要里抽出的一条待办。下游（待办表、提醒邮件）只认这个类型。</summary>
public sealed record ActionItem(
    [property: Description("要做的事，一句话")] string Title,
    [property: Description("负责人姓名，照纪要原文填写")] string Assignee,
    [property: Description("截止日期")] DateOnly DueDate,
    [property: Description("关联的工单编号，例如 APP-42；没有就填 null")] string? Ticket);

/// <summary>一次抽取的结果。Schema 约束要求顶层是对象，所以把列表包一层。</summary>
public sealed record MeetingActions(List<ActionItem> Items);
