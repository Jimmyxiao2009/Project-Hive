# Project Hive

[![Build and test](https://github.com/Jimmyxiao2009/Project-Hive/actions/workflows/ci.yml/badge.svg)](https://github.com/Jimmyxiao2009/Project-Hive/actions/workflows/ci.yml)

GitHub 仓库：https://github.com/Jimmyxiao2009/Project-Hive

发布由 Release Please 管理：main 更新后自动创建 `vX.Y.Z` Tag，随后构建 Hub、Node、Avalonia 桌面端、Android APK 和 GHCR 镜像，并附带校验和发布到 GitHub Releases。Linux/Windows 包独立发布，macOS 和 Android 包通过独立工作流追加，避免单一平台 Runner 排队阻塞其他平台。

**用户是老板，秘书 Queen 负责协调，Worker 是具有独立身份的员工。**

Project Hive 是一个由 C#/.NET 10 构建的通用 Multi-Agent Harness。Hub 常驻服务器，Node 分布式执行，Observer 通过公司工作群观察和协作。它不是多模型聊天套壳。

> 状态：积极开发中的首个可运行版本。当前代码已包含真实模型 Provider、Node 执行、任务与群聊主链路；README 不声称全部长期目标或所有安全验收已经完成。详见 [开发进度](docs/progress.md)。

当前验证：Hub / Node / Avalonia 均为 0 警告编译，32 项自动化测试通过，真实 Hub→Node shell 执行冒烟测试通过，依赖漏洞审计通过。

## 技术栈

- ASP.NET Core 10 / SignalR / EF Core 10 / SQLite WAL
- .NET 10 原生 Node Daemon，Windows / Linux / macOS
- Avalonia 12 桌面/Android Observer + 响应式 Web Observer
- OpenAI Chat Completions、OpenAI-compatible、Anthropic Messages SSE
- AES-256-GCM Vault、JWT、Cron/Interval/Event 自动化

## 已实现的主链路

- 结构化任务状态机、依赖、优先级、版本冲突保护、Blackboard 查询和历史事件。
- 公司工作群、@、回复、Agent 自然协作、流式输出、历史持久化。
- 确定性发言调度：显式 @、回复、职责、订阅、冷却、自动轮次预算。
- Queen 与 Worker 独立身份；临时 SubAgent 创建和常驻提升接口。
- 真实模型工具循环、工具白名单、敏感操作审批、取消与暂停恢复。
- 原生 Node 注册、心跳、租约、shell/文件执行、流式输出、本地 spool 和幂等补报。
- Vault 加密、按 Agent/用途授权、访问审计、日志脱敏。
- 私有记忆、Cron/固定间隔/事件自动化。
- 文件 Skills 按需加载与 MCP stdio 工具客户端。
- Web 与 Avalonia 桌面/Android Observer 的核心页面。

## 快速开始

### 直接运行

需要 .NET 10 SDK。

```bash
export HIVE_ADMIN_PASSWORD='replace-with-a-strong-password'
export HIVE_MODEL_API_KEY='your-model-api-key'
export HIVE_NODE_ENROLLMENT_TOKEN='a-long-random-node-enrollment-secret'
dotnet run --project src/Hive.Server
```

打开 <http://localhost:5080>，用户名 `boss`，密码为 `HIVE_ADMIN_PASSWORD`。

默认模型 Endpoint 是 `https://api.openai.com/v1`，模型 `gpt-4.1-mini`。可通过 `HIVE_MODEL_BASE_URL` 和 `HIVE_MODEL` 环境变量修改，也可在模型页面配置其他 Profile。

### Docker

```bash
cp .env.example .env
# 编辑 .env，至少设置管理员密码、模型 Key 和 JWT 主密钥
docker compose up -d --build
```

### 启动 Node

```bash
HIVE_NODE_ENROLLMENT_TOKEN='same-secret' dotnet run --project src/Hive.Node -- --hub=http://localhost:5080 --id=my-linux --workspace=/path/to/workspace
```

Node 第一次注册返回的 token 保存在本地数据目录。生产使用 TLS，不要把 token 写入版本库。

### 桌面客户端

```bash
dotnet run --project src/Hive.Desktop
```

桌面默认连接 `http://127.0.0.1:5080`。首次使用 Web 登录后，也可通过 `HIVE_ACCESS_TOKEN` / `HIVE_REFRESH_TOKEN` 环境变量启动。

## 测试

```bash
dotnet test
```

测试覆盖任务状态转换、路径防护、发言防循环、Vault 授权与篡改检测、自动化时间计算、执行租约/幂等上报，以及真实 Hub HTTP 认证和 Node 协议。

真实进程与设备联调：

```bash
dotnet build -c Release
python3 scripts/smoke.py
```

## 文档

- [架构](docs/architecture.md)
- [技术选型](docs/tech-selection.md)
- [API](docs/api.md)
- [Node Protocol](docs/node-protocol.md)
- [安全](docs/security.md)
- [部署](docs/deployment.md)
- [开发进度与已知问题](docs/progress.md)
- [架构决策](docs/adr/)

## 路线图边界

SSH-only 设备已实现统一适配（需在 Vault 配置 SSH 私钥或密码，并授权 `hub/ssh`），但尚无真实 SSH 服务器联调记录。

Android Observer 复用 Avalonia UI，登录页可配置 Hub 地址；GitHub Actions 构建并发布可安装 APK。当前 APK 使用调试签名，适合侧载测试，正式应用商店发布需替换为发布签名。

尚未完成：完整 MCP/Skills 插件管理 UI、跨重启发言预算、大规模多 Hub 扩展、大文件分片传输。
