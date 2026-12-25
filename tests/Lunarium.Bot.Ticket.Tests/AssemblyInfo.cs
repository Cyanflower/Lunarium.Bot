using Xunit;

// 涉及环回端口与文件存储的测试串行执行，避免相互干扰。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
