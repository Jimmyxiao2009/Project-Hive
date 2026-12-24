# Project Hive 架构

状态：开发中。本文描述目标架构与当前实现边界，不代表全部验收项已完成。

## 1. 设计原则

Project Hive 是用户管理的虚拟公司，而不是多模型聊天套壳。Hub 是唯一控制平面；Agent 本体常驻 Hub；Node 只提供执行能力；Observer 离线不影响后台工作。

- **确定性优先**：任务状态、依赖、租约、调度、发言预算由程序维护，模型只通过结构化工具提出变更。
- **单控制平面**：单 Hub 写 SQLite，使用事务和乐观版本；不实现共识、主控选举或动态主控迁移。
- **小服务器优先**：单进程、SQLite WAL、有界队列、少量后台轮询、无 Kubernetes 依赖。
- **平等协作**：Queen 是秘书，不是消息路由。Worker 可以直接在群聊协作。
- **真实执行**：生产路径调用真实 OpenAI-compatible / Anthropic API，并执行 Hub 或原生 Node 的真实进程和文件操作。

## 2. 组件

```text
                  ┌────────────────────────────┐
   Browser ──────►│ ASP.NET Core Hub            │
   Avalonia ─────►│ Auth / REST / SignalR       │
                  │ Runtime / Queen / Workers   │
                  │ Scheduler / Blackboard      │
                  │ Vault / Automation / Outbox │
                  └─────────────┬──────────────┘
                                │ SQLite WAL + outbox
                  ┌─────────────┴──────────────┐
                  │ Node (also Hub-local Node) │
                  │ lease / execute / spool     │
                  └────────────────────────────┘
```

### Hub

负责身份认证、模型调用、Agent 状态、群聊、任务调度、Blackboard、Vault、定时任务、Node 管理、事件分发和持久化。Hub 注册为 `hub` Node，提供本地 shell 和受限工作区文件访问。

### Node

.NET 10 原生 Daemon 主动连接 Hub。注册返回 256-bit 随机 token；服务端只保存 SHA-256 哈希。Node 每 10 秒心跳，35 秒未心跳判定离线。执行采用租约，租约覆盖命令超时加 90 秒宽限。Node 不调用模型，不承载 Agent 本体。

Node 本地 spool 在最终上报前持久化执行结果。断线期间已完成命令的结果不丢失；恢复后先补报，再领取新任务。每个执行携带 `ExecutionId + Attempt + IdempotencyKey`，重复上报不重复应用副作用。

### Observer

响应式 Web 与 Avalonia 桌面客户端通过 JWT + REST + SignalR 访问同一 Hub。Observer 不持有任务调度权。实时消息只是通知；刷新页面后可从 SQLite 恢复历史。

## 3. 领域模型

核心对象相互解耦：

- `AgentDefinition`：身份、人格、System Prompt、模型配置引用、工具白名单、记忆和订阅。
- `ModelProfile`：Provider、Endpoint、模型、预算、Vault 密钥引用。
- `AgentRun`：一次推理执行，含输入/输出 token、状态、取消和恢复。
- `TaskItem`：长期任务，含执行者、Node、依赖、优先级、检查点、产物、验收和版本。
- `Execution`：设备命令，含租约和幂等键。
- `Room/Message`：公司群聊与私聊。支持回复、@、流式消息、临时 SubAgent。

## 4. 事件与一致性

所有关键变更与业务状态在同一 SQLite 事务写入 `Events` outbox，然后异步分发。分发按至少一次语义设计；订阅者必须幂等，事件含 `EventId`、聚合版本和发生时间。

任务更新使用 `Version` 乐观并发控制。Hub 崩溃后不会盲目重放有副作用的 Agent 运行：中断运行进入 `Paused`，用户显式恢复。设备租约过期后释放，但 `IdempotencyKey` 保留，Node 的已完成结果可补报。

## 5. Blackboard

Blackboard 是结构化数据库，不是 Markdown 文件：

- 任务：Pending / Working / Blocked / AwaitingApproval / Done / Cancelled。
- Node 状态、共享留言、产物、自动化任务、执行记录。
- 按状态、执行者、优先级分页查询；事件历史按版本增量读取。
- Runtime 只注入当前 Agent 的任务和在线 Node 摘要，不每轮读取完整看板。

## 6. 发言调度

`SpeechScheduler` 是纯确定性组件。用户消息没有 @ 时不自动唤醒所有 Agent。评分来自显式 @、回复关系、职责匹配、群组订阅；显式协作才达到唤醒阈值。并行运行通过有界队列和全局 4 路推理信号量控制。

每个 Agent 有冷却、自动轮次预算、每轮最多 4 个候选和自回复过滤。Worker 间互相 @ 仍受预算限制，避免无限互聊。调度器状态目前驻留 Hub 内存；Hub 重启后预算重置，但消息与任务持久化。这是已知限制，后续可将预算持久化。

## 7. 模型与工具循环

Provider 层统一 `IModelProvider`，支持：

- OpenAI Chat Completions 与 OpenAI-compatible 端点。
- Anthropic Messages，包括 SSE tool-use 参数增量。
- 流式文本、工具调用、usage、错误和取消。

每轮最多 12 次模型/工具迭代；工具白名单在 Registry 与 Runtime 双重检查。工具参数必须符合 JSON Schema；状态由结构化工具改变，不从自然语言解析状态。远程文件操作和 Bash 均转换为持久化 Execution，由 Node 执行。模型永远不需要手写 SSH 参数。

成本使用保守估算（输入 $3/M、输出 $15/M）并对照 AgentRun 近 30 天累计预算；这是预算护栏，不是 Provider 实际账单。

所有时间戳以 UTC ticks 整数持久化，避免 SQLite 对 DateTimeOffset 排序和可空比较的 LINQ 转换限制。Cron 使用 UTC 时区，界面按 Observer 本地时区展示。

## 8. 安全边界

- Observer API 使用 JWT；token 通过 Authorization 或 SignalR query 传递。
- Node token 与用户 JWT 分离，注册端点限流。
- Vault 使用 AES-256-GCM；主密钥来自 `HIVE_MASTER_KEY` 或权限受限本地文件。
- 密钥只保存 ID 到 ModelProfile；按 `(SecretId, PrincipalId, Purpose)` 授权，访问写审计。
- 默认日志脱敏；模型上下文不包含密钥明文。
- 本地/Node 文件工具限制在工作区内，拒绝路径穿越。

## 9. 1C1G 资源策略

SQLite WAL + 连接池、单进程、4 路模型推理上限、Node 心跳 10 秒、任务协调 1 秒、outbox 空闲 500ms。Redis、消息队列、Kubernetes 都不是必需。SignalR 默认单实例；只有部署多 Hub 时才需要 Redis backplane，而多 Hub 写不在当前范围。

## 10. 当前已知限制

- 节点文件工具通过轮询 Execution 等待结果，不是独立文件传输通道。
- SSH-only 设备接入与 MCP 客户端插件尚未实现。
- 发言预算尚未跨 Hub 重启持久化。
- 产物内容落盘和多 Hub 横向扩展待完善。
- 生产 TLS 由反向代理提供；仓库提供 Caddy 配置。
