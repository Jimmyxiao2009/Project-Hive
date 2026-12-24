# 技术选型

调研日期：2026-12-25。实现状态以 README 和开发进度为准。

## 决策表

| 领域 | 选择 | 理由 |
|---|---|---|
| 运行时 | .NET 10 LTS | 截至调研日受支持至 2028-11-14；统一 C# 语言和跨平台运行时 |
| Hub | ASP.NET Core Minimal API + MVC 控制器 | 轻量、成熟、可测试，支持 WebSocket 回退 |
| 实时 | SignalR | 原生 .NET/JS 客户端，WebSocket 优先，自动重连与分组 |
| 桌面 | Avalonia 12 + Fluent | 跨 Windows/Linux/macOS，原创 UI，不依赖平台 UI |
| 手机浏览器 | 原生 HTML/CSS/JS | 低资源、响应式、无重型 SPA 构建链 |
| ORM | EF Core 10 + SQLite | 单文件持久化、迁移、事务、WAL，适合廉价 VPS |
| Provider | 自研 HTTP/SSE 适配 | 统一模型抽象，兼容 OpenAI-compatible 与 Anthropic，避免供应商锁定 |
| 调度 | 自研有界队列 + Cronos | 调度逻辑简单，避免引入独立调度服务器 |
| 加密 | AES-GCM + PBKDF2 | 主密钥加密 Vault，密码使用 210k 次 PBKDF2-SHA256 |
| 测试 | xUnit + WebApplicationFactory | 真实 HTTP、SQLite、认证与 Node 协议集成测试 |
| 部署 | Docker / 直接运行 / Caddy TLS | 无 Kubernetes，适应 1C1G |

## 官方依据

- [.NET 支持策略](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)：.NET 10 为 LTS，支持至 2028-11-14。
- [Avalonia 文档](https://docs.avaloniaui.net/)：当前文档为 Avalonia 12，支持桌面和 WebAssembly；本项目桌面使用 Avalonia，手机使用轻量 Web。
- [SignalR 介绍](https://learn.microsoft.com/aspnet/core/signalr/introduction)：跨平台、WebSocket 优先、可靠回退。
- [EF Core 迁移](https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying)：支持迁移脚本和 migration bundle。
- [OpenAI .NET SDK](https://github.com/openai/openai-dotnet)：官方 SDK 存在，但本项目直接调用稳定 Chat Completions/Messages 协议，避免 Responses API 对 Provider 兼容性的更高要求。
- [OpenAI Responses 迁移指南](https://platform.openai.com/docs/guides/responses-vs-chat-completions)：新项目推荐 Responses；Hive 优先 OpenAI-compatible 生态，选择更广兼容的 Chat Completions，保留后续 Provider 扩展点。
- [Anthropic tool streaming](https://docs.anthropic.com/en/docs/agents-and-tools/tool-use/fine-grained-tool-streaming)：增量 JSON 可能不完整，Runtime 在调用前聚合并验证。

## 为什么不直接使用现成 Agent Framework

Hive 的核心是公司式群聊、确定性调度、设备租约、断线 spool、结构化 Blackboard 和 Vault 权限。这些需要明确拥有状态机和数据模型。通用 Agent Framework 可作为未来模型适配插件，但不能替代本项目的领域层。
