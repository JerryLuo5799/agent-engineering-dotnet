# app：项目周报助手（第一季完整版）

视频系列第一季的季末成果：**从查询 APP-42 做到生成可下载、可追溯的周报**。

`episodes/` 里每期对比几种做法；这里把每期**推荐的那种做法**组装成一个能用的应用：能一轮一轮地聊（会话、上下文、记忆都带着），能写周报并登记成可下载、可核对哈希的产物，能判断哪些逾期工单要升级并让引用可核验，能从周会纪要提取待办并拦下不合格的。代码都是从各期复制并改写进来的（改命名空间、去掉对比用的其他做法），不引用任何 `episodes/` 项目；只引用 `shared/`（没有改动 `shared/`）。

```
app/
  AgentEngineering.App.slnx                 app 自己的解决方案（含 shared 依赖和 app 测试）
  src/AgentEngineering.App/                 Web 页面 + API + 命令行（Microsoft.NET.Sdk.Web）
  src/AgentEngineering.App.TicketServer/    只读工单查询的 MCP Server（stdio，第 15 期）
tests/AgentEngineering.Tests.App/           确定性断言（74 个），不调用真实模型
```

## 每个部件来自哪一期

| 部件 | 来自 | 文件 | 做了什么、为什么 |
|---|---|---|---|
| Agent 循环 | 第 01、04、06 期 | `Agent/AgentLoop.cs` | 手写工具循环，流式输出，事件交给调用方。模型只决定调不调工具，执行和记录都在应用这一侧 |
| 运行事件与记录 | 第 01、06 期 | `Agent/AppRun.cs`、`Agent/ModelHttp.cs` | `AgentEvent(RunId, Seq, AtMs, Type, Data)`：run.started / model.started / tool.started / tool.completed / text.delta / run.completed / run.failed；写 `events.jsonl`，原始 HTTP 请求/响应体和每个工具回包存成同目录的文件（存档边转发边记录，不破坏流式） |
| 停止条件 | 第 04 期 | `Agent/StopPolicy.cs` | 模型调用上限（留 1 次给收尾回答）、Token 累计上限、重复相同调用 = 没有进展；停止原因写进 run.completed |
| 系统指令 | 第 05 期 | `Agent/Instructions.cs` | 分区（职责 / 工具使用 / 停止与求助条件）；成员分工这类会变的数据不写进指令，用工具查；再拼 Skill 名录、用户记忆 |
| 业务工具 | 第 03、12、14 期 | `TicketServer/TicketQueries.cs`（两个项目共用） | `get_ticket`、`find_open_tickets(priority, week)`（枚举参数）、`list_tickets_updated(from, to)`、`list_overdue_tickets`（逾期工作日数由应用按规范 G2 算好）；返回里交代应用怎么理解这次查询（日期范围、哪些状态算没关闭、G2 算法） |
| 规范检索 | 第 12 期 | `Tools/KnowledgeBase.cs`、`Tools/LocalEmbeddings.cs`、`Data/escalation-policy.md` | `search_docs`：按「## 」切分，片段 id 如 `policy#R2`，本地 bge-small-zh-v1.5 嵌入，余弦取前 3。没有模型文件时不注册这个工具并打印下载提示。知识库里只放规范，不放工单快照 |
| Skill | 第 14 期 | `Tools/SkillLibrary.cs`、`Skills/` | 系统指令里只有名录，`load_skill` 按需取回指令和模板；周报 Skill 里的日期按 app 的「今天」渲染，不写死 |
| 工具宿主 | 第 15 期 | `Tools/TicketHosts.cs`、`TicketServer/` | 默认进程内；`--tools mcp` 时四个只读工单查询由 TicketServer 提供：StdioClientTransport、ListTools、只把回包文本交给模型、单次调用 5 秒超时、Server 进程退出时重启并重试同一调用。两边工具名、描述、参数 Schema 共用常量，测试里逐个比对 |
| 会话 | 第 07 期 | `Sessions/SessionStore.cs` | SQLite 服务端存储，存完整消息（含工具调用和结果），按整轮读取，会话 ID 由客户端带 |
| 上下文装配 | 第 08 期 | `Context/ContextAssembler.cs`、`Sessions/SessionStore.cs`（`Tagger`） | 保存时按规则打项目标签；带设定轮 + 当前项目的整轮 + 一条「会话状态」。额外：一句话同时提到 APP 和 OPS（比如写两个项目的周报）标成「全部」，不过滤 |
| 事实压缩 | 第 10 期 | `Context/FactsCompressor.cs` | 装配后的历史超过 3000 估算 Token，把较早的整轮压缩成事实 JSON（上线日期、决定、待办），渲染成「[会话事实]」system 消息；最近 6 轮原样保留；压缩过哪几轮和事实存回会话库，下次接着用 |
| Token 预算 | 第 09 期 | `Context/TokenBudget.cs`、`Context/TokenCounter.cs` | 先扣输出预留，固定部分（指令、工具定义、会话状态与事实）先算，工具结果进上下文前按上限裁剪（保留最新记录，注明省略多少），剩下给历史（整轮、从新到旧）；o200k 估算，用响应的实际用量校正系数；每次请求的预算表记进 model.started 事件 |
| 跨会话记忆 | 第 11 期（auto） | `Memory/MemoryStore.cs`、`Memory/MemoryExtractor.cs` | 每个用户一个 JSON 文件；会话结束（`end` 命令 / 接口）或用户要求时提取，分类：周报格式 / 工作信息 / 其他，一次性安排不记。**模型只输出「新增 / 删除哪几条（按 id）」，由应用合并**（见下面的说明）；删除请求走同一条路 |
| 产物 | 第 16 期（register） | `Artifacts/ArtifactStore.cs`、`Tools/ToolBox.cs` | `save_report`：应用生成 `art_` + 8 位 ID，放 `artifacts/<ID>/<文件名>`（去掉模型给的目录），登记 Run ID、大小、SHA-256、创建时间、来源；读取和下载先核对哈希，不一致就拒绝。来源由 `SourceTracker` 在循环里记（调过的查询、工具回包里出现过的工单和规范片段），不让模型自己说 |
| 升级清单 | 第 12、13 期 | `Escalation/EscalationService.cs`、`Escalation/Citations.cs` | 规范走 search_docs，工单走业务查询；最终回答结构化输出（结论 + 每张工单的决定 + 依据：说法、片段 id、逐字原文）；应用核验（编号存在、检索到过、原文在片段里，去空白和引号后逐字一致），不通过的告诉模型重写一次，还不通过的拿掉并列为「未核验」 |
| 待办提取 | 第 02 期（validate） | `ActionItems/ActionItems.cs` | Schema 约束 + 应用层业务校验（负责人在成员名单里、截止日期不早于开会日期、关联工单存在）；可入库的入库，被拦下的带着原因交出来 |
| Web 页面 | 第 06 期 | `Web/Endpoints.cs`、`wwwroot/index.html` | 原生 JS：会话聊天、SSE 实时显示运行事件（第几次请求模型、正在调哪个工具、一句摘要、文字增量）、产物列表、记忆列表（可删除） |

