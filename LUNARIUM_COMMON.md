# Lunarium.Common 使用说明

> 包版本：以 `src/Directory.Packages.props` 为准（当前 `2.1.0`）
> 本机源码 / 完整文档：`~/Projects/Lunarium.Common`（`docs/README.md`、`docs/api/`、`docs/examples/`）
> 相关文档：[`LUNARIUM_LOGGING.md`](./LUNARIUM_LOGGING.md)｜[`LUNARIUM_SCHEDULER.md`](./LUNARIUM_SCHEDULER.md)

给 agent 的入口：**需要下面这些基础能力时，先确认 `Lunarium.Common` 是否已有，不要重新造轮子。**

---

## 1. 这是什么

零外部依赖、AOT / 裁剪兼容（`IsAotCompatible` / `IsTrimmable`）的公共类库，按命名空间分模块，**同一个程序集，不拆包**。

引用方式（中央包版本管理，csproj 不写 `Version`）：

```xml
<PackageReference Include="Lunarium.Common" />
```

`Lunarium.Bot.Framework` 已依赖它，新 bot 引用 Framework 后即可直接使用；不要另写一套等价的 EnvVar / 存储 / 防抖 / 缓存实现。

---

## 2. 模块一览

| 模块（命名空间） | 公开类型 | 解决什么 |
| --- | --- | --- |
| `Lunarium.Common` | `Alphabet` | 常用字符集常量（Base16/32/36/62、UrlSafe、HumanReadable 等） |
| `Lunarium.Common` | `EnvVar` | 环境变量读取 / 写入 / 删除 + 类型化解析 |
| `Lunarium.Common.Net` | `ProxyUrl`、`EnvUrl` | 代理配置与环境 URL，转为 `IWebProxy` / `Uri` |
| `Lunarium.Common.UID` | `NanoId`、`LocalSnowflake` | 随机短 ID / 单机雪花 ID |
| `Lunarium.Common.Debounce` | `Debouncer`、`DirtyDebouncer`、`CtsDebouncer` | 轮询脏标记防抖 / 取消令牌尾沿防抖 |
| `Lunarium.Common.Storage` | `KeyValueStore`、`DocumentStore<T>`、`StoreFileCorruptException` | 标量 KV 存储 / 单文档强类型 JSON 存储 |
| `Lunarium.Common.Caching` | `ICache<K,V>`、`LruCache`、`FifoCache`、`LfuCache` | 定容内存缓存（LRU / FIFO / LFU） |
| `Lunarium.Common.Collections` | `RingBuffer<T>` | 定长环形缓冲区（写满覆盖最旧） |

**它不提供**：DI 容器、日志、数据库、分布式协调、通用 JSON 封装。需要这些请分别用 `Lunarium.Bot.Framework` / `Lunarium.Logging` / `Lunarium.Scheduler` 或 BCL。

---

## 3. 按任务选型与用法

### 3.1 环境变量、代理、URL

```csharp
using Lunarium.Common;
using Lunarium.Common.Net;

// 必填缺失/空白 → InvalidOperationException
var token = EnvVar.GetRequired("TICKET_BOT_TOKEN");
string? raw = EnvVar.Get("OPTIONAL_VAR")?.Value; // 未设置或空白 → null
int timeout = EnvVar.GetRequired("TIMEOUT").As(30);
bool enabled = EnvVar.GetRequired("FEATURE_X").As<bool>(); // 宽松布尔：1/yes/on、0/no/off
LogLevel level = EnvVar.Get("FILE_LOG_LEVEL")?.AsEnum<LogLevel>(defaultValue: LogLevel.Info) ?? LogLevel.Info;
DayOfWeek day = EnvVar.GetRequired("REPORT_DAY").RequiredAsEnum<DayOfWeek>(); // 拒绝未定义值

ProxyUrl? proxy = ProxyUrl.FromEnvironment(); // 默认依次读 http_proxy → HTTP_PROXY
Uri? api = EnvUrl.FromEnvironment("API_BASE_URL")?.ToUri(); // 无默认变量名，必须显式指定
```

要点：
- `EnvVar.ToString()` 只返回**变量名**（防止日志泄露密钥），取值必须用 `.Value`；没有隐式 `string` 转换。
- `Set` 拒绝空白值；清空只能用 `Unset`。
- `ProxyUrl.FromEnvironment()` 默认小写优先；也可显式传变量名。
- `ProxyUrl` / `EnvUrl` 直接 `new` 只校验非空白，`ToUri()` 才可能抛 `UriFormatException`。
- `As<bool>` 与 `bool.TryParse` 不同：接受宽松字面量；需要自定义字面量用 `AsBoolean`。

### 3.2 ID 与字符集

