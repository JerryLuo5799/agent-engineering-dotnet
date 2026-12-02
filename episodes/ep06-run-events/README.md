# 第 06 期：如何实时展示 Agent 的运行过程？

同一个问题「汇总本周的阻塞项」、同一个流式手写循环（`StreamingAgent`），三种交给页面的方式：

| 接口 | 做法 | 页面在等的时候看到什么 |
|---|---|---|
| `GET /api/whole` | 整段返回：Run 跑完才回一个 JSON | 什么都没有，直到全部结束 |
| `GET /api/text` | 文本流式（SSE）：只推文字增量 | 工具在跑、模型在想的时候什么都没有；最后一轮回答开始后才有字 |
| `GET /api/events` | 类型化运行事件（SSE）：按同一个 Run ID 推 `run.started`、`model.started`、`tool.started`、`tool.completed`、`text.delta`、`run.completed` / `run.failed` | 每一步都能显示：第几次请求模型、正在查哪个工具、查到了什么、文字增量 |

- 事件格式：`AgentEvent(RunId, Seq, AtMs, Type, Data)`；同一次 Run 的 RunId 相同、Seq 从 1 连续递增。SSE 的 `event:` 是 Type，`id:` 是 Seq。
- 服务端用 .NET 10 的 `TypedResults.ServerSentEvents`；页面 `src/wwwroot/index.html` 用原生 JS 的 `EventSource`，三种方式并排同时提问。
- 工具状态只推一句摘要（「1 张：APP-42」），不把整个回包推给浏览器。

## 运行

```
cd episodes/ep06-run-events
dotnet run --project src             # 打开 http://127.0.0.1:5056
dotnet run --project src -- probe 5  # 站在页面的角度计时：三个接口各请求 5 轮
```

## 验证

- `probe` 核对事件流：Run ID 一致、序号连续、每个 `tool.started` 都有对应的 `tool.completed`、文字增量拼起来等于 `run.completed` 里的回答、最后一个事件是 `run.completed`。
- 确定性断言在 `tests/AgentEngineering.Tests.Ep06`（写死的流式回复，不调用模型）。

## 实测（mimo-v2.6-flash，2026-12-03，5 轮，毫秒，中位数（最小–最大））

| 接口 | 第一次有东西可看 | 第一次有实质内容（文字或工具状态） | 最长空白 | 全部结束 |
|---|---|---|---|---|
| whole | 11,340（10,060–14,001） | 同左 | 同左 | 11,342（10,060–14,001） |
| text | 8,451（4,485–19,136） | 同左 | 同左 | 11,030（6,772–21,589） |
| events | 2（1–5） | 1,499（1,008–1,737） | 3,665（1,845–5,759） | 9,856（6,327–10,475） |

- 15 次全部核对通过。
- 三种方式做的事一样（每次 3–4 次模型请求、2–4 次工具调用），总时长差不多，差别来自每次运行本身的波动；不是事件流让 Agent 变快了，而是等待的时候页面一直有东西可看。
- 工具本身很快（本地 SQLite，1 ms 左右），等待几乎都花在模型请求上。
- 每种方式是独立的一次运行，模型可能多查或少查几次，所以单次数字波动很大；样本很小，只说明量级。
