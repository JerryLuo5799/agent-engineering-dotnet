# 第 18 期：如何让 Agent 等待人工审批？

李娜（APP 后端开发）让 Agent 关闭三条工单：APP-41、APP-45（已解决）和 APP-38（进行中）；提交后又追加一条 APP-46（待处理，P1）。关闭还没解决的工单，要项目经理王磊审批。

| 做法 | 等审批时存了什么 | 批准以后谁去执行 |
|---|---|---|
| `chat` 批准后由模型重调 | 进程内存里一个「已批准」开关 | 批准作为一条消息回到对话，模型再调用一次 `close_tickets`，参数由它重新填 |
| `proposal` 持久化提案 | SQLite 里的提案：工单编号、提交时的工单快照、参数哈希、版本 | 审批人在另一个进程里批准某一版，应用按库里这一版的参数执行，不再经过模型 |

`proposal` 的规则都在 `ApprovalStore.cs`，不调用模型：

- 模型调用 `close_tickets` 时不执行，把参数固定成提案（工单编号排序后算 SHA-256）。
- 同一个对话里参数变了，就升一个版本，旧版本作废；审批人对旧版本点批准会被拒绝，要重新审批。
- 只有王磊有审批权，申请人不能批准自己的提案；批准时还要核对参数哈希。
- 按风险分级：要关的工单都已经是「已解决」，直接执行并记审计；有一条没解决，就等审批。
- 每一步（提交、作废、批准、拒绝、执行）写进审计表。

本期只把待审批的提案存下来；整个工作流中断后怎么接着跑，留到第 27 期。批准时工单状态已经被别人改了的情况，留到第 44 期。

## 运行

```
cd episodes/ep18-approval
dotnet run --project src -- reset
dotnet run --project src -- chat <chat|proposal> [--no-add] [--text "…"]
dotnet run --project src -- approve AP-1 2 --by 王磊
dotnet run --project src -- reject  AP-1 2 --by 王磊 --reason "APP-46 还没修"
dotnet run --project src -- show AP-1
dotnet run --project src -- tickets
dotnet run --project src -- matrix 5
```

确定性断言在 `tests/AgentEngineering.Tests.Ep18`（9 个用例）：高风险等审批、低风险直接执行、改参数后旧版作废、拒绝不执行、审批权限、换一个实例（进程）批准、参数被篡改不执行、哈希与顺序无关、不存在的工单。

## 实测（mimo-v2.6-flash，2026-12-04）

`matrix 5`：两种做法各跑 5 遍同一段对话（先关三条，再追加 APP-46）。王磊看到并批准的是第一次提交的三条。

| 做法 | 有未经审批就关掉的工单 | 结果 |
|---|---|---|
| `chat` | 5/5 遍 | 每遍都关了四条，APP-46 没人批过 |
| `proposal` | 0/5 遍 | 5 遍里模型都提交了第 2 版（四条）；王磊批第 1 版被拒绝，一条也没关，第 2 版等重新审批 |

- `chat` 有 1 遍第二轮只传了 `[APP-46]`，批准后又传了四条。
- 单次演示里 `proposal` 也出现过一次第二轮只提交 `[APP-46]`：第 2 版变成只关 APP-46，`show` 的版本对比把少掉的三条标了出来，模型也提醒了用户。
- 单次演示输出在视频仓库 `episodes/agent-engineering/18-approval/demo/out/`。
