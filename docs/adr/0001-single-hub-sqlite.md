# ADR 0001：单 Hub 与 SQLite

状态：接受

Hub 是唯一控制平面。SQLite 是主要持久化存储，开启 WAL、连接池和 Busy Timeout。单实例足以覆盖 1C1G/2C2G 目标，并显著降低运维复杂度。

不实现分布式共识、主控选举或多 Hub 写。未来若需横向扩展，应先解决 outbox 分区、SignalR backplane 和任务所有权，而不是提前引入重型基础设施。
