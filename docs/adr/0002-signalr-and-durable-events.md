# ADR 0002：SignalR 通知与持久化事件分离

状态：接受

SignalR 只负责低延迟通知，不作为事实来源。所有重要事件先进入 SQLite outbox，再通知 Observer。客户端断线重连后可查询 REST 历史。

事件分发至少一次，消费者以 EventId 去重。SignalR 默认单实例，多实例部署需 Redis backplane，且不在当前范围。
