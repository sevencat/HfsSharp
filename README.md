# HfsSharp

HFS（HTTP File Server）3.4.3 的 C# / .NET 11 / Windows NativeAOT 单文件移植版。

- 参考源码：`ref/hfs-3.4.3code`（TypeScript 服务端），运行中的实例配置/数据在 `ref/`（`config.yaml`、`data.kv` 等）。
- 运行时：.NET 11，Kestrel（`Microsoft.NET.Sdk.Web` + `WebApplication.CreateSlimBuilder`），`PublishAot=true`，仅支持 Windows `win-x64`。
- 存储：BLite 5.4.0（`BLiteEngine` + `IBLiteKvStore`，单文件 `hfs.blite`，替代原 `data.kv`/`file-attr.kv`/`ips.kv`/`upload-owners.kv`）。
- 前端：Vue 3 + Quasar 2 + Vite + `vite-plugin-singlefile`，构建为单个 `index.html` 后 gzip 内嵌进 exe（构建方法参考 `F:\code\zlmsharp\web-quasar` 与 `ZlmSharp\Server\AdminPageEndpoints.cs`）。
- 不支持 HTTP/3、QUIC；不支持用户 JS 脚本（`server_code`）与旧 JS 插件；插件体系后期改用 C# 实现。

## 目录结构

```
src/HfsSharp/             主程序（net11.0，NativeAOT）
  Config/                 配置模型、默认值、持久化、CLI/环境变量
  Storage/                BLite 存储封装与键空间
  Foundation/             事件总线、SSE/SendList、限流、路径/掩码/MIME/格式化等基础组件
  Logging/                访问日志/错误日志/轮转/LogManager/AccessLogMiddleware
  Http/                   Kestrel 宿主、请求管线、压缩、API 调度、错误页、自签证书
tests/HfsSharp.Tests/     xUnit 测试
scripts/publish.ps1       NativeAOT 发布脚本（win-x64 单 exe）
docs/porting-audit.md     脚本与 Node 依赖审计（C# 替代清单、任务落点）
ref/                      原版 HFS 源码与运行时数据（只读参考）
.bdsharp/                 BeadSharp 任务状态（用 `bds` 命令维护，勿手工编辑）
```

## 构建与测试

```powershell
dotnet build src/HfsSharp/HfsSharp.csproj
dotnet test tests/HfsSharp.Tests/HfsSharp.Tests.csproj

# 发布 win-x64 NativeAOT 单文件 exe（输出 artifacts/publish/win-x64/hfs.exe）
pwsh scripts/publish.ps1
```

本机未安装 Windows SDK 时，AOT 链接所需的导入库由 NuGet 包 `Microsoft.Windows.SDK.CPP.x64` 提供，`scripts/publish.ps1` 会自动设置 `LIB` 环境变量。

## 运行

```powershell
hfs.exe [--cwd DIR] [--config FILE] [--NAME VALUE]...
```

- `--cwd DIR`：工作目录；默认优先使用 exe 所在目录（可写时），否则 `%USERPROFILE%\.hfs`。`hfs.blite`、日志等都在工作目录下。
- `--NAME VALUE`：覆盖配置项（JSON 语法，纯字符串会作为字符串值）；也支持 `HFS_<NAME>` 环境变量与 `HFS_ENV_BOOTSTRAP`。
- 默认监听 `port`（80）；`https_port` + `cert`/`private_key` 开启 HTTPS（PEM 路径/文本或 `.pfx`）。注意 Windows 上证书必须通过 PKCS#12 导入（`HfsHost.TryLoadCertificate` 已处理）。
- 健康检查：`GET /health` → `{"status":"ok","version":"3.4.3"}`。
- 管理后台：`http://localhost/~/admin/`（前端页面将在阶段 4 接入，目前为占位 404/重定向）；API 前缀 `/~/api/`。

## 任务与进度

所有计划、依赖与进度在 bds（BeadSharp）中维护：

```powershell
bds ready            # 可执行任务
bds list --status=open
bds show <id>
```

脚本/Node 依赖的替代方案与任务归属见 [docs/porting-audit.md](docs/porting-audit.md)。
