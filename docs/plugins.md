# C# 插件契约、生命周期与扩展点（任务 `hfs-5ecb1c.7.3.1` / `7.3.2`）

HfsSharp 只支持 **编译进主程序** 的 C# 插件。单文件 NativeAOT 产物不包含 JavaScript 引擎、插件目录扫描、程序集动态加载或在线插件下载；增加插件由改代码并完成静态注册实现。

## 契约

- `IPlugin`：`Metadata`、`InitializeAsync`、`UnloadAsync`、`ReloadAsync`。
- `IPluginExtensions`：可选契约，`Configure(PluginExtensionRegistry)` 用于注册事件订阅、中间件与路由；`PluginBase` 已实现并留空，插件按需覆写。
- `PluginBase`：默认 `ReloadAsync` 为 `UnloadAsync` 后 `InitializeAsync`，插件可覆写。
- `PluginContext`：
  - `Config`：当前 `HfsConfig` 快照（只读使用）。
  - `Events`：共享 `EventBus`，用于订阅/触发事件。
  - `Log`：调试日志写入委托。
  - `Settings` / `GetSetting`：该插件自己的字符串配置。
- `PluginMetadata`：大小写不敏感的 `Id`、显示名、版本和描述；`Id` 在清单中唯一。

`IPluginService` / `AdminPluginApi` 仍是管理 API 的禁用占位，后续任务负责将内置插件与生命周期状态接入管理界面。

## 静态注册

在程序启动阶段用显式代码注册工厂，不扫描目录、不使用反射：

```csharp
PluginManifest.Register(
    new PluginMetadata("demo", "Demo", "1.0.0", "示例插件"),
    static () => new DemoPlugin());
```

`PluginHost` 构造时读取 `PluginManifest.Registered`（也可在测试中显式传入注册列表），只通过工厂创建实例。插件程序集已经链接进 `hfs.exe`。

## 生命周期

| 状态 | 含义 |
|---|---|
| `Registered` | 已在清单中，尚未初始化 |
| `Disabled` | 未在 `enable_plugins` 中或全局挂起，未创建实例 |
| `Initializing` | 正在创建实例并执行 `Configure` / `InitializeAsync` |
| `Running` | 初始化成功 |
| `Reloading` | 正在执行已有实例的 `ReloadAsync` |
| `Unloading` | 正在执行 `UnloadAsync` |
| `Stopped` | 已卸载或取消 |
| `Failed` | 初始化/重载/卸载失败，`Error` 保留错误摘要 |

- `StartAsync()`：按注册顺序处理清单；`PluginManifestPolicy` 判定禁用的插件标记为 `Disabled` 且不创建实例。单个插件失败只记录 `Failed`，继续初始化其余插件，服务照常启动。
- `StopAsync()`：对已创建实例调用 `UnloadAsync`；失败也记录状态，不影响其他插件。
- `ReloadAsync(id)`：先移除该插件的扩展注册并重新 `Configure`，再调用已有实例的 `ReloadAsync`；未运行实例退化为初始化。未注册的 id 抛 `PluginNotFoundException`。
- `DisposeAsync()`：进程退出时执行 `StopAsync()`。

`PluginHost` 在初始化失败、重载和卸载时自动调用 `Extensions.RemovePlugin(id)`，撤回该插件的全部事件订阅、中间件与路由。状态只在内存中维护，不持久化；进程重启后由清单重新初始化。插件应把 `UnloadAsync` 实现为幂等。

## 事件契约

`PluginEventNames` 定义规范事件名，与核心服务已发出的字面量保持一致：

| 阶段 | 事件名 | 说明 |
|---|---|---|
| app | `app` | 宿主启动后触发一次（携带 `PluginHost`） |
| request | `request` / `requestAfter` | 请求处理前（可 `PreventDefault` 短路）/ 完成后 |
| connection | `connection` / `connectionClosed` / `connectionNewIp` / `connectionUpdated` | 连接生命周期 |
| loginAttempt | `attemptingLogin` / `loginAttemptFinished` / `finalizingLogin` / `login` / `failedLogin` / `logout` | 登录尝试与结果 |
| upload | `uploadStart` / `uploadFinished` | 上传开始与结束 |
| vfs | `deleting` / `vfsChanged` / `getList` / `dirEntry` / `checkVfsPermission` | VFS 变更（可与核心现有事件订阅互操作；`vfsChanged`、`getList`、`dirEntry`、`checkVfsPermission` 为后续核心接入预留） |

通过 `PluginExtensionRegistry.Subscribe` 订阅的同步或异步处理器具备异常隔离：异常记录到插件调试日志，不中断 `EventBus.Emit` / `EmitAsync`，也不影响其他监听器；`EventBus.Stop` 仍可用于取消类事件。直接调用 `context.Events.On` 的订阅需在 `UnloadAsync` 中自行注销。

