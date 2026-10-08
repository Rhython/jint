# Implicit Host Continuations

本 fork 包含同步表面 JavaScript 调用异步 C# 宿主操作的实验性扩展，恢复始终在启动 run 的同一个 owner 线程执行。

- [fork 总览与目标框架](docs/fork/README.md)
- [当前功能、API、设计与限制](docs/fork/host-continuations/README.md)

生产启用前须核对支持面、线程所有权及模块生命周期限制；本文仅为入口，不代表一次性构建或审计证明。
