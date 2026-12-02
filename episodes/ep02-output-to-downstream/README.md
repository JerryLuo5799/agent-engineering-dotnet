# 第 02 期：模型的输出什么时候可以交给下游？

从一份周会纪要里抽出待办，写进待办表（下游）。纪要是语音转写整理的，「陈晨」被转成了「陈辰」：格式完全合法，但项目里没有这个人。

同一份纪要，三道关，看每道关能拦住什么：

| 命令 | 做法 | 管什么 | 交给下游的 |
|---|---|---|---|
| `prompt` | 提示词约定 JSON 格式，应用自己反序列化 | 只是请求，模型可以不照做 | 能解析的全部 |
| `schema` | 把 `MeetingActions` 的 JSON Schema 随请求发给模型（`GetResponseAsync<T>()`） | 格式：字段、类型、必填 | 能反序列化的全部 |
| `validate` | `schema` + 应用层业务校验 | 内容：负责人是不是项目成员、截止日期、关联工单是否存在 | 只有通过校验的；不通过的拦下并给出原因 |

业务规则在 `BusinessValidator.cs`，只依赖应用自己的数据（`shared/SampleData` 的成员名单和工单库）。

## 运行

先按仓库根目录 README 配置 `model.settings.json`。

```
cd episodes/ep02-output-to-downstream
dotnet run --project src -- reset          # 按样例数据重建工单库（含成员名单）
dotnet run --project src -- minutes        # 看输入：2026-11-27 周会纪要
dotnet run --project src -- prompt         # 做法一
dotnet run --project src -- schema         # 做法二
dotnet run --project src -- validate       # 做法三
dotnet run --project src -- prompt 10      # 重复 10 次，只打印每次一行和汇总
dotnet run --project src -- validate 10
```

## 输出

- 控制台：Run 事件、抽到的待办、业务校验结果、写入待办表的条数。
- 待办表：工单库 `.data/tickets.db` 的 `action_items` 表，每次单次运行前清空，表里就是这一次交给下游的东西。
- `runs/<runId>/`：`events.jsonl`（含 `output.parse`、`validation.reject`、`downstream.write` 事件）和原始 HTTP 请求体、响应体。

## 验证

通过条件：写进待办表的每一条都通过业务校验；被拦下的每一条都带着原因。

- `prompt`、`schema` 没有业务校验，模型照抄「陈辰」时，它会原样进入待办表。
- `validate` 预期拦下「陈辰」那条，原因是「不在项目成员名单中，是不是『陈晨』？」。
- 模型的输出每次不同：有时会自己把「陈辰」改成「陈晨」，有时把两个工单号写进一个字段。重复运行看分布。

确定性的业务断言在 `tests/AgentEngineering.Tests.Ep02`，不调用模型：`dotnet test tests/AgentEngineering.Tests.Ep02`。

## 实测（mimo-v2.6-flash，2026-12-03）

统计当天全部运行（单次运行和 `10` 次重复运行都算）的模型原始回复：

| 做法 | 运行次数 | 能反序列化 | 负责人 |
|---|---|---|---|
| `prompt` | 22 | 21（失败的 1 次：回复包在 ``` 代码块里） | 21 次都照抄「陈辰」 |
| `schema` / `validate` | 31 | 31 | 15 次「陈辰」，16 次模型自行改成「陈晨」；另有 1 次把 `APP-42 / OPS-7` 写进同一个 ticket 字段 |

`validate` 每次都拦下了「陈辰」和挤在一起的工单号。样本很小，只说明这些情况会发生，不代表比例，也不代表其他模型。
