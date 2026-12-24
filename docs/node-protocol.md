# Hive Node Protocol v1

传输：HTTP/JSON，生产必须 TLS。Node 主动连接 Hub；不需要入站端口。协议文档中的 Hub 默认端口为 5080。

## 1. 注册

```http
POST /api/node/v1/register
{
  "nodeId": "office-linux",
  "name": "办公室 Linux",
  "os": "Ubuntu 24.04",
  "arch": "x64",
  "agentVersion": "1.0.0",
  "capabilities": ["bash", "files", "http"],
  "enrollmentToken": "configured-enrollment-secret"
}
→ {"token":"256-bit-random"}
```

token 只返回一次语义由客户端本地文件保证；Hub 只保存 SHA-256。重新注册会轮换 token。后续请求携带 `X-Hive-Node-Token`。

注册必须匹配服务端 `HIVE_NODE_ENROLLMENT_TOKEN`；未配置 enrollment token 时拒绝所有注册。

## 2. 心跳

每 10 秒：

```http
POST /api/node/v1/heartbeat
X-Hive-Node-Token: ...
{
  "nodeId":"office-linux", "status":"Online", "cpuPercent":12.5,
  "memoryTotalBytes":8589934592, "memoryFreeBytes":4294967296,
  "diskFreeBytes":107374182400, "currentExecutionId":null
}
```

35 秒无心跳标记 Offline。依赖离线 Node 的执行暂停；其他 Agent 和 Node 不受影响。

## 3. 领取执行

```http
POST /api/node/v1/claim
X-Hive-Node-Token: ...
{"nodeId":"office-linux"}
```

无任务返回 204。有任务返回：

```json
{
  "executionId":"guid", "taskRunId":"guid", "agentId":"worker",
  "nodeId":"office-linux", "command":"dotnet test",
  "workingDirectory":".", "timeoutSeconds":300,
  "idempotencyKey":"stable-key", "attempt":1,
  "checkpointJson":null, "leaseToken":"secret",
  "operation":"bash", "argumentsJson":"{}"
}
```

operation 可为 `bash`、`read_file`、`write_file`、`edit_file`、`list_files`、`upload_file`、`download_file`。文件 operation 的 arguments 为 `{path,extra}`；路径必须在 Node workspace 内。

## 4. 续约

最长每 20 秒：

```http
POST /api/node/v1/lease/renew
{"nodeId":"...","executionId":"...","leaseToken":"..."}
```

Hub 初始租约为 `timeoutSeconds + 90` 秒，避免长命令被重复领取。续约失败应停止领取新任务并等待恢复。

## 5. 输出与完成

执行过程中：

```http
POST /api/node/v1/output
{"nodeId":"...","executionId":"...","stdout":"...","stderr":""}
```

结果必须先原子写入 Node 本地 spool，再发送：

```http
POST /api/node/v1/report
{
  "executionId":"...", "idempotencyKey":"...", "attempt":1,
  "exitCode":0, "stdout":"...", "stderr":"", "timedOut":false,
  "cancelled":false, "startedAt":"...", "completedAt":"...",
  "checkpointJson":null
}
```

重复 report 返回成功，不重复更新任务。恢复连接时先发送所有 spool 结果，再领取新任务。

## 6. Fail-Pause

- 断线后停止 claim。
- 已启动命令在超时内继续。
- stdout/stderr/退出码写 spool。
- Hub 判定 Node 离线后暂停依赖执行。
- 重连先补报，再重新检查任务状态。
- 幂等键防重复副作用；Agent 运行在 Hub 重启后进入 Paused，需显式 resume。

## 7. SSH-only 设备

Owner 通过 `POST /api/nodes/ssh` 注册无 Daemon 设备，参数为 `nodeId/name/host/port/username/secretId/workspace`。SSH 私钥或密码保存在 Vault，仅授权 `hub` 的 `ssh` 用途。Hub 使用 SSH.NET 执行命令和 SFTP 文件操作，模型仍只看到统一 `bash/read_file/write_file` 工具。

SSH 路径限制在配置的 workspace 内；手动执行返回持久化 Execution ID。SSH Node 不参与原生心跳超时判定。主机密钥通过 SHA256 指纹固定：Vault Secret 内容首行必须是 `HIVE_SSH_HOST_KEY_SHA256=SHA256:...`，第二行起为私钥或密码，指纹不匹配会拒绝连接。

GitHub Actions 使用临时 sshd 执行真实联调，覆盖固定主机密钥、Vault 授权审计、SFTP 列表、shell 命令和持久化结果。
