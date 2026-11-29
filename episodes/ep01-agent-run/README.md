# 第 01 期：一次 Agent Run 到底发生了什么？

同一个问题「APP-42 现在是什么状态？」，用三种做法回答，对比哪些决定交给模型、哪些由应用执行：

| 命令 | 做法 | 谁决定查什么 | 谁执行查询 |
|---|---|---|---|
| `ask` | 直接问模型 | 没人查 | — |
| `fixed` | 应用固定先查数据，再交给模型 | 应用（代码里写死） | 应用 |
| `agent` | 模型决定是否调用工具 | 模型 | 应用 |

`agent` 用手写循环展示一次 Run 的每一步：请求模型 → 模型提出工具调用 → 应用执行工具 → 回包追加进对话 → 再次请求模型 → 最终回答。

## 运行

先按仓库根目录 README 配置 `model.settings.json`。

```
cd episodes/ep01-agent-run
dotnet run --project src -- reset                     # 按样例数据重建工单库
dotnet run --project src -- ask                       # 做法一
dotnet run --project src -- fixed                     # 做法二
dotnet run --project src -- agent                     # 做法三
dotnet run --project src -- agent "你好，你能做什么？"   # 模型也可以决定不调用工具
dotnet run --project src -- set-status APP-42 进行中   # 模拟有人改了工单
dotnet run --project src -- agent                     # 回答跟着实时数据变
```

## 输出

- 控制台：按序号列出本次 Run 的事件，以及最终回答和验证结果。
- `runs/<runId>/events.jsonl`：Run 记录，每行一个事件（Run ID、序号、时间、类型、数据）。
- `runs/<runId>/http-NN-request.json` / `http-NN-response.json`：发给模型的原始请求体和模型的原始响应体。

## 验证

通过条件：回答里提到的工单状态，能在本次 Run 记录里找到出处（`tool.result` 或 `app.query` 事件），并且和数据库当前状态一致。

- `ask` 没有任何数据回包，预期不通过。
- `fixed` 和 `agent` 预期通过；用 `set-status` 改状态后再跑，回答应跟着变。

模型的回答措辞每次可能不同；验证只看状态值和出处，不比对原文。
