# HFS → C# 移植：脚本与 Node 依赖审计（任务 hfs-5ecb1c.7.1）

审计范围：`ref/hfs-3.4.3code/src/*.ts`（共 87 个服务端模块）、`ref/hfs-3.4.3code/src/statWorker.js`、`ref/plugins/*`（自带 JS 插件）。
方法：扫描所有 `import` / `require` / 动态执行点，逐项标注用途、C# 替代方案与负责任务。

## 1. 结论摘要

1. **真正的“执行用户 JavaScript”只有两处**，且都不在 NativeAOT 能力范围内：
   - `server_code` 配置：`src/plugins.ts:409` 用 `new Function('exports,require', code)(res, require)` 把用户写的 JS 当插件跑（分段规则见 `src/serverCode.ts`，后台编辑入口 `admin/src/OptionsPage.ts:311`）。
   - JS 插件体系：`src/plugins.ts` 动态 `require`/`import` 插件目录下的 `plugin.js`（含 `api.require('./makeQ')` 等相对模块），以及在线插件下载/更新。
   **处理**：剥离（`hfs-5ecb1c.7.2`）；后续改 C# 插件体系（`hfs-5ecb1c.7.3`）；自带三个 JS 插件全部用 C# 重写（`hfs-5ecb1c.7.4`）。
2. `src/searchPattern.ts` 使用 `node:vm` 的 `Script.runInContext(..., { timeout })` 执行搜索通配符匹配器，**不是用户脚本**，仅用于给正则匹配加超时。**处理**：C# 改为自定义匹配器 + 超时控制（`hfs-5ecb1c.2.4`）。
3. `src/statWorker.js` 使用 `worker_threads` 在独立线程同步 `statSync` 避免占满 libuv 线程池，属于内部实现。**处理**：C# 直接用 `Task.Run`/专用线程 + `FileInfo` + 超时（`hfs-5ecb1c.6.6`）。
4. 其余依赖（Koa、lodash、busboy、yazl、unzipper、iconv-lite、fswin、fs-x-attributes、ip2location-nodejs、nat-upnp、acme-client、node-forge、tssrp6a、fast-xml-parser、xxhashjs、yaml 等）均是普通库或原生模块，有明确的 .NET / Windows API 替代，**不涉及动态代码加载**。
5. 浏览器端 JS（`customHtml` 的 `script` 分区、插件 `frontend_js`、`public/main.js`）在浏览器执行，服务端只需静态下发文本，不受 AOT 影响；由 Quasar 前端与注入契约承接（`5.2`、`5.3~5.7`、`5.8`）。
6. `src/commands.ts` 的交互式控制台命令（`node:readline`，如 `config`、`create-admin`、`status`、`transfers` 等）按用户要求从移植范围移除，不再实现。

## 2. 脚本 / 动态代码执行点

| 位置 | 功能 | 性质 | 处理方式 | 任务 |
|---|---|---|---|---|
| `plugins.ts:404-424`、`plugins.ts:169`、`plugins.ts:294/395`、`serverCode.ts` | `server_code` 配置分段执行用户 JS（`new Function`） | 用户脚本 | 配置字段保留读取但忽略并记警告；管理后台移除/禁用编辑器并提示 | `7.2`、`5.5`（占位页） |
| `plugins.ts:605`、`plugins.ts:740-750`、`pluginCatalog.ts`、`github.ts`（插件部分） | `plugin.js` 动态 require/import、在线插件索引/下载/更新、评分/使用统计 `pluginUsage.ts` | 用户/第三方脚本 | 移除 JS 加载与在线插件流程；改为 C# 插件体系（编译进主程序静态注册） | `7.2`、`7.3` |
| `plugins.ts:409` 的 `require('./makeQ')`、`makeQ.ts` | 插件依赖的并发队列工具 | 插件 API 组成 | C# 插件 API 提供等价队列/限流原语 | `7.3` |
| `searchPattern.ts` 的 `node:vm` `Script` | 搜索通配符匹配耗时超时 | 内部实现（非用户脚本） | 自研通配符/正则匹配器 + 超时；不移植 `node:vm` | `2.4` |
| `stat.ts` + `statWorker.js`（`worker_threads`） | UNC/慢盘 stat 放 Worker 线程避免阻塞 | 内部实现 | 线程池任务 + `FileInfo`/`File.Exists` + 超时取消 | `6.6` |
| `basicWeb.ts` | 无 JS 降级页 | 服务端 HTML 生成（TS 代码，非脚本引擎） | C# 重写为 `BasicWeb` 页面渲染 | `5.8` |
| `customHtml.ts` 的 `script` 分区、`frontend_js` | 下发到浏览器的自定义 JS | 浏览器端脚本 | 按文本注入单文件页面，服务端不执行 | `5.2`、`5.8` |
| `ref/plugins/*/public/main.js` | 插件前端脚本 | 浏览器端脚本 | Quasar 前端组件替代（list-uploader 等）；插件前端扩展机制在设计内 | `7.3`、`7.4`、`5.6/5.7` |
| `serveGuiFiles.ts:238` 的 `import('koa-better-http-proxy')` | 仅 `DEV` 模式下代理 Vite 开发服务器 | 开发期动态 import | 不移植（开发期用 Vite 自身 `server.proxy`） | 不移植 |