**记忆为什么改成「只说增删」**：第 11 期的实测失败——让模型输出更新后的完整列表，第二次会话结束时它只写了新的一条，把以前的三条都丢了；删除时还把无关的「工作信息」也删了。现在模型只说 `add`（新增的几条）和 `remove`（要删的 id），应用负责合并：没点名的旧条目一定还在，不存在的 id、重复的新增会被忽略。删除也不按分类删——第 11 期试过，分类是模型的判断，模型常把偏好归到「工作信息」，按分类删就会漏；让模型按内容点名要删的 id。

## 「今天」

app 用一个可配置的「今天」，默认 **2026-12-01（周二）**：样例工单的更新时间都在 2026-11-23 ~ 2026-11-29 这一周，周报覆盖上一个完整的自然周，正好是这一周（第 14、16 期用的就是这一天）。用 `--today yyyy-MM-dd` 改。

注意第 12 期用的是 2026-12-03：同一份样例数据下，今天不同，逾期工作日数和升级结论就不同。2026-12-01 时 APP-38（P2）逾期 2 个工作日，按规范 R2（超过 3 个工作日才升级）**不升级**；第 12 期的 12-03 是逾期 4 个工作日，要升级。APP-42、OPS-7 是 P1，两天都升级。

## 运行

```bash
# 需要 model.settings.json（见仓库根 README）；search_docs 还需要本地 embedding 模型（第 12 期 README 里有下载命令，没有时 app 会打印提示并不注册这个工具）
dotnet run --project app/src/AgentEngineering.App -- serve                     # 默认命令：Web 页面 + API，http://127.0.0.1:5058
dotnet run --project app/src/AgentEngineering.App -- ask s1 "APP-42 现在是什么情况？"
dotnet run --project app/src/AgentEngineering.App -- ask s1 "它还有哪些依赖？"   # 新进程，从会话库恢复
dotnet run --project app/src/AgentEngineering.App -- report s1                 # 写周报并登记产物
dotnet run --project app/src/AgentEngineering.App -- artifacts
dotnet run --project app/src/AgentEngineering.App -- show <产物ID>
dotnet run --project app/src/AgentEngineering.App -- download <产物ID> <目录>
dotnet run --project app/src/AgentEngineering.App -- escalations
dotnet run --project app/src/AgentEngineering.App -- action-items
dotnet run --project app/src/AgentEngineering.App -- memory [list | forget <条目ID|删除请求> | extract <会话ID>]
dotnet run --project app/src/AgentEngineering.App -- end <会话ID>              # 会话结束：提取记忆
dotnet run --project app/src/AgentEngineering.App -- reset                     # 重建样例工单库，清空 app 自己的数据
```

