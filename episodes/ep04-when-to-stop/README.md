# 第 04 期：多步工具调用什么时候该停？

问题「哪个任务延期风险最大？」要顺着依赖一张张查工单，天然是多步调用。同一个问题，三种循环方式：

| 命令 | 做法 | 停止条件在哪 |
|---|---|---|
| `single` | 只给一轮工具：模型要的工具执行一次，然后不带工具让它回答 | 写死只有一轮 |
| `loop` | 手写循环（`Runner.LoopAsync` + `StopPolicy`） | 应用：模型给出回答 / 模型调用次数 / Token 预算 / 重复调用没有进展；停下后不带工具让模型收尾，Run 记录写明原因 |
| `framework` | 框架托管循环：`ChatClientBuilder.UseFunctionInvocation()`，`MaximumIterationsPerRequest` | 框架里面：返回的结果里没有停止原因 |

两个工具：`list_open_tickets`（没关闭的工单，不含依赖）、`get_ticket`（详情 + 依赖的工单编号）。

## 运行

先按仓库根目录 README 配置 `model.settings.json`。

```
cd episodes/ep04-when-to-stop
dotnet run --project src -- reset
dotnet run --project src -- single
dotnet run --project src -- loop              # 预算：8 次模型调用（最后 1 次留给收尾）、20000 Token
dotnet run --project src -- loop 3            # 模型调用上限 3 次
dotnet run --project src -- loop 8 1200       # Token 预算 1200
dotnet run --project src -- stuck             # 构造的固定回包：模型反复要同一张工单（fixtures/stuck）
dotnet run --project src -- framework         # MaximumIterationsPerRequest = 40（默认值）
dotnet run --project src -- framework 2
dotnet run --project src -- repeat loop 10    # 重复 N 次，每次一行
```

「今天」固定为 2026-12-03。

## 验证

通过条件（`Verifier.cs`）：Run 记录写明停止原因；模型调用次数不超过预算；回答第一行是「风险最大：工单编号」；回答里提到的每个工单编号都在某次工具回包里出现过。

确定性断言在 `tests/AgentEngineering.Tests.Ep04`（不调用模型，「没有进展」用固定回包跑完整个循环）：`dotnet test tests/AgentEngineering.Tests.Ep04`。

## 实测（mimo-v2.6-flash，2026-12-03）

| 做法 | 次数 | 通过 | 说明 |
|---|---|---|---|
| `single` | 11（单次 1 + 重复 10） | 1 | 10 次第二轮没有工具可用，模型把想做的调用写成了 `<tool_call>…` 文字当回答，有的还用了不存在的工具名（`get_ticket_details`、`get_dependencies`） |
| `loop` | 11 | 11 | 都是「模型给出最终回答」停下，模型调用 3 次，工具调用 3–8 次 |
| `framework` | 11 | 11 | 和 `loop` 一样 3 次请求；返回结果里没有停止原因 |

- `loop 3`：第 2 轮后停在「达到模型调用上限」，收尾回答里写明「未能核对 APP-38、OPS-7 等工单是否有更深层的依赖」。
- `loop 8 1200`：第 2 轮后停在「达到 Token 预算」。预算是在每次请求之前检查的，一次请求用多少事先不知道，所以最终用量（2,695）会超过预算；需要硬上限时要给收尾留余量。
- `framework 2`：框架同样请求了 3 次并给出回答。翻原始请求才看得出：第 3 次请求没带工具，是到了轮数上限、框架让模型收尾（Microsoft.Extensions.AI 10.11.1 的行为）。从返回值看，它和正常结束的 `framework` 一模一样。

样本很小，只说明这些情况会发生，不代表比例，也不代表其他模型。
