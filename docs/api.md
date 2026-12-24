# Hub API 与实时协议

基础路径 `/api`。除登录、注册、健康检查外均需 `Authorization: Bearer <JWT>`。Owner 管理端点额外要求 Owner 角色。

## 认证

```http
POST /api/auth/login
{"username":"boss","password":"..."}
→ {"accessToken":"...","refreshToken":"..."}

POST /api/auth/refresh
{"refreshToken":"..."}

POST /api/auth/logout
{"refreshToken":"..."}
```

访问令牌 30 分钟；refresh token 30 天，轮换存储，仅保存哈希。

## 聊天

- `GET /api/rooms`
- `POST /api/rooms {name,kind,memberIds,topic}`
- `GET /api/rooms/{roomId}/messages?before={messageId}&limit=50`
- `POST /api/rooms/{roomId}/messages {content,replyToId}`

`@` 支持 Agent ID、显示名或 Role。没有 @ 的普通用户消息不会自动唤醒全部 Agent。回复关系和职责匹配也参与确定性调度。

## Blackboard / 任务

- `GET /api/blackboard`：任务、Node、共享留言、产物摘要。
- `GET /api/tasks?status=&assigneeId=&page=1&pageSize=50`
- `POST /api/tasks`
- `GET /api/tasks/{id}`
- `PATCH /api/tasks/{id}?version={version}`：版本不符返回冲突。
- `GET /api/tasks/{id}/history?afterVersion=0`
- `POST /api/blackboard/notes {content}`
- `POST /api/artifacts`：multipart 文件，可选 taskId，单文件最大 20 MiB。
- `GET /api/artifacts/{id}/content`

任务状态：`Pending`、`Working`、`Blocked`、`AwaitingApproval`、`Done`、`Cancelled`。状态转换由 RuntimeGuards 显式约束。完成验收任务必须提供证据 checkpoint。

## Agent / 运行

- `GET /api/agents`
- `POST /api/agents`
- `POST /api/agents/{id}/promote`
- `POST /api/agents/{id}/terminate`
- `GET /api/runs`
- `POST /api/runs/{id}/cancel`
- `POST /api/runs/{id}/resume`
- `GET /api/approvals`
- `POST /api/approvals/{id}/decide?approved=true`（Owner）

敏感工具调用创建 Pending Approval。批准后恢复运行；相同工具参数哈希免重复审批。拒绝会取消运行。审批绑定 Agent、任务和参数。

## 模型 / 凭据 / 自动化

- `GET /api/models`
- `POST /api/models`
- `POST /api/models/{id}/key {value}`：仅加密保存，返回 secretId。
- `GET /api/secrets`（Owner）
- `POST /api/secrets {name,kind,value,description}`（Owner）
- `POST /api/secrets/{id}/grant {principalId,purpose}`（Owner）
- `POST /api/secrets/{id}/revoke`（Owner）
- `GET /api/secrets/audit`（Owner）
- `GET /api/automations`
- `POST /api/automations {name,agentId,triggerKind,cronExpression|intervalSeconds|eventType,prompt}`
- `POST /api/automations/{id}/toggle?enabled=true`

## SignalR

`/hubs/observer` 支持 WebSocket 和自动回退。浏览器可用 `?access_token=`；.NET 客户端使用 access token provider。

- `SubscribeRoom(roomId)`
- `UnsubscribeRoom(roomId)`
- 服务端 `Event`：持久化事件信封。
- 服务端 `MessageStream`：`{messageId,streamId,content}`。
- 服务端 `ExecutionOutput` / `ExecutionReport`。

事件信封：

```json
{
  "eventId": "guid",
  "type": "task.updated",
  "aggregateId": "guid",
  "version": 3,
  "occurredAt": "2026-12-25T00:00:00Z",
  "payload": {}
}
```

Observer 按 EventId 去重，断线后通过 REST 重新读取状态。

## Node 与执行

- `GET /api/nodes`
- `POST /api/nodes/ssh {nodeId,name,host,port,username,secretId,workspace}`（Owner，注册并验证 SSH-only 设备）
- `POST /api/nodes/{nodeId}/drain`
- `POST /api/nodes/{nodeId}/executions {command,timeoutSeconds}`（Owner，运维手动下发真实命令）
- `GET /api/executions/{id}`
- `POST /api/runs/{id}/cancel`
- `POST /api/runs/{id}/resume`

## 扩展

Skills 从 `HIVE_SKILLS_DIRECTORY` 加载 Markdown；仅名称和摘要注入每轮上下文，完整内容通过 `load_skill` 按需读取。

MCP 服务器配置位于 `Hive:Mcp` 数组，每项包含 `Name`、`Command`、`Arguments`、`Environment`。Hub 通过 stdio 执行 MCP `initialize`、`tools/list`、`tools/call`。动态工具名为 `mcp_{server}_{tool}`；Agent 需要明确列出工具或获得 `mcp:*` 权限。
