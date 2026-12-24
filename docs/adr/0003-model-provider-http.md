# ADR 0003：统一 Provider HTTP 适配

状态：接受

Runtime 使用内部 `ModelRequest/ModelMessage/ModelChunk/ToolCall` 协议。OpenAI-compatible 和 Anthropic 适配器负责协议转换。生产不依赖模型输出自然语言来改变状态。

选择 Chat Completions 而非强制 Responses API，是为了兼容大量 OpenAI-compatible 服务。后续可增加 Responses Provider 而不改 Runtime。
