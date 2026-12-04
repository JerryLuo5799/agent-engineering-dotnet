# 第 16 期：Agent 生成的文件，下一步怎么找到？

同样让 Agent 写一份周报文件，下游（页面、下一个步骤）用三种办法找到它：

| 做法 | 模型用的工具 | 下游怎么找 |
|---|---|---|
| `path` | `write_file(path, content)`，写进共享工作目录，文件名由模型定 | 从模型的回答里找 `.md` 路径 |
| `scan` | 同上 | 扫描工作目录里这次 Run 开始以后新写的文件 |
| `register` | `save_report(name, content)` | 按 Run ID 查登记表（`ArtifactStore`） |

`register` 由应用决定存放位置和产物 ID（`artifacts/<ID>/<文件名>`，模型给的名字去掉目录部分只当显示名），并登记 Run ID、大小、SHA-256 和来源（这次 Run 调过的查询和读到的工单，由应用记录，不让模型自己说）。读取时核对哈希，文件被改过就拒绝交出。

为了模拟多人同时使用，每一轮 APP、OPS 两份周报同时生成，共用一个工作目录；全部跑完后，再用当时找到的引用回头读一遍。

## 运行

```
cd episodes/ep16-artifacts
dotnet run --project src -- run <path|scan|register> <APP|OPS>
dotnet run --project src -- matrix 5            # 每种做法 5 轮，每轮 APP、OPS 同时跑
dotnet run --project src -- show <产物ID>        # 登记信息和来源
dotnet run --project src -- download <产物ID> <目录>
```

数据放在仓库根目录的 `.data/ep16/`，每次运行的事件记录在 `runs/<run>/events.jsonl`。

## 检查（`Grader.cs`，不调用模型）

- **当时找对**：下游正好找到一个文件，APP 周报里有 APP-45、没有 OPS-10；OPS 周报相反（两张工单没有依赖关系，只会出现在各自项目的周报里）。
- **稍后再找还是原文件**：全部跑完后用同样的路径或 ID 再读一次，内容哈希和当时一样。

确定性断言在 `tests/AgentEngineering.Tests.Ep16`（9 个用例）：同名不覆盖、去掉模型给的目录、改过的文件拒绝读取、来源去重排序、下游判定。

## 实测（mimo-v2.6-flash，2026-12-04，每种做法 5 轮 × 2 份）

| 做法 | 当时找对 | 稍后再找还是原文件 | 当时找到多个 |
|---|---|---|---|
| path | 10/10 | 8/10 | 0 |
| scan | 1/10 | 1/10 | 9 |
| register | 10/10 | 10/10 | 0 |

- **path**：模型每次都把路径写进了回答，当时都找对了。但文件名是模型起的，同一个项目在后面的轮次里又起了同样的名字（如 `APP_weekly_2026-11-23_2026-11-29.md`），把前面的文件覆盖了：2 份早先的周报，路径还在，内容已经换成后来那次的。
- **scan**：两份周报同时生成，扫描时两个新文件都在，分不出哪个是这次 Run 的；只有 1 次因为两边时间错开才找对。
- **register**：每次都按 Run ID 找到自己那份；同名也不覆盖；稍后再读哈希一致。
- 单次演示（`run register APP` → `show` → `download`，以及改动文件后 `download` 被拒绝）见视频仓库 `episodes/agent-engineering/16-artifacts/demo/out/`。
