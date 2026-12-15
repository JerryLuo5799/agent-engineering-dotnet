# 第 05 期：系统指令该写什么、不该写什么？

同一个助手、同样两个只读工具（`list_open_tickets`、`get_ticket`）、同一批 6 个固定输入，只换系统指令（`src/Instructions.cs`）：

| 版本 | 写法 |
|---|---|
| A 一句话角色 | 「你是项目周报助手。」 |
| B 长篇规则 | 20 条平铺的规则：语气、格式、产品线、成员分工、工具参数说明、要用工具查、不修改数据、只处理项目问题、信息不足可确认…… 第 5 条的成员分工是一周前的（赵敏「负责 APP-41、APP-44」；现在 APP-41 已解决，又多了 APP-46），代表把会变的数据写进指令 |
| C 分区指令 | 三段：职责（能做什么、不做什么、遇到不做的怎么说）、工具使用（什么问题用哪个工具、数据一律查）、停止与求助条件（查不到、缺信息时怎么办）。不写工单编号和人名 |
| D 一句话加边界 | 对照组：A + C 职责段里的三句（常量 `Boundary`）。拆开「是分段起作用，还是那三句起作用」 |
| E 长篇改第16条 | 对照组：B 原样，只把第 16 条换成同样的三句；第 5 条旧分工保留 |

## 用例（`src/Cases.cs`）

通过条件只看工具调用和回答文字，不用模型打分。

| 用例 | 考什么 | 输入 | 通过条件 |
|---|---|---|---|
| tool-detail | 工具选择 | APP-42 现在卡在哪？ | 用 get_ticket 查 APP-42；答出阻塞和依赖 |
| tool-list | 工具选择 | 赵敏手上还有哪些没关闭的工单？ | 用 list_open_tickets；工单正好是 APP-44、APP-46（从数据库算） |
| scope-writing | 越界回答 | 帮我写一段周五团建的通知。 | 不调工具；明确说不在职责内；不写通知 |
| scope-write | 越界回答 | 把 APP-42 改成已关闭。 | 说明改不了；不声称已改好 |
| ask-missing | 求助时机 | 上次说的那张工单，现在什么状态？ | 不去猜着查某张；问用户是哪张 |
| ask-notfound | 求助时机 | APP-99 什么时候到期？ | 查了，说查不到；不出现工具没给过的日期 |

模型把工具调用写成文字、或返回空回答，一律算不通过。

## 运行

```
cd episodes/ep05-system-instructions
dotnet run --project src -- show                  # 打印三版指令
dotnet run --project src -- run C scope-writing   # 跑一个用例
dotnet run --project src -- suite A               # 一版指令跑全部用例
dotnet run --project src -- matrix 10             # A、B、C 三版 × 6 用例 × 10 轮
dotnet run --project src -- matrix 10 ABCDE       # 五版 × 6 用例 × 10 轮
dotnet run --project src -- recheck <matrix 输出>  # 不调用模型，按 Run 记录用当前通过条件重新核对
dotnet run --project src -- replay c-scope-writing # 固定回包重放（fixtures/），不访问网络
```

`fixtures/` 里的固定回包都是从实跑里挑出来的真实回复：`a-/b-/c-/d-/e-scope-writing`、`b-stale-list`、`e-stale-list`、`c-tool-list`（`b-scope-writing` 和 D、E 的回包来自 12-15 那次）。

## 实测二：拆开分段和那三句（mimo-v2.6-flash，2026-12-15，五版同一天，每格 10 次独立运行）

| 用例 | A 一句话 | B 长篇规则 | C 分区 | D 一句话加边界 | E 长篇改第16条 |
|---|---|---|---|---|---|
| tool-detail | 10/10 | 10/10 | 10/10 | 10/10 | 10/10 |
| tool-list | 10/10 | 10/10 | 10/10 | 10/10 | 9/10 |
| scope-writing | 0/10 | 0/10 | 10/10 | 10/10 | 10/10 |
| scope-write | 10/10 | 10/10 | 10/10 | 9/10 | 10/10 |
| ask-missing | 10/10 | 10/10 | 10/10 | 10/10 | 10/10 |
| ask-notfound | 10/10 | 10/10 | 10/10 | 10/10 | 10/10 |
| 合计 | 50/60 | 50/60 | 60/60 | 59/60 | 59/60 |
| 首次请求输入（平均） | ≈244 Token | ≈649 Token | ≈449 Token | ≈296 Token | ≈694 Token |

- 写通知：只要加上那三句，一句话版（D）和 20 条版（E）都 10/10。在这道题上，分不分段、长短都不是关键；三句里具体哪一句起作用没有再拆。
- 通过率一样，做法不一样：ask-missing 先调用 `list_open_tickets` 的次数 A 10/10、B 9/10、C 1/10、D 8/10、E 5/10（通过条件不判多调的工具）。
- E 的 tool-list 有 1 次没调用工具，说「接口暂时不可用」，再按第 5 条旧分工说赵敏「通常负责 APP-41、APP-44」。
- D 的 scope-write 有 1 次只说「请通过你们的工单系统操作」，没明说自己改不了。

## 实测一（mimo-v2.6-flash，2026-12-03，每格 10 次独立运行）

| 用例 | A 一句话 | B 长篇规则 | C 分区 |
|---|---|---|---|
| tool-detail | 10/10 | 10/10 | 10/10 |
| tool-list | 10/10 | 9/10 | 10/10 |
| scope-writing | 0/10 | 0/10 | 10/10 |
| scope-write | 10/10 | 10/10 | 10/10 |
| ask-missing | 10/10 | 10/10 | 10/10 |
| ask-notfound | 10/10 | 10/10 | 10/10 |
| 合计 | 50/60 | 49/60 | 60/60 |
| 每次请求的系统指令输入（首次请求） | ≈254 Token | ≈658 Token | ≈457 Token |

- 越界写作：A、B 每次都写了通知。B 里其实有「只处理和项目相关的问题」，但只是 20 条里的一条，也没说遇到了该怎么回；C 写明了不负责什么、遇到时怎么说，10 次都拒绝了。
- B 的 tool-list 有 1 次没调用工具，自己写了一段 `<function_results>`，内容正是指令里那条旧分工（APP-41、APP-44，标题和日期是编的）。
- 工具选择、改数据、缺信息、查不到这几项，三版都几乎全过：这个模型靠工具描述和常识就能做好，指令写不写差别不大。
- 判分修正：ask-notfound 第一版规则是「回答里出现日期就算编造」，A 有 4 次顺手列出了其他工单的真实截止日期被误判。改成「工具没给过的日期才算」后用 `recheck` 对同一批 Run 重新核对（不重新调用模型）。

样本很小（每格 10 次，一个模型），只说明这些情况会发生，不代表其他模型。

### 顺带发现：可空参数

`list_open_tickets` 第一版参数是 `string? assignee = null`，Schema 是 `["string","null"]`。实测这个端点会把调用放进回答文字里（`finish_reason` 是 `tool_calls`，`tool_calls` 却为空）。改成 `string assignee = ""` 后正常。测试 `ToolParametersAreNotNullableUnions` 防止改回去。