## 中间件与路由扩展

`PluginMiddlewarePipeline` 在管线的 `pluginsMiddleware` 阶段执行，顺序固定：

1. `request` 事件（取消则短路核心处理）；
2. 按 `Order` 升序、注册顺序执行中间件 before 逻辑；可设置 `request.Handled = true` 短路并设置 `request.After` 注册后置回调；
3. 若未短路，先尝试插件内嵌静态资源路由 `/~/plugins/<id>/<path>`；
4. 若未短路，按 `Order` 升序、注册顺序匹配路由（`/**` 结尾按前缀匹配，可限定 HTTP 方法），首个返回 `true` 的路由接管请求；
5. 若仍未处理，调用核心处理器 `next()`；
6. 按 before 的**逆序**执行所有 `request.After` 回调；
7. `requestAfter` 事件。

中间件 before、路由、after 与订阅回调的异常均被隔离并记录，不阻断请求链路。中间件/路由注册返回取消订阅委托，卸载插件时由宿主统一清理。

## 配置字段、dialog 元数据与翻译

- `PluginConfigField`：支持 `string` / `number` / `boolean` / `select`，携带 `defaultValue`、`min`/`max`、`xs`、`unit`、`label`、`helperText`、`frontend` 与 `options`；`Normalize` / `ApplyDefaults` 做类型与范围校验并回填默认值，未知键忽略。
- `PluginConfigDialog`：对应 `configDialog`，支持 `maxWidth`、`sx.maxWidth` 与 `title`。
- `PluginDescriptor`：`PluginBase.Descriptor` 默认返回元数据，插件覆写后可暴露 `config` 与 `configDialog`；`ToJson(lang, translations)` 生成管理页识别的 JSON 并解析当前语言的文案。
- `PluginTranslationCatalog`：通过 `extensions.RegisterTranslations(id, lang, messages)` 注册；查找顺序为 `zh-CN` → `zh` → `en` → 原键/回退文案，支持 `{name}` 参数替换。语言包合并到 `LanguageService` 的 `translate` 中，键名为 `plugin.<id>.<key>`，避免与核心词条冲突。
- 管理 API `get_plugin_schemas?lang=zh` 返回只读 `list`（每个元素为 `PluginDescriptor.ToJson`）以及当前禁用状态；重载/卸载时由 `PluginHost` 自动撤回描述符与翻译。

## BLite KV、静态资源与 customHtml sections

- `extensions.GetKv(pluginId)` 返回 `PluginKvStore`：所有键转义后写入 `plugin:kv:<id>:` 命名空间，支持字符串/字节/JSON（`JsonTypeInfo<T>`）/批量写入与相对键扫描；不同插件与核心键空间互不干扰，数据随 `hfs.blite` 持久化，卸载不清空。
- `extensions.RegisterStaticAsset(pluginId, path, bytes, contentType)`：编译进 exe 的资源通过 `/~/plugins/<id>/<path>` 提供，支持 GET/HEAD、ETag、`Cache-Control` 与 MIME 推断；路径拒绝 `..`、反斜杠和空段，资源只属于注册的插件。
- `extensions.RegisterCustomHtmlSection(pluginId, section, provider)`：按 section 名追加到核心 `CustomHtmlService`；即使 `disable_custom_html` 关闭用户 custom.html，插件 section 仍生效（与 HFS `getSection` 一致）。内容提供器异常被隔离记录，不阻断页面。
- 静态资源、section 注册、事件订阅、路由与翻译都在 `ReloadAsync` / `UnloadAsync` 时由 `PluginHost` 统一撤回；KV 数据保留以便下次重载恢复。

## 示例骨架

