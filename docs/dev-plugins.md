# C# 插件开发指南（dev-plugins 等价文档）

HfsSharp 的插件是**编译进主程序**的 C# 类型，不再加载 `plugin.js`、不扫描插件目录、不访问在线插件仓库，也不执行 `server_code`。单文件 NativeAOT 产物 `hfs.exe` 就是完整插件宿主；新增插件等于新增源码并重新发布。

## 1. 目录与构建

- 插件源码放在 `src/HfsSharp/Plugins/`，与主程序同项目编译（SDK 默认包含 `*.cs`）。
- 插件静态资源用 `extensions.RegisterStaticAsset(...)` 注册为 `byte[]`，随 exe 链接，不读取磁盘目录。
- 发布命令不变：`pwsh scripts/publish.ps1` 或 `dotnet publish src/HfsSharp/HfsSharp.csproj -c Release -o artifacts/publish`；无需单独插件项目、NuGet 包或运行时依赖。
- 不要为插件引入第二个运行时依赖；`AotAuditTests` 固化了依赖白名单和禁用 API 扫描。

## 2. 生命周期

1. `Program.cs` 启动时用 `PluginManifest.Register(metadata, factory, descriptorFactory)` 显式注册。
2. `PluginHost.StartAsync()` 按 `enable_plugins` / `suspend_plugins` 策略决定是否初始化：
   - 未列出或 `suspend_plugins=true` → `Disabled`，不创建实例、不注册扩展；
   - 列出且未挂起 → 调用 `Configure(extensions)`，再调用 `InitializeAsync(context)`。
3. `ReloadAsync(id)` 先撤回该插件的事件订阅、中间件、路由、静态资源、customHtml section 与翻译，再重新 `Configure` + `ReloadAsync`。
4. `StopAsync()` / `DisposeAsync()` 执行 `UnloadAsync` 并撤回所有扩展。KV 数据不清空，重载后可读回。

`PluginBase.ReloadAsync` 默认实现为 `UnloadAsync` → `InitializeAsync`；插件可覆写。所有生命周期方法都应幂等，并注销自行通过 `context.Events.On` 建立的订阅。

## 3. 插件契约

- `IPlugin`：`Metadata`、`InitializeAsync`、`UnloadAsync`、`ReloadAsync`。
- `PluginBase`：提供默认 `Descriptor`、`Configure`、`UnloadAsync`、`ReloadAsync`。
- `IPluginExtensions`：`Configure(PluginExtensionRegistry)` 注册事件、中间件、路由、静态资源、customHtml sections、翻译与 KV 命名空间。
- `IPluginDescriptor`：`Descriptor` 暴露配置 schema 与 dialog 元数据给管理页。
- `PluginContext`：当前 `HfsConfig` 快照、共享 `EventBus`、调试日志、插件设置与 `HfsStore`。

配置字段通过 `PluginConfigField` 声明，支持 `string` / `number` / `boolean` / `select`、`defaultValue`、`min`/`max`、`xs`、`unit`、`label`、`helperText`、`frontend`、`options`；`PluginConfigSchema.ApplyDefaults` 负责校验与补默认值。`PluginDescriptor.ToJson(lang, translations)` 生成管理页识别的 `config` / `configDialog` JSON，管理 API `get_plugin_schemas` 返回全部注册插件（含禁用项，带 `enabled` / `state`）。

## 4. 清单策略

| 配置项 | 语义 |
|---|---|
| `enable_plugins` | 插件 id 列表（大小写不敏感）。只有列出的插件会初始化；默认 `["antibrute"]` |
| `suspend_plugins` | 全局挂起开关；为 `true` 时所有插件均为 `Disabled` |
| `plugins_config` | 插件配置字典，键为插件 id，值为各字段设置；缺失字段用 schema 默认值 |

`PluginManifestPolicy.IsEnabled(config, id)` 是唯一判定入口。示例插件 id 为 `example`，默认不启用；在启动参数或配置中设置 `enable_plugins=["example"]` 即可启用（`suspend_plugins` 必须为 `false`）。