```csharp
using Lunarium.Common;
using Lunarium.Common.UID;

string token = NanoId.Generate();                         // 默认 21 字符，Alphabet.UrlSafe
string code = NanoId.Generate(12, Alphabet.HumanReadable); // 防混淆字符集
byte[] utf8 = NanoId.GenerateUtf8(10);                    // 直接输出 UTF-8 字节
long id = LocalSnowflake.NextId();
DateTimeOffset created = LocalSnowflake.ExtractTime(id);
```

| | `NanoId` | `LocalSnowflake` |
| --- | --- | --- |
| 输出 | 字符串 / UTF-8 字节 | 64 位 `long` |
| 排序 / 时间 | 无 | 进程内单调递增，可从 ID 解算时间 |
| 多进程 | 靠随机性，实践可用 | **无 node id，多进程可能重复** |

- 需要跨进程/多机全局唯一 → 两者都不保证，需加节点前缀或换方案。
- `Alphabet` 常量可直接传给 `NanoId.Generate`（长度 1~256；UTF-8 重载要求 ASCII）。

### 3.3 防抖

```csharp
using Lunarium.Common.Debounce;

// 尾沿防抖：最后一次 Invoke 之后 delay 触发
await using var cts = Debouncer.CreateCts(
    async ct => await SaveAsync(ct),
    TimeSpan.FromMilliseconds(500),
    new CtsDebouncer.Options { MaxWait = TimeSpan.FromSeconds(5) });
cts.Invoke();

// 脏标记防抖：按固定周期检查，有脏数据才执行
await using var dirty = Debouncer.CreateDirty(
    async ct => await SaveAsync(ct),
    TimeSpan.FromSeconds(5));
dirty.MarkDirty();
```

| | `CtsDebouncer` | `DirtyDebouncer` |
| --- | --- | --- |
| 触发 | 每次 `Invoke`，取消上一次延迟 | `MarkDirty` 置脏，按 `interval` 轮询 |
| 最长等待 | `Options.MaxWait` | 固定轮询 |
| 适合 | 搜索输入、频繁配置变更 | 周期落盘、批量脏状态 |

- action 串行执行；取消令牌始终是调用方传入的 `ActionCancellationToken`，防抖器不会取消它。
- 异常走 `Options.OnError`（默认 `SafeOnError = true` 吞掉回调自身异常）。
- 优雅收尾用 `DisposeAsync()`；同步 `Dispose()` 不等待在途 / 最后落盘。

### 3.4 持久化：`KeyValueStore` vs `DocumentStore<T>`

| | `KeyValueStore` | `DocumentStore<T>` |
| --- | --- | --- |
| 数据形态 | 标量键值（`string`/`int`/`long`/`short`/`uint`/`ulong`/`double`/`float`/`bool`） | 单个强类型 JSON 文档（`class, new()`） |
| 读写 | `Get<T>` / `Set<T>` / `Remove` | `Read()` / `Set` / `Update` |
| 序列化 | 库内源生成，无需配置 | **调用方必须提供源生成 `JsonTypeInfo<T>`** |
| 默认目录 | `{AppContext.BaseDirectory}/KeyValueStore/{name}.json` | `{AppContext.BaseDirectory}/DocumentStore/{name}.json` |
| 适合 | 计数器、开关、小型状态（≤ 8 MB） | 状态文档、复杂对象树、配置 |

```csharp
using Lunarium.Common.Storage;

// 标量 KV
await using var cache = new KeyValueStore(
    cacheNamespace: "bot-state",
    storageDirectory: "/var/lib/lunarium", // 容器/只读目录必须显式指定可写目录
    logError: ex => logger.Error(ex, "KeyValueStore 写盘失败"),
    allowCorruptRebuild: true);

cache.Set<int>("last-id", 42);
int last = cache.Get("last-id", 0);
await cache.FlushAsync(); // 关键检查点立即落盘

// 单文档
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(BotState))]
internal partial class BotStateJsonContext : JsonSerializerContext;

await using var store = new DocumentStore<BotState>(
    documentName: "BotState",
    typeInfo: BotStateJsonContext.Default.BotState,
    storageDirectory: "/var/lib/lunarium",
    logError: ex => logger.Error(ex, "BotState 落盘失败"),
    allowCorruptRebuild: true);

store.Update(state =>
{
    state.Counter++;
    return state;
});
await store.FlushAsync();
```