全局选项：`--tools inproc|mcp`（默认 inproc）、`--today yyyy-MM-dd`、`--user <用户>`（记忆按用户分文件，默认 default）、`--url`（serve 的地址）。

- **数据**都在 `.data/app/`（不进版本管理）：`tickets.db`（样例工单库，**每次运行不重建**，会话间保持）、`sessions.db`、`memory/<用户>.json`、`artifacts/<ID>/<文件名>` + `artifacts.db`、`action-items.db`、`runs/<runId>/`（`events.jsonl`、`http-NN-request.json` / `http-NN-response.sse`、`tool-NN-result.json`）。`reset` 把整个目录删掉重建。
- **Web API**：`POST /api/sessions/{id}/turns`（SSE，body `{"text": "..."}`）、`POST /api/sessions/{id}/report`（SSE）、`GET /api/sessions/{id}`、`POST /api/sessions/{id}/memory/extract`、`GET /api/artifacts`、`GET /api/artifacts/{id}`、`GET /api/artifacts/{id}/download`（哈希不一致返回 409）、`GET /api/memory`、`DELETE /api/memory/{条目}`、`POST /api/memory/forget`、`POST /api/escalations`、`POST /api/action-items`、`GET /api/info`。SSE 的 event 是事件类型，id 是序号，data 是整个 AgentEvent。
- **同一时间只跑一个 Run**（`AppServices.RunGate`）：模型端点有限流，不并发请求；`RateLimitRetryHandler` 遇到 429 按 Retry-After（没有就指数退避）等待后重试，最多 5 次。
- MCP Server 要先构建：app 对它有 `ProjectReference`（`ReferenceOutputAssembly=false`，只保证构建顺序），所以构建 app 或 app 的测试会先构建 Server；app 按同一配置（Debug / Release）去 `app/src/AgentEngineering.App.TicketServer/bin/<配置>/net10.0/` 找它。

## 验证

```bash
dotnet build AgentEngineering.slnx        # 无警告无错误
dotnet test AgentEngineering.slnx         # 全部期 + app：202 个通过（app 74 个）
```

`tests/AgentEngineering.Tests.App` 全部不调用真实模型：脚本化的假 `IChatClient`（按顺序给出写好的回复，流式和非流式都支持，并记下每次请求收到的消息）；升级清单的检索用同一个向量的假 embedding（所有片段得分相同，取文档顺序前 3 个）。覆盖：