## 3. npm 依赖替代清单

| npm 包 | 使用模块 | 用途 | C# 替代 | 任务 | 状态/备注 |
|---|---|---|---|---|---|
| `koa`、`koa-mount`、`koa-compress`、`koa-session`、`koa-better-http-proxy` | 管线、`serveGuiFiles.ts`（DEV 代理） | Web 框架/压缩/会话/开发代理 | Kestrel `HfsPipeline`、`ResponseCompression`、自研 session；开发代理不移植 | `2.1`、`1.4`、`3.2` | 管线与压缩已完成 |
| `limiter` | `ThrottledStream.ts` | 令牌桶限速 | 自研 `TokenBucket`/`ThrottleGroup` | `1.4` | 已完成 |
| `lodash` | 多数模块 | 通用工具 | .NET BCL / 自研 | 各任务 | — |
| `minimist` | `argv.ts`、`const.ts` | CLI 参数解析 | `ConfigStartup` | `1.3` | 已完成 |
| `mime-types` | `serveFile.ts` | MIME 识别 | `FileExtensionContentTypeProvider` + `mime` 覆盖 | `1.4` | 已完成 |
| `picomatch` | `cross.ts`、`searchPattern.ts` | 通配符匹配 | `GlobMatcher`；搜索模式走 `2.4` | `1.4`、`2.4` | 基础匹配已完成 |
| `yaml` | `config.ts`、`commands.ts` | config.yaml 读写 | 新配置存 BLite；旧配置导入按用户要求移除 | `1.3` | 不引入运行时 YAML 依赖 |
| `@rejetto/kvstorage` | `persistence.ts`、`fileAttr.ts`、`ips.ts`、`uploadOwners.ts`、`plugins.ts` | JSONL kv 存储 | `HfsStore`（BLite）；旧数据兼容与迁移按用户要求移除 | `1.2` | 底层 BLite 存储完成，迁移功能不实现 |
| `busboy` | `multipartUpload.ts` | 流式 multipart 解析 | 自研/ASP.NET Core 流式 multipart reader（不整包入内存） | `2.5` | — |
| `yazl` | `log.ts`（日志 zip） | ZIP 打包 | `System.IO.Compression.ZipArchive` | `1.4` | 已完成 |
| `unzipper` | `util-files.ts`、`geo.ts` | 解压 geoip 包 | `ZipArchive` | `3.3` | — |
| `crc-32` | `QuickZipStream.ts` | ZIP CRC32 | `System.IO.Hashing.Crc32`（或自实现） | `2.4` | — |
| `xxhashjs` | `serveGuiAndSharedFiles.ts:196-208` | `upload-temp-hash` 内容哈希 | `System.IO.Hashing.XxHash32` 或自实现 xxHash32 | `2.5` | — |
| `iconv-lite` | `comments.ts`、`serveFile.ts` | descript.ion 编码、ASCII 回退 | `Encoding` + `CodePagesEncodingProvider`（需确认 AOT 下注册，Win 平台可用） | `6.6`、`2.6` | — |
| `fswin` | `vfs.ts:221/366`、`walkDir.ts:87`、`webdav.ts:643` | Windows 隐藏属性、长路径转换、属性读写 | P/Invoke 源生成（`GetFileAttributesW`/`FindFirstFileW`/`LongPath`） | `6.6` | — |
| `fs-x-attributes` | `fileAttr.ts` | NTFS 备用数据流读写（`user.hfs.*`） | `FileStream`/`File` 的 `path:stream` 语法或 `FindFirstStreamW`/`CreateFileW` | `6.6`、`2.6` | 有 BLite 回退存储 |
| `ip2location-nodejs` | `geo.ts` | IPv4/IPv6 国家识别 | 直接解析 IP2Location BIN（LITE-DB1）格式，无第三方依赖 | `3.3` | AOT 友好 |
| `@rejetto/nat-upnp` | `nat.ts`、`acme.ts` | UPnP IGD 端口映射/公网 IP | 自实现 SSDP + SOAP（或 AOT 验证后的库） | `6.3` | — |
| `acme-client` | `acme.ts` | ACME 证书申请/续期 | 自实现 RFC 8555 客户端（HttpClient + ECDSA/RSA JWS），http-01/dns-01 | `6.2` | — |
| `node-forge` | `api.cert.ts` | 自签证书生成 | `CertificateRequest` → `SelfSignedCertificate` | `6.2` | 已在 6.1 实现生成部分 |
| `tssrp6a` | `srp.ts`、`auth.ts`、`api.auth.ts`、`perm.ts` | SRP-6a 认证 | `System.Numerics.BigInteger` 自实现 SRP-6a | `3.2` | — |
| `fast-xml-parser` | `webdav.ts` | WebDAV XML | `System.Xml.Linq`（AOT 安全） | `6.5` | — |
| `fast-glob` | `adminLang.ts`、`api.lang.ts`、`log.ts`、`plugins.ts`、`util-files.ts` | 文件匹配 | `Directory.EnumerateFiles` + `GlobMatcher` | 各任务 | 无外部依赖 |
| `@gregoranders/csv` | `util-os.ts`（`tasklist /svc /fo csv`） | CSV 解析 | 进程查询按用户要求移除，不移植 | — | — |
| `find-process` | `listen.ts`（端口占用进程） | 端口冲突诊断 | 进程查询按用户要求移除，不移植 | — | — |
| `open` | `listen.ts`、`update.ts` | 打开默认浏览器/文件 | 按用户要求移除，不移植 | — | — |
| `valtio` / `valtio/utils` | `nat.ts`、`i18n.ts` | 响应式状态 | 普通 C# 类 + 锁/`Interlocked` | `6.3`、`4.3` | — |
| `assert` / `events` / `util` | 多处 | 断言、事件、格式化 | BCL / `EventBus` / `FormatUtil` | `1.4` | 已完成 |
| `child_process`、`node:readline`、`node:process`、`node:os`、`node:dns/promises`、`node:net`、`node:timers/promises`、`node:string_decoder`、`node:util/types`、`node:tls`、`node:url`、`node:stream/consumers`、`http`/`https`、`zlib`、`crypto`、`fs`、`fs/promises`、`path`、`stream` | 多处 | Node 内建能力 | 见第 4 节；`child_process`、`node:readline` 与更新相关能力按用户要求移除 | 各任务 | 无 Node 运行时残留 |

