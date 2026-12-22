# 性能与体积基线

记录当前 `hfs.exe` 的可复现基线。数据来自本机 Windows `win-x64`、.NET 11、NativeAOT、`IlcOptimizationPreference=Size`、`InvariantGlobalization=true`、Kestrel + BLite 5.4.0。所有数字均为单次本地回环测量，受机器与杀软影响会有波动，趋势可比。

## 复现步骤

```powershell
pwsh scripts/publish.ps1                    # 生成 artifacts/publish/win-x64/hfs.exe 与同级 .manifest.json
pwsh scripts/smoke.ps1                      # 首启冒烟：单文件/数据目录/页面/登录/配置生效
pwsh scripts/bench.ps1 -PayloadMB 32 -Requests 20
```

`scripts/publish.ps1` 会拒绝 IL/AOT 警告、校验 `hfs.exe --version` 与源码版本一致、确认发布目录只含 `hfs.exe`，并在发布目录旁生成 `win-x64.manifest.json`（体积、SHA256、版本、运行时、SDK 与主机信息）。`scripts/bench.ps1` 会生成独立临时工作目录与 VFS 样本文件（`small.txt`、`large.bin`），用随机回环端口启动发布版 exe，测量后终止进程并清理目录。加 `-KeepWorkDir` 保留现场。

## 当前基线（2026-12-22）

| 指标 | 结果 |
| --- | ---: |
| 单文件 `hfs.exe` | 17.81 MB |
| WebUI gzip（admin / frontend） | 216.6 KB / 192.0 KB |
| 启动到 `/health` 200 | 569 ms |
| 工作集 / 私有内存（warm） | 25.97 MB / 19.33 MB |
| `/health` 平均延迟（20 次） | 1.08 ms |
| 小文件下载吞吐（4 KB 样本） | 0.11 MB/s |
| 大文件下载吞吐（32 MB） | 33.94 MB/s |
| 4 并发下载聚合吞吐 | 1474.01 MB/s |
| WebDAV PUT 上传吞吐（32 MB） | 623.83 MB/s |

体积增长来自后续 ACME DNS-01/自动续期、插件体系与 VFS 管理页前端资源；admin gzip 由早期 136.7 KB 增至当前 216.6 KB（含 VFS 管理页与插件配置页），启动与工作集没有数量级变化。

说明：

- 小文件吞吐主要被客户端 `Invoke-WebRequest` 单次请求开销主导，不代表服务端极限；应以 `/health` 平均延迟看小请求延迟。
- 大文件与并发下载走回环 + 页缓存，数值是端到端上限参考；`4 并发` 为四路 `HttpClient.GetByteArrayAsync` 同时拉取同一 32 MB 文件的聚合字节数。
- 上传走 WebDAV `PUT` 到临时 VFS（权限全开），请求体在客户端内存中，故吞吐偏高；用于回归比较，不代表公网环境。
- 前端产物只含内联 favicon、内联脚本/样式，无字体或 CDN 外链；gzip 文件由 `src/HfsSharp/WebUI/*.gz` 内嵌，日常构建不依赖 Node。

### 问题记录与修复（2026-12-22）

- `scripts/bench.ps1` 首次重跑时 WebDAV PUT 返回 401。原因是默认 `force_webdav_login=true` 会挑战匿名请求，产品行为正确。已在基准脚本的隔离启动参数中显式设置 `--force_webdav_login=false --webdav_initial_auth=false`，使匿名吞吐基准可复现；发布版默认安全策略未改变。

## 历史对照（来自任务书早期 spike，非当前产物）

| 方案 | 产物体积 | Size 优化 | 工作集 |
| --- | ---: | ---: | ---: |
| Sisk + BLite | 约 5.37 MB | 约 5.05 MB | 约 13.8 MB |
| Kestrel + BLite | 约 10.28 MB | 约 9.62 MB | 约 22.8 MB |
| 当前 Kestrel + BLite（完整功能） | 17.81 MB | 同左（已开 Size） | 25.97 MB |

差异主要来自后续加入的 WebDAV、SSE/SendList、管理 API、BasicWeb 与内嵌前端资源；Sisk 方案已不再作为实现路线。若需重测未优化体积，可执行：

```powershell
pwsh scripts/publish.ps1 -ExtraProperties @('IlcOptimizationPreference=Speed') -Output artifacts/publish/speed
```

该命令输出到独立目录，不改变默认发布产物。

## 发布前检查清单

- `dotnet test tests/HfsSharp.Tests/HfsSharp.Tests.csproj -c Release` 全绿。
- `pwsh scripts/publish.ps1` 输出目录仅有 `hfs.exe`，无 IL/AOT 警告，`--version` 与源码一致，并生成同级 `.manifest.json`。
- `pwsh scripts/smoke.ps1` 输出 `Smoke OK`，确认无外部 DLL/运行时依赖。
- `pwsh scripts/bench.ps1` 数值与本文基线无数量级退化。
- `tests/HfsSharp.Tests/AotAuditTests.cs` 的依赖白名单、禁用 API 扫描与单文件产物检查通过。

更细的测试场景清单与测试数据生成方式见 [testing.md](testing.md)；脚本/Node 依赖替代审计见 [porting-audit.md](porting-audit.md)。