## 5. 可用扩展

- **事件**：`PluginEventNames` 定义 `app`、`request` / `requestAfter`、`connection`、`attemptingLogin` / `loginAttemptFinished`、`uploadStart` / `uploadFinished`、`deleting` / `vfsChanged` 等。用 `extensions.Subscribe` 订阅可获得同步/异步异常隔离；取消类事件可用 `EventBus.Stop` 或 `EventEmitContext.PreventDefault`。
- **中间件**：`extensions.RegisterMiddleware(id, handler, order)`；before 按 `Order` 升序执行，可设置 `request.Handled` 短路与 `request.After` 后置回调，后置回调逆序执行。
- **路由**：`extensions.RegisterRoute(id, path, handler, order, method)`；`/**` 结尾按前缀匹配，首个返回 `true` 的路由接管请求。
- **静态资源**：`extensions.RegisterStaticAsset(id, path, bytes, contentType)`；通过 `/~/plugins/<id>/<path>` 提供，支持 GET/HEAD、ETag 与 MIME 推断。
- **customHtml sections**：`extensions.RegisterCustomHtmlSection(id, section, provider)`；追加到核心 `CustomHtmlService`，用户 `disable_custom_html` 不影响插件 section。
- **翻译**：`extensions.RegisterTranslations(id, lang, messages)`；查找顺序为区域代码 → 基础语言 → `en` → 原键，语言包以 `plugin.<id>.<key>` 合并进页面 bootstrap。
- **KV**：`extensions.GetKv(id)` 返回 `PluginKvStore`，键空间为 `plugin:kv:<id>:`，支持字符串/字节/`JsonTypeInfo<T>` JSON/批量写入与相对键扫描；数据持久化到 `hfs.blite`，卸载不清空。

## 6. 示例插件

`src/HfsSharp/Plugins/ExamplePlugin.cs` 是最小可编译骨架，演示了：

- `Descriptor` 暴露 `message` / `rank` 两个配置字段与 `xs` dialog；
- 中英文翻译、`demo.ping` 事件订阅、日志中间件；
- 路由 `GET /~/example`、静态资源 `/~/plugins/example/example.txt`、customHtml `footer` section；
- 默认禁用，通过 `enable_plugins` 显式开启后可在管理页 `get_plugin_schemas` 中看到 `enabled: true` 与本地化标签。

## 7. AOT 约束

- 只允许编译期工厂 `Func<IPlugin>`；禁止 `Assembly.Load`、`Assembly.LoadFrom`、`Activator.CreateInstance`、`Type.GetType`、反射扫描、动态生成代码或 JS 引擎。
- 不使用 `new Function`、`node:` 模块、`Process.Start(`、`Encoding.GetEncoding(`、`CodePagesEncodingProvider`、Jint/ClearScript。
- JSON 序列化使用源生成 `HfsJsonContext` 或 `JsonNode` 手工构造；插件配置 JSON 由 `JsonObject` 直接生成，不依赖运行时反射。
- `AotAuditTests` 扫描产品源码中的禁用 token，并校验依赖白名单、内嵌 WebUI 资源与单文件产物；发布后无 AOT 警告。

## 8. 新增插件步骤

1. 在 `src/HfsSharp/Plugins/` 新建类型，继承 `PluginBase`，设置 `Metadata`，按需覆写 `Descriptor` 与 `Configure`。
2. 在 `Program.cs` 的 `PluginHost` 创建前调用 `PluginManifest.Register(...)`，最好同时提供静态 `descriptorFactory`，以便禁用状态也能被管理页识别。
3. 为配置字段、生命周期与扩展点补单元测试；用 `PipelineFixture` 验证路由与页面注入。
4. 运行 `dotnet test` 与 `dotnet publish -c Release`，确认无 AOT 警告；必要时更新 `docs/porting-audit.md` 与 `docs/performance.md`。
