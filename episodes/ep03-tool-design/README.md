# 第 03 期：如何设计一个模型容易调用的工具？

同一个问题「上周新建的 P1 工单里，哪些还没关闭？」，同一个手写工具循环，两种工具定义：

| 命令 | 工具 | 参数 | 返回 |
|---|---|---|---|
| `generic` | `query_database`：通用查询，模型自己写 SQL | `sql: string` | 原始的列名 + 行 |
| `business` | `find_open_tickets` + `get_ticket`：按业务能力拆分 | `priority: P1/P2/P3`、`week: this_week/last_week`（枚举） | 本次查询的日期范围、哪些状态算没关闭、工单列表 |

「上周」换算成哪几天、哪些状态算「没关闭」，在 `business` 里由应用决定（`BusinessTools.cs`），在 `generic` 里只能靠模型猜。团队约定：已解决 = 已修复、等待验证，不算没关闭的待跟进工单。

## 运行

先按仓库根目录 README 配置 `model.settings.json`。

```
cd episodes/ep03-tool-design
dotnet run --project src -- reset            # 按样例数据重建工单库
dotnet run --project src -- generic          # 通用查询
dotnet run --project src -- business         # 按业务能力拆分
dotnet run --project src -- generic 10       # 重复 10 次，打印每次的工具调用和是否通过
dotnet run --project src -- replay <runId>   # 用那次 Run 录下的模型回复（固定回包）重放，工具照常执行
```

「今天」固定为 2026-12-03（`Program.cs`），上周 = 2026-11-23 ~ 2026-11-29。

## 验证

通过条件：回答第一行列出的工单编号，正好等于应用按业务定义算出的标准答案 APP-42、APP-46、OPS-7（`Verifier.cs`，不经过模型，也不经过被比较的工具）。

样例数据里上周新建的 P1 工单有 5 张：APP-42 阻塞、OPS-10 已关闭、APP-45 已解决、OPS-7 进行中、APP-46 待处理（周日 21:40 新建）。

确定性的业务断言在 `tests/AgentEngineering.Tests.Ep03`，不调用模型：`dotnet test tests/AgentEngineering.Tests.Ep03`。

## 实测（mimo-v2.6-flash，2026-12-03）

| 数据 | 工具 | 次数 | 通过 | 平均工具调用 | 平均输入 / 输出 Token |
|---|---|---|---|---|---|
| 没有 APP-45 | `generic` | 11 | 11（回答都列对了 3 张，人工核对） | 1.5 | 1249 / 382 |
| 没有 APP-45 | `business` | 11 | 11 | 1.0 | 995 / 166 |
| 有 APP-45（已解决） | `generic` | 11 | 0（11 次都把 APP-45 算作没关闭） | 1.9 | 1390 / 497 |
| 有 APP-45（已解决） | `business` | 11 | 11 | 1.0 | 1048 / 181 |

- `generic` 的 SQL 每次都不一样（22 次运行共 38 条语句，31 种写法）；第一条 SQL 猜英文状态值 `'closed'` 的有 9 次，中途再查一次状态有哪些取值的有 9 次。
- 把 APP-45 算作没关闭，字面上说得通（「已解决」确实不是「已关闭」），但和团队约定不一致；这条约定写在业务工具里，模型不用猜。

前两行是样例数据加入 APP-45 之前、回答还没要求「第一行只写编号」时跑的；当前代码和数据对应后两行。

样本很小，只说明这些情况会发生，不代表比例，也不代表其他模型。
