# 测试与自动化验收

## 运行方式

```powershell
# 单元 / 集成测试
dotnet test tests/HfsSharp.Tests/HfsSharp.Tests.csproj -c Release

# 只跑某个模块
dotnet test tests/HfsSharp.Tests/HfsSharp.Tests.csproj -c Release --filter FullyQualifiedName~WebDavServiceTests

# NativeAOT 单文件发布 + 冒烟
pwsh scripts/publish.ps1
pwsh scripts/smoke.ps1
```

`dotnet test` 每次都会重新编译产品工程，测试之间不共享状态。临时目录由各测试自行创建并在 `Dispose` / `DisposeAsync` 中删除；需要真实监听端口的测试用 `TcpListener(IPAddress.Loopback, 0)` 取随机端口，避免固定端口冲突。可复用的 HTTP + Kestrel fixture 见 `tests/HfsSharp.Tests/HttpsSpikeTests.cs` 中的 `HttpsFixture`。

`scripts/smoke.ps1` 会启动发布后的 `hfs.exe`：使用随机回环端口和独立临时工作目录，等待 `/health` 返回 `{"status":"ok",...}`，再检查 `/~/api/get_any` 返回 400 `invalid api` 以确认 API 调度器可达，最后终止进程并清理工作目录。加 `-KeepWorkDir` 可保留现场排查。

## 参考 HFS `tests/` 场景迁移清单

| 参考场景 | C# 覆盖 | 主要测试文件 |
| --- | --- | --- |
| 文件列表 / `get_file_list` | VFS 解析、短字段列表、排序/搜索/分页 | `FileBrowserTests.cs`、`ApiLayerTests.cs`、`VfsTests.cs` |
| 文件下载 / Range | Range、ETag、HEAD、压缩协商 | `FileDownloadTests.cs`、`PipelineTests.cs` |
| 上传 | 分片/覆盖、权限、临时文件清理 | `UploadTests.cs` |
| 账号与权限 | 登录/SRP、session、`who` 权限、anonymous | `AccountsTests.cs`、`AuthTests.cs`、`SecurityTests.cs` |
| 配置热更新 | 默认值、CLI/env 引导、持久化 | `ConfigTests.cs`、`AdminConfigApiTests.cs` |
| 管理 API | 配置/VFS/账号/监控/网络/证书/插件占位 | `Admin*ApiTests.cs` |
| WebDAV | OPTIONS/PROPFIND/PUT/MKCOL/DELETE/COPY/MOVE/LOCK/UNLOCK/PROPPATCH | `WebDavServiceTests.cs` |
| 前端单文件 | gzip 直通、ETag/304、`Vary`、HEAD/OPTIONS | `EmbeddedGuiFilesTests.cs`、`BasicWebServiceTests.cs` |
| Windows 平台 | 文件属性、慢盘 stat、shell 集成 API | `Win32FileAttributesTests.cs`、`SlowFileStatTests.cs`、`WindowsShellIntegrationTests.cs` |
| AOT / 依赖 | 依赖白名单、禁用 API 扫描、单文件产物 | `AotAuditTests.cs` |

`hfs-5ecb1c.6.5.4`（WebDAV 认证与客户端兼容）完成后，再补 curl / Windows 资源管理器的客户端冒烟条目；更新检查、控制台命令、旧数据迁移和 `child_process` 替换已按范围移除，不列入清单。

## 测试数据生成

需要构造特殊文件名样本时，可在系统临时目录下生成（测试结束后删除）：

```powershell
$root = Join-Path ([IO.Path]::GetTempPath()) ('hfs-samples-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null

# Unicode 与大小写敏感条目
New-Item -ItemType File -Path (Join-Path $root '文件-中文.txt') | Out-Null
New-Item -ItemType File -Path (Join-Path $root 'Case.TXT') | Out-Null
New-Item -ItemType File -Path (Join-Path $root 'case.txt') | Out-Null

# 隐藏文件（Windows）
$hidden = Join-Path $root '.hidden.txt'
New-Item -ItemType File -Path $hidden | Out-Null
Set-ItemProperty -LiteralPath $hidden -Name Attributes -Value ([IO.FileAttributes]::Hidden)

# 长文件名（避开 Windows MAX_PATH 全路径限制）
$longName = 'long-' + ('a' * 120) + '.txt'
New-Item -ItemType File -Path (Join-Path $root $longName) | Out-Null

# ZIP 样本
Add-Type -AssemblyName System.IO.Compression
[IO.Compression.ZipFile]::CreateFromDirectory($root, (Join-Path $root 'sample.zip'))
```

现有 `VfsTests.cs` 覆盖隐藏文件规则，`FileBrowserTests.cs` 覆盖 ZIP 目录浏览，`Win32FileAttributesTests.cs` / `FileOpsTests.cs` 覆盖文件属性；新增针对 Unicode、大小写和长路径的 HTTP 层用例时复用上述样本结构，不要写死绝对路径。