## 4. Node 内建模块替代

| Node 模块 | 使用位置 | 替代 |
|---|---|---|
| `node:child_process` | `adminApis.ts:228`（`tasklist` 查 frpc）、`nat.ts:152`（`netstat -rn`）、`util-os.ts:46/76/99`（`df`/`runCmd`/`reg`）、`update.ts`（自更新子进程）、`webdav.ts:685`（macOS `dot_clean`） | 按用户要求移除：进程/路由查询、`open_browser_at_start` 与自更新命令执行不再移植；Windows shell 集成改 Win32 API；`dot_clean` 不移植 |
| `node:readline` | `commands.ts` | 交互式控制台命令按用户要求移除，不移植 |
| `node:worker_threads` | `stat.ts`、`statWorker.js` | 线程池 `Task` + 超时 → `6.6` |
| `node:vm` | `searchPattern.ts` | 自研匹配器 → `2.4` |
| `node:crypto` | `listen.ts`、`serveFile.ts`、`api.auth.ts`、`auth.ts`、`index.ts`、`middlewares.ts`、`uploadOwners.ts`、`webdav.ts`、`sessionStamp.ts`、`acmeDns.ts`、`pluginUsage.ts` | `System.Security.Cryptography`（SHA256/HMACSHA256/RandomNumberGenerator） |
| `node:dns/promises`、`node:net` | `acme.ts`、`acmeDns.ts`、`api.net.ts`、`nat.ts`、`ddns.ts`、`block.ts`、`selfCheck.ts`、`outboundProxy.ts` | `System.Net.Dns`、`System.Net.IPAddress`/`IPNetwork`、`TcpClient` |
| `node:http` / `node:https` / `node:tls` | `util-http.ts`、`listen.ts` | `HttpClient`/`SocketsHttpHandler`（代理、Cookie jar、重定向限制自行实现）；监听由 Kestrel 承担 |
| `node:fs` / `node:fs/promises` / `node:path` / `node:os` / `node:stream` / `node:stream/promises` / `node:util` | 遍布 | `System.IO`、`Path`、`Environment`、`Stream`、`RuntimeInformation` |
| `node:url` | `acmeDns.ts`、`util-http.ts` | `System.Uri` |
| `node:timers/promises`、`node:string_decoder`、`node:util/types`、`node:process`、`node:stream/consumers` | `acmeDns.ts`、`walkDir.ts`、`ApiError.ts`、`apiMiddleware.ts`、`util-os.ts`、`util-http.ts` | `Task.Delay`、`Decoder`、类型判断、`Environment.ProcessId`、`StreamReader` |
| `zlib` | `middlewares.ts:11`（gzip/deflate 同步刷新常量） | `GZipStream`/`DeflateStream` + `FlushAsync` |

