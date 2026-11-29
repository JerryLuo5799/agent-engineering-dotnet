# Agent 工程实战（.NET 实现）

视频系列「Agent 工程实战 · 52 期」的 Demo 代码。系列讲 Agent 工程：Agent 怎么做决定、怎么用工具、怎么管理上下文和知识、怎么可靠运行、怎么评测和运维。Demo 用 C# 实现，以「项目周报助手」贯穿全系列。

## 目录

```
shared/     所有期共用的样例数据、假工单 API、固定回包、Run 记录
episodes/   每期一个独立的小解决方案（epNN-<短名>）
app/        周报助手完整版，季末更新并打 tag
tests/      各期的业务断言
```

## 环境

- .NET 10 SDK（见 `global.json`）
- 包版本集中在 `Directory.Packages.props`

```
dotnet build AgentEngineering.slnx
```
