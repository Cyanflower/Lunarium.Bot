using Xunit;

// 测试会启动本机环回 HTTP 服务并共享 LoggerManager，串行执行避免端口/全局状态竞争。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