```csharp
using System.Text.Json.Nodes;
using HfsSharp.Plugins;

public sealed class DemoPlugin : PluginBase
{
    private PluginContext? _context;

    public override PluginMetadata Metadata { get; } =
        new("demo", "Demo", "1.0.0", "示例插件");

    public override PluginDescriptor Descriptor => new(Metadata, "示例插件",
        new PluginConfigSchema(
            [
                new PluginConfigField("delay", PluginConfigFieldType.Number,
                    JsonValue.Create(5), label: "delay", min: 1, max: 60, unit: "seconds"),
                new PluginConfigField("mode", PluginConfigFieldType.Select,
                    JsonValue.Create("auto"), label: "mode",
                    options: [new PluginConfigOption("auto", "mode.auto"), new PluginConfigOption("manual", "mode.manual")]),
            ],
            new PluginConfigDialog(maxWidth: "xs")));

    public override void Configure(PluginExtensionRegistry extensions)
    {
        extensions.RegisterTranslations(Metadata.Id, "en",
            new Dictionary<string, string> { ["delay"] = "Delay", ["mode"] = "Mode", ["mode.auto"] = "Auto", ["mode.manual"] = "Manual" });
        extensions.RegisterTranslations(Metadata.Id, "zh",
            new Dictionary<string, string> { ["delay"] = "延迟", ["mode"] = "模式", ["mode.auto"] = "自动", ["mode.manual"] = "手动" });
        extensions.GetKv(Metadata.Id).SetString("last-run", DateTimeOffset.UtcNow.ToString("O"));
        extensions.RegisterStaticAsset(Metadata.Id, "main.js", "console.log('demo')"u8.ToArray(), "text/javascript");
        extensions.RegisterCustomHtmlSection(Metadata.Id, "afterList", () => "<div>demo</div>");
        extensions.Subscribe<string>(Metadata.Id, "demo.ping",
            message => _context?.Log("ping: " + message));
        extensions.RegisterRoute(Metadata.Id, "/demo/**", (context, state, ct) =>
        {
            context.Response.StatusCode = 200;
            return Task.FromResult(true);
        }, order: 10, method: "GET");
    }

    public override Task InitializeAsync(PluginContext context, CancellationToken cancellationToken = default)
    {
        _context = context;
        return Task.CompletedTask;
    }

    public override Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        _context = null;
        return Task.CompletedTask;
    }
}
```

## 内置插件：antibrute

`AntiBrutePlugin`（id `antibrute`，版本 `3.3`）在 `Program.cs` 显式注册，默认随 `enable_plugins` 启用。它只向管理页暴露与 `ref/plugins/antibrute/plugin.js` 对齐的配置 schema；实际的递增延迟、失败封禁、per-IP/account/global 队列与 `exclude` 判断由 `SecurityService.AntiBrute` 承担。安全服务通过 `PluginManifestPolicy` 读取相同的启用策略，插件被禁用或全局挂起时不再拦截登录。

配置项保持原插件键名与默认值：`increment=5`、`max=60`、`blockAfter=100`、`blockForHours=24`、`exclude=""`、`maxQueuePerIp=32`、`maxQueuePerAccount=16`、`maxQueueGlobal=512`；范围与 `xs` 布局也与原 `exports.config` 一致。配置的实时生效仍由 `plugins_config` 订阅处理。

## 内置插件：download-counter

`DownloadCounterPlugin`（id `download-counter`，版本 `6.4`）编译期注册，默认不启用；把 `download-counter` 加入 `enable_plugins` 后开始计数。计数写入插件专属 BLite 键空间 `plugin:kv:download-counter:`，键为先 URL 解码再转小写的 URI；过长键用 SHA-256 摘要，避免超过存储层键长限制。

- 普通文件：中间件 after 回调仅在响应状态 <300、非 GUI、非 `download_counter_ignore` 且包含最后一字节时递增一次。
- ZIP/归档：`archives=true` 时按实际写入 ZIP 的文件路径分别计数，目录项不计；`archives=false` 时跳过。
- 列表展示：`FileBrowserService` 在序列化 `dirEntry` 时发出事件，插件按 `listUri + entryName` 回填 `hits`；`where` 配置（`list` / `menu`）保留给前端展示阶段使用。
- 配置项与原插件一致：`where` 默认 `menu`、`archives` 默认 `true`，dialog 使用 `sx.maxWidth='20em'`。

## 内置插件：list-uploader

`ListUploaderPlugin`（id `list-uploader`，版本 `1.0`）编译期注册，默认不启用；加入 `enable_plugins` 后生效。`get_file_details` 读取 `upload-owner:` 键空间与文件 `uploader` 属性，并发出 `fileDetails` 事件；插件按 `display` 配置生成 `uploader` 字段供前端渲染。

- `display` 可选 `ip`、`user`、`ip+user`（默认）、`tooltip`，并保留 `frontend: true`；dialog 使用 `sx.maxWidth='20em'`。
- 用户名优先取 `UploadMeta`，缺失时回退到 `UploadOwner`；IP 仅管理员可见，非管理员在 `ip` 模式下不显示上传者。
- `tooltip` 模式输出 `iconOnly=true` 并把完整文本放入 `tooltip`；其余模式输出可直接显示的 `text`。

编译期保证：示例骨架与内置插件都随项目编译（测试中也有一份实现），不引入 `Assembly.Load`、`Activator.CreateInstance`、`new Function` 或任何 JS 运行时。完整开发、清单策略与 AOT 约束见 [docs/dev-plugins.md](dev-plugins.md)。
