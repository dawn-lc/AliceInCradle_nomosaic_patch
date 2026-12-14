using Xunit;

// 用例会改动共享状态（元数据缓存目录、%AppData% 设置、网络、离屏窗口），必须串行
[assembly: CollectionBehavior(DisableTestParallelization = true)]