## 5. 自带插件 C# 化清单

| 插件目录 | 入口/前端 | 功能 | 依赖的宿主 API | C# 落点 |
|---|---|---|---|---|
| `ref/plugins/antibrute` | `plugin.js`（`exports.config`、`events.multi`、`loginAttemptStarted/Finished`、`block`、`makeQ`） | 登录递增延迟、失败封 IP、队列上限、exclude | `api.events`、`api.config`、`api.addBlock`、`api.misc.netMatches`、`api.require('./makeQ')` | 核心逻辑内置到 `3.3`（安全）；默认 `enable_plugins=['antibrute']` 映射为 C# 内置插件 `7.4` |
| `ref/plugins/download-counter` | `plugin.js` + `public/main.js`、`style.css` | 每文件下载计数（含 zip 归档内）、列表/文件菜单展示 | `api.openDb`、`middleware`、`ctx.state.completed/vfsNode/archive`、`customHtml`/frontend 注入 | `7.4`（计数存 BLite；前端以 Quasar 原生实现，不用 JS 注入） |
| `ref/plugins/list-uploader` | `plugin.js` + `public/main.js` | 列表显示上传者（IP/用户名/图标） | `ctx.state` 列表扩展、`config.frontend` | `7.4`（配合 `2.5` 上传归属，Quasar 前端 `5.6/5.7`） |

## 6. 不移植 / 降级项

- `koa-better-http-proxy`：仅 `DEV` 下代理 Vite 开发服务器，不移植（开发期用 Vite 自身代理）。
- macOS 专属分支：`webdav.ts` 的 `dot_clean`、`util-os.ts` 的 `df`/`osascript` 等；Windows-only 目标下直接省略或返回不支持。`update.ts` 已按用户要求整体移除。
- 前端构建/测试工具（`vite`、`playwright`、`tsc`、`sass` 等）只在 `web-quasar/` 前端工程内使用，不进入 C# 产物。
- 在线插件生态与 GitHub 服务（`github.ts`、`pluginCatalog.ts`、`pluginUsage.ts`）：按用户要求移除；JS 版本不移植，C# 插件体系仍按 `7.3`/`7.4` 保留本地接口与内置插件。
- `server_code` 配置值：兼容读取、忽略执行并记录警告（`7.2`）。

## 6.1 前端构建体积基线（`5.1`）

`web-quasar` 下 `npm run build` 实测（`vite-plugin-singlefile` + gzip level 9）：

| 入口 | 单文件 HTML | gzip 产物 |
|---|---:|---:|
| admin | 736.1 KB | 216.6 KB |
| frontend | 650.1 KB | 192.0 KB |