| 方面 | 断言 |
|---|---|
| 循环（第 01、06 期） | 先要 get_ticket 再给回答：事件 RunId 一致、Seq 连续、tool.started/completed 成对（callId 一致）、文字增量拼起来等于回答、最后一个是 run.completed；events.jsonl 的行和事件一一对应；模型出错变成 run.failed 且这一轮不存；每次请求带预算表 |
| 停止条件（第 04 期） | 调用上限（3 次带工具 + 1 次收尾，收尾请求不带工具）、重复相同调用（第二次不执行，原因 NoProgress）、Token 上限、StopPolicy 单元 |
| 会话（第 07 期） | 新进程从库里恢复，第二问的请求里有第一轮的工具调用和结果；按整轮读回，一轮不被拆开；会话 ID 隔离 |
| 装配（第 08 期） | 标签规则；只带当前项目和设定轮、设定的确认回复不带、会话状态里有当前项目和格式；工具结果跟着调用整轮带或整轮不带；端到端：切到 OPS 后请求里没有 APP 的内容 |
| 预算（第 09 期） | 工具结果超限：保留最新记录、注明省略多少、不超上限；历史按整轮从新到旧裁剪、固定部分保留；实际用量校正系数 |
| 压缩（第 10 期） | 保留最近 6 轮、事实消息存在、压缩结果存下来并在下次复用、不重复压缩；端到端：请求里有「[会话事实]」 |
| 记忆（第 11 期） | 只输出新增时旧条目不丢；删除只删点名的 id、未知 id 忽略；重复新增忽略；删除请求按模型点名的 id 删（不管分类）；记忆进新会话的系统指令；每个用户一个文件 |
| 产物（第 16 期） | 同名不覆盖、去掉模型给的目录、改过的文件读取和下载都拒绝（拒绝时不留文件）、登记 Run ID/大小/哈希/来源；来源由应用在循环里记（模型自己写进内容里的 APP-99 不在来源里） |
| 引用（第 13 期） | 逐字通过；去空白、引号、句末标点后通过；改写、别的片段的原文不通过；编号不存在、没检索到过不通过；不通过的拿掉并列为未核验；端到端：第一次核验没通过 → 重写一次 → 通过 / 仍不通过 |
| 待办（第 02 期） | 负责人不在成员名单（提示「是不是陈晨」）、日期早于开会日期、工单不存在；只有通过的入库，重新提取不重复入库 |
| 工具（第 12、14、15 期） | 进程内与 MCP 的工具名、描述、参数 Schema 逐个相同（启动 Server 进程）；两边返回的 JSON 相同且中文不转义；Server 进程退出后重启并重试同一调用；调用卡住 1 秒（测试里缩短）后超时、Server 重启、下一次调用正常；工作日逾期计算（跳过周末、到期当天不算）；逾期工具只列没解决的；Skill 名录里只有名字；`--tools mcp` 端到端 |
| 模型端点 | 429 后原样重发请求体、超过次数放弃；存档边转发边记录 |

## 实跑结果

2026-12-04，mimo-v2.6-flash，今天 2026-12-01，串行跑。每步的命令和完整输出在视频仓库 `D:\Work\Personal\Video\docs\app-season1-run\NN-*.txt`。没有遇到 429（重试逻辑只有单元测试验证过）。

| 步骤 | 结果 |
|---|---|
| `reset` | 成功 |
| `ask s1 "APP-42 现在是什么情况？"` | 成功。模型 2 次、工具 1 次（`get_ticket`），回答里的状态、优先级、负责人、依赖都和工具回包一致。估算输入 1,357 / 1,448，实际 1,387 / 1,515（估算比实际略少，估算系数从默认 130% 校正为 107%） |
| `ask s1 "它还有哪些依赖？"`（新进程） | 成功。上下文显示「库里 4 条历史 → 装配带 4 条」，模型没有反问「它」指谁，直接查了 APP-38 和 OPS-7 |
| `report s1` | 成功。先 `load_skill weekly-report`，再 `list_tickets_updated 2026-11-23~2026-11-29`、`list_overdue_tickets`，最后 `save_report`，登记产物 `art_fb196a61`（1009 字节，来源 13 项）。周报按模板四段，覆盖 11-23 ~ 11-29。这一轮用「全部」标签，没有被「只涉及当前项目」限制 |
| `show` / `download` | 成功：来源是应用记的（10 张工单 + 3 次查询/Skill 加载），哈希核对一致，下载成功 |
| 改源文件后 `download` | 按预期被拒绝：「内容和登记时不一致……拒绝下载」，没有留下文件；`show` 同样拒绝读取；恢复文件后下载又成功。Web 接口同样返回 409 |
| `escalations` | 成功，但过程不完全干净（见下）。最终：升级 APP-42（R1，阻塞按 R3 通知李娜、周强）、OPS-7（R1）；不升级 APP-38（P2 逾期 2 个工作日，R2）；4 条引用核验通过 |
| `action-items` | 成功。5 条里入库 4 条，拦下「陈辰」那条，原因「不在项目成员名单中，是不是「陈晨」？」 |
| `ask s2 ... --tools mcp` | 成功。Server 作为独立进程启动，`get_ticket` 回包 64 ms（进程内 1–11 ms，第一次调用含预热），回答和进程内一致；命令结束后没有残留的 Server 进程 |
| `serve` + curl | 成功。`POST /api/sessions/s5/turns` 收到 43 个 SSE 事件：run.started 1、model.started 2、tool.started/completed 各 1、text.delta 37、run.completed 1，文字是逐段到达的（每块几个字，间隔约 80 ms），不是最后一次性给出 |
| 记忆（额外跑了一遍） | 成功。设定了周报格式 → `end` 提取出 1 条（周报格式）→ `memory forget "周报格式的偏好都删掉吧……"` 删除，列表为空 |

