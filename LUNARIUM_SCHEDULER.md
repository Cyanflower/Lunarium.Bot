# Lunarium.Scheduler 使用说明

> 包版本：以 `src/Directory.Packages.props` 为准（当前锁定 `1.3.1`；本机源码 `~/Projects/Lunarium.Scheduler` 为 `1.3.1`）
> 上游参考：`~/Projects/Lunarium.Scheduler/README.md`、`Example.md`
> 相关文档：[`LUNARIUM_COMMON.md`](./LUNARIUM_COMMON.md)｜[`LUNARIUM_LOGGING.md`](./LUNARIUM_LOGGING.md)

给 agent 的入口：**需要进程内定时任务时先看这里**。`Lunarium.Scheduler` 是基于 Cronos 的轻量级内存调度器，专为 DI（包括 `IHostedService` 内的私有容器）设计。

---

## 1. 这是什么 / 不是什么

**是什么**
- 标准 5 位 Cron 表达式 + 语义化便捷扩展（每天 / 每周 / 每月 / 按小时间隔 / 每小时）
- 同步任务 `IJob` 与异步任务 `IAsyncJob`
- 任务通过 DI 容器创建，自动解析依赖；可直接用于私有容器
- 时区感知（每个任务可单独指定 `TimeZoneInfo`）
- 并发保护（任务未结束时跳过下一次）、异常隔离、最近 10 次执行历史
- 强类型任务快照（`JobInfo` / `GetJobs()` / `GetJob<T>()`）与执行上下文（`JobExecutionContext.Current`）
- 互斥组 / 优先级 / 占用策略（`JobOptions`）
- 进程内运行：**无持久化、无集群协调、无 Web UI**；需要这些请用 Quartz.NET / Hangfire，不要硬塞进本库

引用方式（中央包版本管理，csproj 不写 `Version`）：

```xml
<PackageReference Include="Lunarium.Scheduler" />
```

`Lunarium.Bot.Framework` 已引用该包；仓库内真实消费者是 `Lunarium.Bot.DataCenter` 与 `Lunarium.Bot.Moderation`（均已用 Framework + NuGet `Lunarium.Scheduler`）；新标准参考实现 Ticket 与 `_template` 目前尚未使用。

> 当前锁定的 `1.3.1` 提供 `JobOptions` / `JobBusyPolicy` / `GetJobInfo` / `GetAllJobsInfo`，以及 `JobInfo`、`GetJobs()`、`GetJob<T>()`、`JobExecutionContext.Current`（这些 API 自 `1.3.0` 起提供）。

---

## 2. 核心 API

| 类型 | 命名空间 | 作用 |
| --- | --- | --- |
| `LunariumScheduler` | `Lunarium.Scheduler` | 调度器本体；构造：`new LunariumScheduler(IServiceProvider, ILogger?)` |
| `IJob` | `Lunarium.Scheduler.Interfaces` | 同步任务：`void Execute()` |
| `IAsyncJob` | `Lunarium.Scheduler.Interfaces` | 异步任务：`Task ExecuteAsync()` |
| `SchedulerExtensions` | `Lunarium.Scheduler` | `ScheduleDaily` / `ScheduleWeekly` / `ScheduleMonthly` / `ScheduleInterval` / `ScheduleHourly` 及 `*Async` 版本 |
| `JobOptions` | `Lunarium.Scheduler.Models` | 任务名、时区、互斥组、优先级、占用策略、等待超时 |
| `JobBusyPolicy` | `Lunarium.Scheduler.Models` | `Ignore`（默认）/ `Skip` / `Wait` |
| `JobInfo` / `JobGroupInfo` | `Lunarium.Scheduler.Models` | 公开的只读任务快照；`JobInfo.ToString()` 与 `GetJobInfo(...)` 输出一致 |
| `JobExecutionContext` | `Lunarium.Scheduler.Models` | 执行期间通过 `Current` 读取本次 `ScheduledFor` 与任务快照 |

调度器方法：

