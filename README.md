# Agent 工程实战（.NET 实现）

视频系列「Agent 工程实战」的 Demo 代码。系列讲 Agent 工程：Agent 怎么做决定、怎么用工具、怎么管理上下文和知识、怎么可靠运行、怎么评测和运维。Demo 用 C# 实现，以「项目周报助手」贯穿全系列。

## 目录

```
shared/     所有期共用的样例数据、假工单 API、固定回包、Run 记录
episodes/   每期一个独立的小解决方案（epNN-<短名>）
app/        周报助手完整版，阶段性里程碑时更新并打 tag
tests/      各期的业务断言
```

## 环境

- .NET 10 SDK（见 `global.json`）
- 包版本集中在 `Directory.Packages.props`

```
dotnet build AgentEngineering.slnx
```

## 配置模型端点

需要调用模型的 Demo 统一读取仓库根目录的 `model.settings.json`。这个文件已在 `.gitignore` 中，不会进入版本管理。

1. 把模板 `model.settings.example.json` 复制为 `model.settings.json`。
2. 填写三个字段：

| 字段 | 含义 | 示例 |
|---|---|---|
| `Endpoint` | OpenAI 兼容端点的基地址 | `https://api.openai.com/v1`；Azure OpenAI 用 `https://<资源名>.openai.azure.com/openai/v1/` |
| `ApiKey` | 该端点的密钥 | |
| `Model` | 模型名；Azure OpenAI 填部署名 | `gpt-4.1-mini` |

模型必须支持工具调用（function calling）。各期 Demo 会把原始 HTTP 请求体和响应体存到 `runs/<runId>/`（不含请求头，不会写入密钥），`runs/` 和样例数据库 `.data/` 同样不进版本管理。