**升级清单里发现的问题**（如实记录）：

- 第一次跑时结构化输出里的「结论」字段是模型照抄的我写的格式要求（不是结论），而且「工单」字段带了标题（`OPS-7 报表服务扩容到两个实例`），导致应用判断「这次没查到过这张工单」。已改：格式要求里写明 conclusion 写一句话结论、字段描述里写明只写编号，应用也只取字段里的工单编号。
- 修好后重跑（`07-escalations.txt` 是这次）：第一次结构化输出 4 条依据全部核验失败——模型把 `source` 字段填成了字面的 `quote`。应用告诉模型重写一次，第二次 4 条全部通过。也就是说这条「核验不通过 → 重写」的路径在真实运行里确实被用到了。同一问题上一次跑是第一次就全部通过，所以不稳定。
- 依据里的「说法」字段，模型有时只是把片段 id 又写了一遍（`statement: "policy#R1"`），不是用自己的话说明依据。核验只管 id 和原文，管不到说法写得好不好。

## 没做好的地方 / 取舍

- **压缩和预算裁剪在真实运行里一次都没有触发**：实跑的会话都很短（最长 9 条消息，估算输入约 2,000–3,700 Token），远低于压缩阈值（3,000 Token 的历史）和预算（16,000 − 2,000 输出预留）。这两条路径只在测试里用假模型和构造的长历史验证过，没有用真实模型验证过「压缩后的事实模型能不能答对」（第 10 期的实测结论是结构化事实最好，没有在 app 里重测）。
- **Web 页面没有在浏览器里点过**：只用 curl 验证了 SSE 流和各 API（包括 409）；`wwwroot/index.html` 的 JavaScript（读 SSE 流、产物和记忆列表）没有在浏览器里实际运行过。
- 记忆提取只在「会话结束」时做（`end` 命令、`/api/sessions/{id}/memory/extract`、页面上的按钮），不会在会话空闲后自动触发。模型在对话里会说「已记住」，但这一轮并没有写记忆（要等 `end`）——这是模型的话，不是应用的行为，应用没有拦它。
- 记忆放进系统指令后和 Skill 模板冲突时「以用户偏好为准」写在指令里，没有实测周报是否真的照记忆写（第 11 期测过 auto 做法，没在 app 里重测）。
- `escalations` 的 run.completed 里 Token 只统计工具循环那几次请求，不含结构化输出那两次。
- `list_tickets_updated` 的记录按更新时间从旧到新排，只为了第 09 期的「保留最新」裁剪对它有意义；样例数据只有 10 张工单，从没真的裁剪过。
- 工具宿主：`--tools mcp` 只把四个只读工单查询放进 Server；`search_docs`、`load_skill`、`save_report` 仍在进程内（它们要读知识库、Skill 文件、写产物登记表，不是只读工单查询）。MCP 超时后会重启 Server 并把这次调用报告为超时，不重试（卡住的调用重试多半还是卡住）。
- 压缩阈值（3,000）、预算（16,000 / 输出预留 2,000 / 工具结果 2,000）、循环上限（8 次模型调用 / 80,000 Token）都是我按本季样例定的，没有调过。
- 同一时间只跑一个 Run，所以 Web 上两个人同时提问会排队。
- 「全部」项目标签是 app 在第 08 期规则上加的（一句话同时提到 APP 和 OPS）；`report` 之后同一会话里没提项目的下一句会沿用「全部」。
- 根目录 `.gitignore` 里有 `artifacts/`（忽略构建产物），会把 `app/src/AgentEngineering.App/Artifacts/` 这个源码目录一起忽略，所以在 `.gitignore` 末尾加了一行 `!app/src/AgentEngineering.App/Artifacts/`。