| 方法 | 说明 |
| --- | --- |
| `Schedule<TJob>(cron, name?, timeZone?)` / `Schedule<TJob>(cron, JobOptions)` | 注册同步任务，`where TJob : IJob` |
| `ScheduleAsync<TJob>(cron, name?, timeZone?)` / `ScheduleAsync<TJob>(cron, JobOptions)` | 注册异步任务 |
| `ScheduleDaily/Weekly/Monthly/Interval/Hourly[...Async]<TJob>(...)` | 便捷扩展，返回 `LunariumScheduler` 可链式调用；**不支持 `JobOptions`**，需要互斥组时改用 `Schedule*` |
| `Start()` / `Stop()` | 启动 / 停止调度循环（`Stop()` 不取消正在执行的任务） |
| `DisposeAsync()` | 等待任务完成后释放资源；**没有同步 `Dispose()`** |
| `Remove<TJob>()` / `Remove(name)` | 按类型（仅 `IJob`）/ 按名称移除 |
| `GetJobInfo<TJob>()` / `GetJobInfo(name)` / `GetAllJobsInfo()` | 查询格式化任务信息（`GetJobInfo<TJob>` 仅限 `IJob`） |
| `GetJobs()` / `GetJob<TJob>()` / `GetJob(name)` / `IsRunning` | 查询不可变强类型快照（`GetJob<TJob>` 同步/异步任务均可） |
| 动态注册 | `Start()` 之后仍可继续 `Schedule*`，新任务立即被调度 |

Cron 为 **5 位**：`分 时 日 月 周`（周 0 = 周日），例如 `0 4 * * 2` = 每周二 4:00。时区默认 UTC；Linux/macOS 用 IANA ID（`Asia/Shanghai`），注意 DST 可能跳过或重复执行。

---

## 3. 新项目推荐接法（私有容器模式）

> Ticket / `_template` 尚未使用 Scheduler；DataCenter 与 Moderation 已有真实接入（`DataCenterBot.cs` / `ModerationBot.cs` 的私有容器注册、启动时注册并启动、`StopAsync` 停止）可作为参考，但它们仍是部分迁移项目，配置 / 鉴权等其余写法不要照抄。下面按官方 README 与私有容器模式整理。

```csharp
// 1) 任务类：通过构造函数注入依赖，保持轻量
using Lunarium.Scheduler.Interfaces;

public sealed class DailyReportJob : IAsyncJob
{
    private readonly ILogger _logger;
    private readonly ReportService _reports;

    public DailyReportJob(ILogger logger, ReportService reports)
    {
        _logger = logger.ForContext("Jobs.DailyReport");
        _reports = reports;
    }

    public async Task ExecuteAsync()
    {
        // 不要在这里捕获所有异常后吞掉：调度器会记录并继续安排下一次
        await _reports.GenerateAsync();
        _logger.Info("每日报告已生成");
    }
}
```

```csharp
// 2) 在 *BotService.ConfigurePrivateServices 中注册任务与调度器
//    using Lunarium.Logging.Extensions; // ToMicrosoftLogger
new ServiceCollection()
    .AddSingleton(logger) // 已带 RootContext 的 logger
    .AddSingleton<ReportService>()
    .AddSingleton<DailyReportJob>()
    .AddSingleton<LunariumScheduler>(provider =>
        new LunariumScheduler(provider, logger.ToMicrosoftLogger("Scheduler")))
    // ... 其他业务单例
    .BuildServiceProvider();

private readonly LunariumScheduler _scheduler = _privateServices.GetRequiredService<LunariumScheduler>();
```

```csharp
// 3) StartAsync：注册任务并启动
var timeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

_scheduler
    .ScheduleDailyAsync<DailyReportJob>(hour: 4, minute: 0, name: "每日报告", timeZone: timeZone)
    .ScheduleIntervalAsync<HeartbeatJob>(intervalMinutes: 5, name: "心跳检查");

_scheduler.Start();
_logger.Info(_scheduler.GetAllJobsInfo());

// 4) StopAsync：先停调度器并等待任务收尾，再释放私有容器
_scheduler.Stop();
await _scheduler.DisposeAsync();
await (_privateServices as IAsyncDisposable)?.DisposeAsync()!;
```

要点：
- **任务类与它的依赖必须注册在同一个容器**（私有容器就都在私有容器），否则运行时解析失败。
- **不要同时注册到主机容器和私有容器**，否则会出现两个独立调度器实例。
- 调度器只应注册一份，在私有容器里解析后保存为字段。
- 需要互斥 / 优先级 / 占用策略时使用 `Schedule` / `ScheduleAsync` + `JobOptions`：

```csharp
_scheduler.ScheduleAsync<FullSyncJob>("0 * * * *", new JobOptions
{
    Name = "全量同步",
    TimeZone = timeZone,
    Group = "sync",              // 同名 Group 的任务互斥；不设 Group 时 Priority/BusyPolicy 无效
    Priority = 100,              // 数值越大越高
    BusyPolicy = JobBusyPolicy.Skip,
    WaitTimeout = TimeSpan.FromMinutes(1) // 仅 Wait 使用
});
```

