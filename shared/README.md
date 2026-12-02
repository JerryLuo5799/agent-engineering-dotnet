# shared

所有期共用的基础设施，只有一份，改一次全系列生效。

| 项目 | 内容 |
|---|---|
| `SampleData` | SQLite 工单库（含 APP-42 及其依赖）、会议纪要（两版上线日期冲突）、多版本制度文档、发布记录、Excel 工单表、几十个干扰工具定义 |
| `FakeTicketApi` | 读取同一份样例数据的假工单 API |
| `ModelClient` | 读取 `model.settings.json`，创建 OpenAI 兼容端点的 `IChatClient`；可选地存档原始 HTTP 请求体和响应体 |
| `Replay` | 固定回包：`ReplayHandler` 按顺序返回录下的模型 HTTP 响应体，交给 `ChatClientFactory.Create(..., innerHandler)`，模型一侧固定、应用一侧照常运行（第 03 期起） |
| `RunLog` | Run 记录与运行事件格式（Run ID、事件序号、工具调用、Token 用量） |

修改公共库后必须跑完 `tests/` 下全部测试。