gzip 产物取当前签入文件的实测值；单文件 HTML 列为早期构建记录，随前端改动会变化，以 [docs/performance.md](performance.md) 的最新基线为准。产物写入 `src/HfsSharp/WebUI/*.gz` 并由 `.csproj` 以 `EmbeddedResource` 内嵌；页面只含内联 favicon，无外链脚本、样式、字体或 CDN 请求。日常 `dotnet build` / `dotnet publish` 不依赖 Node。

## 6.2 AOT / 依赖最终验收（任务 `hfs-5ecb1c.6.6.5`）

审计范围只覆盖产品工程 `src/HfsSharp/`；`ref/` 是只读参考源码，`web-quasar/` 与 `scripts/build-web.ps1` 只在需要重新生成前端资源时使用，均不进入运行时产物。

- 运行时 NuGet 依赖只有 `BLite` 5.4.0；`Microsoft.Windows.SDK.CPP.x64` 仅作为 `PackageDownload` 提供 AOT 链接期导入库。
- C# 源码中不存在 `child_process`、`node:`、`Process.Start(`、`Assembly.Load(`、`Activator.CreateInstance`、`Encoding.GetEncoding(`、`CodePagesEncodingProvider`、Jint/ClearScript 等动态脚本运行时调用。
- 自动化测试：`tests/HfsSharp.Tests/AotAuditTests.cs` 固化依赖白名单、禁用 API 扫描、内嵌 WebUI 资源与单文件产物检查。
- 插件体系（任务 `7.3`）：插件通过 `src/HfsSharp/Plugins/` 编译进主程序，由 `PluginManifest.Register` 显式注册；`enable_plugins` / `suspend_plugins` 控制启用，配置/schema/翻译/静态资源/customHtml 全部为编译期数据。开发与 AOT 约束见 [docs/dev-plugins.md](dev-plugins.md)，示例插件 `ExamplePlugin` 默认禁用。
- 发布命令：`pwsh scripts/publish.ps1`。实测无 AOT 警告，`artifacts/publish/win-x64/` 仅含 `hfs.exe`（当前约 17.81 MB，win-x64 NativeAOT 单文件；最新测量见 [docs/performance.md](performance.md)）。

## 7. 源模块 → 任务对照（覆盖 `src/` 全部服务端文件）

