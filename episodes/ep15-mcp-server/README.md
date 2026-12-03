# 第 15 期：工具什么时候该做成独立服务？

同一份只读工单查询（`src/Tickets/TicketQueries.cs`：`get_ticket`、`list_tickets_updated`），两种接法：

| 方式 | 说明 |
|---|---|
| `inproc` | 进程内工具：`AIFunctionFactory.Create` 直接包装方法 |
| `mcp` | 本地 MCP Server（`src/TicketMcpServer`，stdio）：Agent 用 `StdioClientTransport` 启动它的进程，握手、`ListToolsAsync`，返回的工具直接交给模型 |
| `mcp-tuned` | 同 `mcp`，但 Server 加 `--relaxed-json`（中文不转义），客户端用 `TextResultTool` 只把回包文本交给模型 |

工具名、描述、参数说明都是 `TicketQueries` 里的常量，两边共用。

问题：「APP-42 现在什么状态？它依赖的工单进展怎样？」答对 = 回答里有「阻塞」「APP-38」「OPS-7」「进行中」，没有「已解决 / 已关闭 / 已完成」（`src/Agent/Grader.cs`）。单次工具调用超时 5 秒。

故障注入（`src/Tickets/Fault.cs`，只用于演示）：`crash-after:N`（第 N+1 次调用时所在进程退出）、`hang`（不返回）、`throw`（抛异常）。MCP 方式下 Server 进程退出时，Agent 重启 Server 并重试同一个调用（重启后不再注入故障）。

## 运行

```
cd episodes/ep15-mcp-server
dotnet build ep15-mcp-server.slnx
dotnet run --project src/Agent --no-build -- tools                      # 工具发现，和进程内定义比较
dotnet run --project src/Agent --no-build -- bench 200                  # 不调用模型：启动开销和单次调用耗时
dotnet run --project src/Agent --no-build -- run <inproc|mcp|mcp-tuned> [crash-after:1|hang|throw]
dotnet run --project src/Agent --no-build -- matrix 5
```

MCP Server 要先构建（Agent 按同一配置去 `src/TicketMcpServer/bin/<配置>/net10.0/` 找它）。每次运行的实际请求存在 `runs/<run>/`。

确定性断言在 `tests/AgentEngineering.Tests.Ep15`（9 个用例，会启动 Server 进程）：工具定义一致、默认回包是带转义的内容块、调整后回包和进程内一样是 JSON、Server 崩溃后客户端能发现且可以重启、检查器。

## 实测（mimo-v2.6-flash，ModelContextProtocol 2.4.0，Windows，2026-12-04）

**工具发现**：Server ticket-server 1.0.0，协议 2025-11-25；两个工具的名字、描述、参数 Schema 和进程内一致；每次请求里 tools 字段的哈希三种方式相同（8A247323）。

**开销**（`bench 200`，机器空闲时，不调用模型）：

- 启动 Server + 握手 + 列工具：485、394、391、406、388 ms。
- `get_ticket APP-42` × 200：进程内中位数 0.23 ms（P95 0.30），MCP 0.64 ms（P95 0.79）。一次 Run 全程 12–14 秒，几乎都是模型时间。

**结果**（`matrix 5`，中位数）：

| 方式 | 答对 | 工具调用 | 输入 token | 启动 Server | 全程 |
|---|---|---|---|---|---|
| inproc | 5/5 | 3 | 1588 | 0 ms | 12075 ms |
| mcp | 5/5 | 3 | 1834 | 367 ms | 14464 ms |
| mcp-tuned | 5/5 | 3 | 1475 | 383 ms | 13044 ms |

- 默认 MCP 多出约 15% 的输入 token：模型读到的是 `{"$type":"text","text":"{\"id\":…\"status\":\"\\u963B\\u585E\"…}"}`——外面一层内容块，里面的 JSON 被转成字符串，中文全转义。调整后反而比进程内少，因为进程内的回包是带缩进的 JSON。

**故障**（单次）：

- 崩溃：进程内 → 整个 Agent 退出（退出码 3），没有回答；MCP → Agent 约 30 ms 后发现 `ClientTransportClosedException`，重启 Server 后重试成功，答对。
- 卡住：两边都在 5 秒超时后放弃，模型说明没查到。进程内卡住的线程停不下来；MCP 的 Server 进程可以单独结束。
- 抛异常：MCP SDK 返回带 isError 的结果，模型只看到「An error occurred invoking 'get_ticket'.」，真实原因只在 Server 的 stderr；模型说明没查到，没有编造。
