using Xunit;

// RPC 测试会改环境变量并启动本机环回端口，串行执行避免相互干扰。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
