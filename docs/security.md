# 安全说明

## 身份

- 默认管理员 `boss`，首次启动必须通过 `HIVE_ADMIN_PASSWORD` 修改默认密码。
- 密码 PBKDF2-SHA256，210,000 次迭代，随机 128-bit salt。
- JWT 访问令牌 30 分钟，refresh token 仅存哈希，轮换并支持撤销。
- 登录和 Node 注册端点限流。

## Node

- 注册返回随机 256-bit token，服务端仅保存 SHA-256。
- token 与用户 JWT 分离，Node 只能访问自己的心跳、租约和上报接口。
- 注册需要 `HIVE_NODE_ENROLLMENT_TOKEN`，防止未授权设备冒用 Node ID。
- 生产必须 TLS；Node 不得在日志打印 token。

## Vault

- AES-256-GCM，随机 96-bit nonce，128-bit tag。
- `HIVE_MASTER_KEY` 优先，否则在数据目录生成权限受限的 `master.key`。
- 密钥授权精确到 Principal 和 Purpose；每次解析记录允许/拒绝审计。
- API 不返回明文密钥。撤销后立即拒绝。
- 日志与 Agent 错误信息使用脱敏函数；仍建议部署方配置日志访问控制。

## 工具权限

- Agent 只能调用 `AllowedTools` 中的工具，Registry 和 Runtime 双重校验。
- 任务更新校验执行者范围与乐观版本。
- 文件操作限制在 Hub/Node 工作区内。
- 敏感工具执行前创建 Pending Approval，批准后恢复运行；相同工具参数哈希免重复审批。

## 部署

- 使用 Caddy/Nginx 终止 TLS，Hub 只监听内网或回环地址。
- 不提交 `.env`、数据库、master.key、JWT key 或 Node token。
- 开启防火墙，仅暴露 80/443。
- 备份 SQLite 时使用备份 API 或先停止写入；不要直接复制有 WAL 的活动数据库。

## 待完成

MCP 工具权限隔离的管理 UI、细粒度 SSH 主机密钥固定和完整威胁模型需在后续阶段补齐。当前 SSH 使用系统信任库验证主机密钥，生产应配置 known_hosts 或主机密钥固定。
