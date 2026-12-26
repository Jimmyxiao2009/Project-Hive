# 开发进度与已知问题

更新时间：2026-12-25

## 当前实现

- [x] .NET 10 解决方案与领域 DTO
- [x] ASP.NET Core Hub、JWT、REST、SignalR
- [x] EF Core SQLite 模型与事务事件/Outbox
- [x] 结构化 Blackboard、任务状态机、依赖与乐观并发
- [x] 确定性发言调度、冷却与自动轮次预算
- [x] OpenAI-compatible / Anthropic SSE Provider
- [x] Agent 工具循环、工具权限、敏感操作审批、取消与恢复
- [x] 原生 Node Daemon、租约、shell/文件执行、spool 与幂等补报
- [x] AES-GCM Vault、授权与审计
- [x] 私有记忆、SubAgent 创建与提升接口
- [x] Cron / Interval / Event 自动化
- [x] 文件 Skills 与 MCP stdio 工具客户端
- [x] 响应式 Web Observer 与 Avalonia 桌面 Observer
- [x] 单元/集成测试项目、GitHub Actions、Docker 模板

## 待完善

- [x] Hub、Node、Avalonia Release 编译（0 警告）
- [x] 32 项自动化测试全部通过
- [x] 真实 Hub + Node Daemon 端到端注册、租约、shell 执行与结果持久化
- [x] 审批 Web UI 与审计展示
- [x] InitialHive EF migration 与 UTC ticks 持久化
- [x] SSH-only Node 适配器（SSH.NET，Vault 凭据，SHA256 主机密钥固定，真实 sshd 联调）
- [x] Avalonia Android Observer 与 GitHub Actions APK 构建（调试签名侧载）
- [ ] MCP / Skills 插件体系
- [ ] 发言预算跨重启持久化
- [ ] 大文件分片传输与产物完整恢复
- [ ] 依赖漏洞扫描、性能压测与安全复审
- [ ] 更完整的桌面管理编辑功能

## 验证记录（2026-12-25）

- GitHub Actions（提交 `13bcbf3`）：完整编译、测试、漏洞扫描、真实 Hub→Node smoke、Docker 与 Windows/Linux/macOS Node 发布全部通过。后续构建只在 GitHub 执行，不在开发手机本地编译。
- GitHub Actions（提交 `7695910`）：Android Observer Release 编译通过；`v0.1.1` 已发布签名 APK、全部桌面/Node 包和校验和。

- `dotnet test tests/Hive.Tests/Hive.Tests.csproj -c Release`：32/32 通过。
- `python3 scripts/smoke.py`：真实 Hub 认证、原生 Node 注册、租约领取、shell 输出和幂等结果持久化通过。
- `dotnet list Hive.slnx package --vulnerable --include-transitive`：所有项目无已知漏洞。
- 依赖已升级至 .NET 10.0.16、SQLitePCLRaw 3.0.5、Avalonia 12.2.2；NuGet 审计保持开启。
- 尚未使用真实付费模型 Key 做外部 Provider 联调；Provider 的 SSE 协议路径由自动化测试验证，生产代码执行真实 HTTP 调用。

## 设计限制

- 单 Hub 写，不实现分布式共识。
- 成本为估算预算，不是 Provider 实际账单。
- Node 文件工具为内联执行结果，大文件需要分片协议。
- 默认审批保护 bash/write/edit/upload；不应替代操作系统权限和人工审查。
