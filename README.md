# HfsSharp

HFS（HTTP File Server）3.4.3 的 C# / .NET 11 / Windows NativeAOT 单文件移植版。

- 参考源码：`ref/hfs-3.4.3code`（TypeScript 服务端），运行中的实例配置/数据在 `ref/`（`config.yaml`、`data.kv` 等，只读参考）。
- 运行时：.NET 11，Kestrel（`Microsoft.NET.Sdk.Web` + `WebApplication.CreateSlimBuilder`），`PublishAot=true`，仅支持 Windows `win-x64`。
- 存储：BLite 5.4.0（`BLiteEngine` + `IBLiteKvStore`，单文件 `hfs.blite`，替代原 `data.kv`/`file-attr.kv`/`ips.kv`/`upload-owners.kv`）。
- 前端：Vue 3 + Quasar 2 + Vite + `vite-plugin-singlefile`，构建为单个 `index.html` 后 gzip 内嵌进 exe。产物已签入，构建/发布不依赖 Node。
- 不支持 HTTP/3、QUIC；不支持用户 JS 脚本（`server_code`）与旧 JS 插件；插件先提供 C# 接口/占位 API，具体实现后续再做。

## 目录结构

```
src/HfsSharp/             主程序（net11.0，NativeAOT）
  Config/                 配置模型、默认值、持久化、CLI/环境变量
  Storage/                BLite 存储封装与键空间
  Foundation/             事件总线、SSE/SendList、限流、路径/掩码/MIME/格式化等基础组件
  Logging/                访问日志/错误日志/轮转/LogManager/AccessLogMiddleware
  Http/                   Kestrel 宿主、请求管线、压缩、API 调度、WebDAV、BasicWeb、自签证书
  WebUI/                  预压缩的单文件前端（EmbeddedResource）
tests/HfsSharp.Tests/     xUnit 测试（346 个用例）
scripts/publish.ps1       NativeAOT 发布脚本（win-x64 单 exe）
scripts/smoke.ps1         发布产物冒烟：启动 → 健康检查/API → 关闭
scripts/bench.ps1         可复现性能/体积基线
docs/porting-audit.md     脚本与 Node 依赖审计（C# 替代清单、任务落点）
docs/testing.md           测试运行、场景迁移清单、测试数据生成
docs/performance.md       性能/体积基线与发布检查清单
ref/                      原版 HFS 源码与运行时数据（只读参考）
.bdsharp/                 BeadSharp 任务状态（用 `bds` 命令维护，勿手工编辑）
```

## 构建与测试

```powershell
dotnet build src/HfsSharp/HfsSharp.csproj
dotnet test tests/HfsSharp.Tests/HfsSharp.Tests.csproj -c Release

# 发布 win-x64 NativeAOT 单文件 exe（输出 artifacts/publish/win-x64/hfs.exe）
pwsh scripts/publish.ps1

# 发布后冒烟 / 性能基线
pwsh scripts/smoke.ps1
pwsh scripts/bench.ps1 -PayloadMB 32 -Requests 20
```

需要重新生成前端资源时才用 Node：

```powershell
pwsh scripts/build-web.ps1     # 调用 web-quasar 构建并写出 src/HfsSharp/WebUI/*.gz
```

本机未安装 Windows SDK 时，AOT 链接所需的导入库由 NuGet 包 `Microsoft.Windows.SDK.CPP.x64` 提供，`scripts/publish.ps1` 会自动设置 `LIB` 环境变量。详见 [性能与发布文档](docs/performance.md)。

## 运行

```powershell
hfs.exe [--cwd DIR] [--config FILE] [--NAME VALUE]...
```

- `--cwd DIR`：工作目录；默认优先使用 exe 所在目录（可写时），否则 `%USERPROFILE%\.hfs`。`hfs.blite`、日志等都在工作目录下。
- `--NAME VALUE`：覆盖配置项（JSON 语法，纯字符串会作为字符串值）；也支持 `HFS_<NAME>` 环境变量与 `HFS_ENV_BOOTSTRAP`。优先级：CLI > 环境变量 > 已持久化配置。
- 默认监听 `port`（80）；`--port 8080` 可改端口。
- HTTPS：设置 `https_port` 并提供 `cert` + `private_key`（PEM 路径/文本或 `.pfx`）。Windows 上证书通过 PKCS#12 导入（`HfsHost.TryLoadCertificate` 已处理）；仅支持 HTTP/1.1 与 HTTP/2 over TLS，不实现 HTTP/3 / QUIC。
- 健康检查：`GET /health` → `{"status":"ok","version":"3.4.3"}`。
- 管理后台：`http://localhost/~/admin/`；文件浏览器：`http://localhost/~/frontend/`；API 前缀 `/~/api/`；无 JS 降级页可用 `?basic` 触发。

## 与 HFS 3.4.3 的差异 / 限制

- 服务端用 Kestrel 而非 Koa；配置与几乎所有运行时数据存 BLite 单文件，不再写 `data.kv` 等 JSONL 文件。
- `server_code` 配置值只兼容读取但不执行；旧 JS 插件体系、在线插件索引/下载/更新不移植。C# 插件目前是接口 + 管理 API 占位，具体插件尚未实现。
- 按需求移除：交互式控制台命令、更新检查与 GitHub 服务、旧 HFS 数据兼容与迁移、`child_process`/进程与浏览器启动替换、macOS 专属分支。
- Windows shell 集成改用 Win32 API / 注册表直接实现，不调用外部命令。
- 性能/体积基线与发布检查清单见 [docs/performance.md](docs/performance.md)；Node 依赖替代清单见 [docs/porting-audit.md](docs/porting-audit.md)。

## 任务与进度

所有计划、依赖与进度在 bds（BeadSharp）中维护：

```powershell
bds ready            # 可执行任务
bds list --status=in_progress
bds show <id>
```

每次只认领一个原子任务，完成后 `bds close` + `bds sync --flush-only` + `git add`，不自动提交。
