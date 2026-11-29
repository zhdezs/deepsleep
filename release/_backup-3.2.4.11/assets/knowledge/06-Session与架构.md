---
title: Session 数据库与 SuperAgent 分期架构
summary: data/sessions 结构、SessionStore 接口、sessionList/sessionGet 命令、Router/Worker/Watchdog 分期路线
keywords: session 数据库 sessions index.json SessionStore kind worker router state watchdog 架构 分期 两级过滤 trigger 触发器 定时 文件变动 多信道 AgentRouter 共享上下文 路由决策 routerAuto 自动路由 僵尸会话 sessionTree routeDecide ctxUsage
---
# Session 数据库与 SuperAgent 分期架构

deepsleep 正在按一张「Router + 多 Worker Session」的架构图分期改造。这张图的结构：环境事件 Trigger → 两级过滤(Fast/Slow Path) → Router 层(共享上下文、全局路由) → 多个隔离上下文的 Worker Session → Session 数据库持久化；旁路是订阅直通、多信道交互(IM/GitHub/邮件)、轻量 daemon 执行环境、Watchdog 外部监控与自愈。

## 分期路线
| 期 | 对应图中 | 内容 | 状态 |
|---|---|---|---|
| 1 | [5] Session 数据库 | 单文件快照 → 每会话独立文件 + 可查询索引 | **已完成** |
| 2 | [2] Router + Worker | 抽 Router 持有共享上下文与路由决策，Worker 上下文隔离；复用「拆分任务」执行器 | **已完成（3.2.2）** |
| 3 | [3] 两级过滤 + Trigger | 发送入口先给 Router 判定：快路径直通主助手、慢路径由 Router 规划后派 Worker；Trigger 支持定时 / 每天 / 文件变动 | **已完成（3.2.4）** |
| 4 | [6] Watchdog | 独立监控「状态写着 active、本进程根本没在跑」的 Worker 会话，标记 stopped 并通知 | **已完成（3.2.4）** |
| 5 | [4] 多信道 + [5] daemon | 多信道里 GitHub 已由连接器打通（设备码登录）；IM/邮件信道与「工具执行抽到独立 daemon」未做 | 部分完成 |

## 第 1 期：Session 数据库
以前所有会话挤在 `data/runtime_state.json` 一个快照里：无元数据、每条消息被截到 4000 字、不能按状态查询，Router/Watchdog 用不了。现在：

- `data/sessions/<sid>.json`：一个会话一个文件，保存完整 `AgentMessage` 列表（role/content/meta/detail/imagePath/videoPath），**不再截断到 4000 字**。
- `data/sessions/index.json`：轻量索引，可按 kind / state / parentSid 查询，不读消息全文。
- 字段：`Sid`、`Kind`（`main` 主助手 / `worker` 子智能体，sid ≥ 500000 / `router` 全局路由）、`ParentSid`、`Title`（取首条 user 消息前 40 字）、`State`（`active`/`idle`/`stopped`/`done`）、`CreatedUtc`/`UpdatedUtc`、`Summary`（共享上下文摘要，Router 只读这个，不碰 Worker 私有历史）、`Messages`、`Meta`。
- 写入用「临时文件 `.tmp` + `File.Move(overwrite:true)`」原子替换，强关不会写坏一半。
- `SaveAll` 会比对消息内容，没变化就跳过写盘、也不刷新 `UpdatedUtc`，避免 `ScheduleSave` 频繁触发时反复刷文件。
- 首次启动从旧 `runtime_state.json` 自动迁移（`MigrateIfNeeded`），已有 `index.json` 就不重复覆盖；迁移时旧快照里 `AgentStates` 标记为 stopped 的会话会保留成 `state=stopped`。
- 恢复优先读 SessionStore，读不到才回退旧快照，保证老用户不丢上下文。

`SessionStore`（`src/Deepsleep.Core/SessionStore.cs`，namespace `TrollWrangler`）主要接口：
`SaveAll(snapshot, kindOf)`、`Load(sid)`、`RestoreAll()`、`List(kind, state, parentSid)`、`SetState(sid, state)`、`SetSummary(sid, text)`、`Delete(sid)`、`MigrateIfNeeded(oldState)`。

## 前后端命令
- `{"cmd":"sessionList","kind":"worker","state":"active"}` → 推 `{ev:"sessions", items:[...]}`，kind/state 可省略。
- `{"cmd":"sessionGet","sid":1}` → 推 `{ev:"session", sid, found, record}`，record 含完整 messages；不存在时 `found:false`。

## 与既有机制的关系
- `RuntimeStore` / `runtime_state.json` **保留**，仍负责集群断点恢复（`AgentStates`、`ClusterRuns`、`ClusterWorkers`）；Session 数据库不替代它，只是把 Agent 会话历史单独拆出来。
- Agent 内部 `_sessions` 仍是内存 `Dictionary<int, List<AgentMessage>>`，按 sid 隔离上下文；`SnapshotSessions()` / `RestoreSession()` 是落盘与恢复的接口。
- `RestoreSession` 会把历史截到最近 30 条，避免恢复一次把上下文撑爆；磁盘上保留完整历史。
- 删除旧文案后的中断标记现在是 `（上次运行被中断，未完成）`，不含"可点恢复"字样。

## 第 2 期：Router + Worker（3.2.2）
「拆分任务」不再是一堆匿名并行子智能体，而是 Router + Worker 两层：