- `BusyPolicy`：`Ignore` = 不占门直接并发（默认）；`Skip` = 跳过本次；`Wait` = 排队等待（建议设 `WaitTimeout`，默认 `null` 会一直等）。
- 高优先级只能与低优先级并发执行，**不会中断**正在运行的任务。

---

## 4. 行为约定与踩坑

1. **任务类必须注册到 DI**；同一任务类型重复注册抛 `ArgumentException`（fail-fast）；不同类型同名时后注册被忽略并记警告。
2. **每次执行创建独立 `IServiceScope`**（异步任务使用 `CreateAsyncScope`，仅实现 `IAsyncDisposable` 的 Scoped 服务也能正确释放），不要在任务构造函数里做耗时操作。
3. **任务仍在执行时，下一次调度自动跳过**（不会重入，并记入 `SkippedCount` / 跳过日志）；`IAsyncJob` 仍不接收 `CancellationToken`。
4. **异常隔离**：任务异常由调度器记录，不影响其他任务及下一次调度，失败也会更新 `LastRun`；但没有重试机制，需要重试请在任务内部自行实现。
5. **`Stop()` 不会取消正在执行的任务**；`DisposeAsync()` 会等待其完成。停止顺序是 `Stop()` → `DisposeAsync()` → 释放私有容器。
6. **时区**：每个任务可单独指定；默认 UTC。Linux 上用 IANA 时区 ID。
7. **动态标识别拼进任务名**：任务名用于 `Remove(name)` / `GetJobInfo(name)` / `GetJob(name)`，需要运行期参数请在任务构造函数里从配置或数据读取；空白名称会回退为任务类型名。
8. **`Schedule<TJob>(cron, null)` 有重载歧义**（`name` 与 `JobOptions`）；省略第二个参数或用具名参数 `timeZone:`。
9. **不要用防抖器 / `Task.Delay` 手写 Cron**：周期任务用 Scheduler；只需“合并短时间内的连续触发”才用 `CtsDebouncer` / `DirtyDebouncer`。
10. **任务类型只能实现 `IJob` / `IAsyncJob` 之一**，同时实现会在注册时抛 `ArgumentException`；`1.3.1` 的调度循环为非阻塞派发，跨周期未结束的触发会记跳过，执行期间可读 `JobExecutionContext.Current`。

工具类 / 监控需要任务状态时优先用强类型快照，不要解析 `GetAllJobsInfo()` 文本：

```csharp
var job = _scheduler.GetJob("每日报告"); // 同步/异步均可；GetJob<TJob>() 同理
if (job is not null)
{
    _logger.Info("Next={Next:O} Last={Last:O} Running={Running} Skipped={Skipped}",
        job.NextRun, job.LastRun, job.IsExecuting, job.SkippedCount);
}
```

---

## 5. 本仓库现状

| 项目 | 状态 |
| --- | --- |
| `Lunarium.Bot.Framework` | `HealthMonitoring.cs` 已通过 `RegisterScheduledJobs` / `RunScheduledJobAsync` 接入 `LunariumScheduler`（自动读取任务名与 `NextRun`） |
| `Lunarium.Bot.DataCenter` | 现有真实消费者：Program 四段式 + Framework 私有容器 + `Lunarium.Logging` + `Lunarium.Scheduler`；`SchedulerJob/*` 实现 `IAsyncJob`，`StartAsync` 注册并启动、`StopAsync` 调用 `Stop()`（未调用 `DisposeAsync()`）；剩余 ConfigLoader / AuthUtils / 消息模板仍是旧写法，不要照抄 |
| `Lunarium.Bot.Moderation` | 真实消费者：`CacheMaintenanceJob` / `ModerationCaseArchiveJob`（均为 `IAsyncJob`）在私有容器内按间隔调度，并接入 `HealthMonitor` 任务上报；`StopAsync` 先 `Stop()` 再 `await DisposeAsync()`，随后释放私有容器 |
| `Lunarium.Bot.SearchBot` | 仍引用已删除的 `Lunarium.Bot.Scheduler`，与 NuGet 版 API 不一致，当前无法编译 |
| `Lunarium.Bot.Ticket` / `_template` | 尚未使用 Scheduler；新代码接入请按 §3 的私有容器模式 |

---

## 6. 参考资料

- 上游 README / 示例：`~/Projects/Lunarium.Scheduler/README.md`、`Example.md`
- 上游仓库：<https://github.com/Cyanflower/Lunarium.Scheduler>
- 版本：以 `src/Directory.Packages.props` 为准；本机源码可能与 NuGet 锁定版本不同步