| 任务 | 覆盖的源模块 |
|---|---|
| `1.1` 骨架/AOT | `index.ts`（宿主启动）、`const.ts`、`cross-const.ts`、`argv.ts` |
| `1.2` 存储 | `persistence.ts`、`fileAttr.ts`（kv 部分） |
| `1.3` 配置 | `config.ts`、`watchLoad.ts`（配置热加载）、`commands.ts`（CLI 参数部分） |
| `1.4` 基础组件 | `events.ts`、`expiringCache.ts`、`debounceAsync.ts`、`ThrottledStream.ts`、`throttler.ts`、`cross.ts`、`misc.ts`、`SendList.ts`、`sse.ts`、`AsapStream.ts`、`log.ts`（主体）、`consoleLog.ts`、`first.ts`、`makeQ.ts`（工具部分） |
| `2.1` 管线 | `index.ts`（中间件顺序）、`middlewares.ts`、`roots.ts`、`listen.ts`（监听/HTTPS 承载）、`errorPages.ts` |
| `2.2` VFS/权限 | `vfs.ts`、`roots.ts`（host→root）、`misc.ts`（Who/join）、`perm.ts`（Who 判定部分） |
| `2.3` 下载 | `serveFile.ts`、`util-files.ts`（stat/超时）、`stat.ts`、`util-os.ts`（磁盘空间） |
| `2.4` 列表/ZIP/搜索 | `api.get_file_list.ts`、`SendList.ts`（消费方）、`searchPattern.ts`、`walkDir.ts`、`QuickZipStream.ts`、`zip.ts` |
| `2.5` 上传 | `upload.ts`、`multipartUpload.ts`、`uploadOwners.ts`、`serveGuiAndSharedFiles.ts`（PUT/`upload-temp-hash`/xxhash 部分） |
| `2.6` 文件操作/元数据 | `comments.ts`、`fileAttr.ts`、`deletePermission.ts`、`serveGuiAndSharedFiles.ts`（DELETE/POST 部分） |
| `3.1` 账号/Who | `perm.ts`（账号/Who/继承）、`api.accounts.ts`（服务部分） |
| `3.2` SRP/会话 | `srp.ts`、`auth.ts`、`api.auth.ts`、`sessionStamp.ts`、`middlewares.ts`（session 部分） |
| `3.3` 安全 | `block.ts`、`ips.ts`、`connections.ts`、`geo.ts`、`selfCheck.ts`（geo 下载解压）、`api.monitor.ts`、`api.log.ts`（IP 清除部分） |
| `4.1` API 调度 | `apiMiddleware.ts`、`ApiError.ts`、`frontEndApis.ts`/`adminApis.ts`（注册表） |
| `4.2` 前台 API | `frontEndApis.ts`（未在 2.x 列出的处理）、`api.get_file_list.ts`（HTTP 包装） |
| `4.3` 管理 API A | `adminApis.ts`（config/customHtml/langs/log/status 部分）、`api.lang.ts`、`api.log.ts`、`lang.ts`、`adminLang.ts`、`i18n.ts`、`api.cert.ts`（接口包装） |
| `4.4` 管理 API B | `api.vfs.ts`、`api.monitor.ts`、`api.net.ts`、`api.cert.ts`、`adminApis.ts`（vfs/net/monitor 代理部分） |
| `4.5` 插件 API 占位 | `api.plugins.ts`、`plugins.ts`（序列化部分） |
| `5.1` 前端工程 | 前端构建（无对应 `src/` 文件；对应 `admin/`、`frontend/`、`shared/`、`mui-grid-form/` 重写为 `web-quasar/`） |
| `5.2` 页面承载 | `serveGuiFiles.ts`、`serveGuiAndSharedFiles.ts`（GUI 路由部分） |
| `5.3~5.7` 前端页面 | `admin/src/*`、`frontend/src/*`、`src/admin-langs/*`、`src/langs/*`、`serverCode.ts`（后台编辑器移除）、`basicWeb.ts`（仅前台） |
| `5.8` BasicWeb/错误页/自定义 HTML | `basicWeb.ts`、`errorPages.ts`、`customHtml.ts` |
| `6.2` HTTPS/ACME | `acme.ts`、`acmeConfig.ts`、`acmeDns.ts`、`api.cert.ts`、`selfCheck.ts` |
| `6.3` 网络/NAT/自检 | `nat.ts`、`selfCheck.ts`、`listen.ts`（状态/URL/公网 IP）、`outboundProxy.ts`、`util-http.ts`、`api.net.ts`、`pluginUsage.ts`（使用统计上报，可降级） |
| `6.4` DDNS/ACME DNS | `ddns.ts`、`acmeDns.ts` |
| `6.5` WebDAV | `webdav.ts`、`deletePermission.ts`（WebDAV 锁校验部分） |
| `6.6` Windows 平台 | `util-os.ts`、`util-files.ts`（UNC/stat/编码）、`stat.ts`、`statWorker.js`、`fileAttr.ts`、`vfs.ts`（fswin）、`walkDir.ts`（fswin）、`webdav.ts`（fswin）、`api.cert.ts`（iconv） |
| `6.7` 更新/GitHub | 按用户要求移除，不移植 |
| `6.8` 控制台命令 | 按用户要求移除，不移植 |
| `7.1` 审计 | 本文件 |
| `7.2` 脚本剥离 | `plugins.ts`、`serverCode.ts`、`api.plugins.ts`、`plugins.ts` 的配置校验部分、`frontEndApis.ts`（`customRest` 插件部分） |
| `7.3` C# 插件体系 | `plugins.ts`（生命周期/事件/API 面）、`makeQ.ts`；在线目录/使用统计按用户要求移除 |
| `7.4` 内置插件 | `ref/plugins/antibrute`、`download-counter`、`list-uploader`（含 `public/main.js` 的 Quasar 前端替代） |
| `8.1` 测试基础设施 | 原 `tests/`、`e2e/` 的场景迁移 |
| `8.2` 旧数据迁移 | 按用户要求移除，不移植 |
| `8.3` 文档/基线 | README、本审计、移植说明、性能/体积记录 |
| `8.4` 发布验收 | 全量单 exe 验收 |