- **Router 会话**（`kind=router`，sid 段 550001+）：一次拆分一个。持有 `SharedContext`：全局目标、权限边界（chat 不许越权）、约束、同批角色、已产出路径、**同会话上一次 Router 的摘要**（组织记忆）。它只把这份简报下发给 Worker，Worker 的私有历史互相不可见。
- **Worker 会话**（`kind=worker`，sid 段 600001+，`ParentSid`=Router sid）：每路一个独立 `Agent` 实例、独立 sid、`Streaming=false`；执行中 `state=active`，完成后 `done` 并把产出压成 200 字摘要，异常/取消为 `stopped`。
- **路由判定**（`src/Deepsleep.Core/Router.cs`，`AgentRouter.Decide`）：确定性规则，不额外花模型调用。信号：编号多步骤（+1.5）、并列/顺序词（+0.8~1.4）、跨领域角色（+0.9~2.1）、正文 ≥240 字（+0.6）、显式要求并行（+1.2）；`score/2.4` 为置信度，阈值 work/boom = 1.6、chat = 2.0（只读任务拆分收益低，门槛抬高）。低于阈值走快路径（单助手直做）。
- **收口**：全部跑完后 Router 记录汇总成 `Summary`（目标 + 角色 + 产物），下一轮同会话拆分自动带上；卡片里每路标注自己的 Worker 会话号，点开能看到完整产出。

### 新增命令
- `{"cmd":"sessionTree"}` → `{ev:"sessionTree", routers:[{sid,parentSid,title,state,summary,workers:[{sid,role,state,summary,messages}]}], stats:{routerCount,workerCount,activeWorkers,stoppedWorkers,mainCount}}`；界面「设置 → SuperAgent 架构 → 查看会话架构」。
- `{"cmd":"routeDecide","text":"..."}` → `{ev:"routeDecision", path, workers, roles, reasons, confidence, explain}`；界面「路由诊断」。
- `{"cmd":"ctxUsage"}` → `{ev:"ctxUsage", used, window, percent, messages, model}`；输入框右侧圆环用。折算规则：中文 1 字 1 token、其余 4 字符 1 token；窗口从模型名里的 32k/64k/128k/200k/1m 解析，认不出按 128k（本地模型 32k）。

### 实现要点
- `_nextRouterSid` / `_nextWorkerSid` 与集群会话段（500001+）错开，避免串号；启动时 `SyncSessionSidCounters()` 按索引把计数器推到已有最大值之后，重启不会覆盖旧记录。
- `UpsertSession()` 统一写 Router/Worker 记录（保留 CreatedUtc/Meta），落盘失败只吞异常、不影响主流程。
- Watchdog（第 4 期）将直接读 `state` 与 `UpdatedUtc`，无需再改数据结构。


## 第 3 期：入口路由 + Trigger（3.2.4）

「发送消息就是把它传给 Router」在这里落地。`Kernel.RouteAndRunAsync` 是唯一入口：

1. **规则判定**（`AgentRouter.Decide`，毫秒级、不花调用）：命中多步骤 / 多领域 / 明确要求并行 → 慢路径；否则快路径。
   - chat 模式阈值 2.0、work/boom 1.6：只读任务拆分的收益低，宁可不拆。
   - 斜杠命令（`/xxx`）永远不路由，直接交主助手。
2. **慢路径规划**（`Kernel.PlanTasksAsync`）：用 **Router 模型**（设置里可单独指定）发一次调用，要求只输出
   `{"tasks":[{"role":"…","task":"…"}]}`；提示词里带上用户维护的 **Worker 名单**，优先派给已知角色。
   规划失败 / 模型自己说「不拆」/ 少于 2 路 → 回退快路径，**绝不丢用户消息**。
3. **执行**：交给 `RunSplitAsync`（与模型主动调「拆分任务」完全同一条执行器），Worker 复用名单里的会话与历史。
4. **收口**：把「原始请求 + 各路产出」一起送回主助手写最终回答 —— 只给汇总会让模型不知道用户问了什么。

开关：设置 → ⚙ 其他 → SuperAgent 架构 → 「自动路由（发送即交给 Router）」，落盘字段 `routerAuto`。

### Trigger（`Kernel.Trigger.cs`）
`data/triggers.json`，每 20 秒 tick 一次：

| kind | 字段 | 语义 |
|---|---|---|
| `interval` | `everyMinutes` | 每 N 分钟一次（`lastFired` 防重复） |
| `daily` | `at`（HH:mm） | 每天固定时刻，一天只触发一次 |
| `file` | `path` | 文件写入时间变化就触发（`lastStamp` 记 ticks） |

触发 = 往当前主会话插一条系统提示 + 用 `prompt` 走同一个 `RouteAndRunAsync`。
主助手正在跑时**跳过这一轮**（触发器是「有机会就做」，不排队堆积）。
剪贴板事件没做：内核库要跨平台编译，不想为一个功能拖进 WinForms。

## 第 4 期：Watchdog（3.2.4）

两个动作，判据不同：

- **启动清理**（`ReapOrphanWorkers`）：进程重启后磁盘上不可能还有「正在跑」的 Worker，一律 `active → stopped`。
- **运行时巡检**（`WatchdogTick`，30 秒一次，`watchdogMinutes` 可配、0 = 关）：
  只收同时满足「不在 `_liveWorkers` 内存集合里」+「`UpdatedUtc` 超过 N 分钟」的 Worker 会话。
  `RunSplitAsync` 每路进出时维护 `_liveWorkers`，所以**真在跑的长任务不会被误杀**。

Router 会话不受 Watchdog 影响：它按设计就是常驻 `active`。