要点（容易踩）：
- **5 秒防抖落盘**：`Set` / `Update` 只改内存并标脏，崩溃可能丢最后约 5 秒；关键点显式 `FlushAsync()`，退出用 `await using` / `DisposeAsync()`（没有同步 `Dispose`）。
- `KeyValueStore` 只支持上表 9 种标量；`DateTime` / `decimal` / 枚举 / `Guid` 会抛 `NotSupportedException`。
- `DocumentStore<T>` 的 `Read()` 返回**深拷贝**，改了不会自动保存，必须 `Set` / `Update`；`Update` 的 `transform` 在锁内执行，保持短小、不要做 I/O。
- 两者都不做业务校验；写盘失败只通过构造参数 `logError` 报告，生产环境务必传入。
- `allowCorruptRebuild: true` 必须同时传 `logError`；损坏文件会改名为 `*.corrupt-yyyyMMddHHmmss`。
- 显式 `storageDirectory` 时文件直接落在该目录下，不追加子目录；相对路径以 `AppContext.BaseDirectory` 为基准。
- 同一文件路径全进程只能有一个实例（两种存储共享注册表），重复构造抛 `InvalidOperationException`。
- AOT / 裁剪下禁止反射重载：`JsonSerializer.Serialize(value, options)` 等会触发 IL2026/IL3050；`DocumentStore<T>` 的 `T` 必须登记在调用方 `JsonSerializerContext`。

### 3.5 缓存与环形缓冲

```csharp
using Lunarium.Common.Caching;
using Lunarium.Common.Collections;

ICache<string, int> cache = new LruCache<string, int>(capacity: 256);
cache.Set("a", 1);
if (cache.TryGetValue("a", out int value)) { /* ... */ }
CacheEntry<string, int>? evicted = cache.Set("b", 2); // 容量满时返回被淘汰条目

var recent = new RingBuffer<string>(capacity: 3);
recent.Push("a");
string[] newest = recent.PeekNewest(2);
```

- `LruCache` 淘汰最久未使用，`FifoCache` 淘汰最早插入，`LfuCache` 淘汰访问次数最少；共享 `ICache<K,V>`，可直接互换。
- 读命中会改变 LRU / LFU 顺序，因此读并发也走锁。
- 明确**不提供**：枚举、`GetOrAdd`、TTL、淘汰回调、命中统计、动态调容量。
- `RingBuffer<T>` 只支持定长写入与顺序读取，不按键查找；`Push(item, out evicted)` 可拿被覆盖元素。

---

## 4. 本仓库已确立的用法

| 位置 | 用法 |
| --- | --- |
| `src/Lunarium.Bot.Ticket/Program.cs`、`Archive/Program.cs` | `ProxyUrl.FromEnvironment()`、`EnvVar.GetRequired("<BOT>_TOKEN")` |
| `src/Lunarium.Bot.Ticket/LogConfigurator.cs` | `EnvVar.Get("FILE_LOG_LEVEL")?.AsEnum<LogLevel>(...)` |
| `src/Lunarium.Bot.Ticket/TicketService/TicketManager.cs` | `KeyValueStore` 存发号器；发号后**立即 `FlushAsync()`**，启动时与磁盘对账，防止崩溃丢号导致工单号复用 |
| `src/Lunarium.Bot.Archive/ArchiveBot.cs` | 私有容器注册 `KeyValueStore` 与多个 `DocumentStore<T>`：传 `logError`、`allowCorruptRebuild: true`、源生成 `JsonTypeInfo<T>` |
| `src/Lunarium.Bot.Archive/Archiver/ThreadLockService.cs` | `DocumentStore<T>` 在服务内维护内存索引，锁内 `Set`、锁外 `await FlushAsync()` |
| `src/Lunarium.Bot.Framework/Interaction/SessionManager.cs` | `NanoId.Generate` 生成会话 ID |
| `src/Lunarium.Bot.Ticket/AppInteraction/*` | `using var track = _logger.BeginTrack(NanoId.GenerateUtf8(10))` 做请求追踪 |

相关规范：`project_style.md` §7（持久化用 `DocumentStore<T>` + 源生成上下文）、§10（BCL 坑）。

---

## 5. 速查（给 agent 的判断顺序）

1. 要读环境变量 / 代理 → `EnvVar` / `ProxyUrl`，不要手写 `Environment.GetEnvironmentVariable`。
2. 要随机 ID / 追踪 ID → `NanoId`；单机有序 ID → `LocalSnowflake`。
3. 要持久化轻量状态 → 标量用 `KeyValueStore`，结构化文档用 `DocumentStore<T>` + 源生成上下文。
4. 要防抖 / 定时落盘 → `CtsDebouncer` / `DirtyDebouncer`；周期定时任务用 `Lunarium.Scheduler`，不要用防抖器凑 Cron。
5. 要内存缓存 / 最近 N 条 → `LruCache`（或 FIFO/LFU）/ `RingBuffer<T>`。
6. 以上都没有的再考虑 BCL / 新代码；新增通用设施应放 `Lunarium.Bot.Framework` 或向上游库提，不要在本仓库复制一份。

---

## 6. 参考资料

- 上游文档：`~/Projects/Lunarium.Common/docs/README.md`（选型与边界）、`docs/api/`（逐成员 API）、`docs/examples/`（可运行示例）
- 上游仓库：<https://github.com/Cyanflower/Lunarium.Common>
- 版本：以 `src/Directory.Packages.props` 为准；升级时不要顺手改业务代码
