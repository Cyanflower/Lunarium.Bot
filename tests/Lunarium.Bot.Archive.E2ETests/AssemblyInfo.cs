using Xunit;

// E2E 测试共享一个测试服进程和临时频道，必须串行执行。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
