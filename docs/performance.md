# 性能与体积基线

记录当前 `hfs.exe` 的可复现基线。数据来自本机 Windows `win-x64`、.NET 11、NativeAOT、`IlcOptimizationPreference=Size`、`InvariantGlobalization=true`、Kestrel + BLite 5.4.0。所有数字均为单次本地回环测量，受机器与杀软影响会有波动，趋势可比。

## 复现步骤

```powershell
pwsh scripts/publish.ps1
pwsh scripts/smoke.ps1                      # 启动/健康检查/API 可达性
pwsh scripts/bench.ps1 -PayloadMB 32 -Requests 20
```

`scripts/bench.ps1` 会生成独立临时工作目录与 VFS 样本文件（`small.txt`、`large.bin`），用随机回环端口启动发布版 exe，测量后终止进程并清理目录。加 `-KeepWorkDir` 保留现场。

## 当前基线（2026-12-21）

| 指标 | 结果 |
| --- | ---: |
| 单文件 `hfs.exe` | 16.66 MB |
| WebUI gzip（admin / frontend） | 136.7 KB / 162.6 KB |
| 启动到 `/health` 200 | 572 ms |
| 工作集 / 私有内存（warm） | 25.39 MB / 19.12 MB |
| `/health` 平均延迟（20 次） | 1.46 ms |
| 小文件下载吞吐（4 KB 样本） | 0.09 MB/s |
| 大文件下载吞吐（32 MB） | 31.57 MB/s |
| 4 并发下载聚合吞吐 | 1321.2 MB/s |
| WebDAV PUT 上传吞吐（32 MB） | 644.38 MB/s |

说明：

- 小文件吞吐主要被客户端 `Invoke-WebRequest` 单次请求开销主导，不代表服务端极限；应以 `/health` 平均延迟看小请求延迟。
- 大文件与并发下载走回环 + 页缓存，数值是端到端上限参考；`4 并发` 为四路 `HttpClient.GetByteArrayAsync` 同时拉取同一 32 MB 文件的聚合字节数。
- 上传走 WebDAV `PUT` 到临时 VFS（权限全开），请求体在客户端内存中，故吞吐偏高；用于回归比较，不代表公网环境。
- 前端产物只含内联 favicon、内联脚本/样式，无字体或 CDN 外链；gzip 文件由 `src/HfsSharp/WebUI/*.gz` 内嵌，日常构建不依赖 Node。

## 历史对照（来自任务书早期 spike，非当前产物）

| 方案 | 产物体积 | Size 优化 | 工作集 |
| --- | ---: | ---: | ---: |
| Sisk + BLite | 约 5.37 MB | 约 5.05 MB | 约 13.8 MB |
| Kestrel + BLite | 约 10.28 MB | 约 9.62 MB | 约 22.8 MB |
| 当前 Kestrel + BLite（完整功能） | 16.66 MB | 同左（已开 Size） | 25.39 MB |

差异主要来自后续加入的 WebDAV、SSE/SendList、管理 API、BasicWeb 与内嵌前端资源；Sisk 方案已不再作为实现路线。若需重测未优化体积，可执行：

```powershell
pwsh scripts/publish.ps1 -ExtraProperties @('IlcOptimizationPreference=Speed') -Output artifacts/publish/speed
```

该命令输出到独立目录，不改变默认发布产物。

## 发布前检查清单

- `dotnet test tests/HfsSharp.Tests/HfsSharp.Tests.csproj -c Release` 全绿。
- `pwsh scripts/publish.ps1` 输出目录仅有 `hfs.exe`，无 AOT 警告。
- `pwsh scripts/smoke.ps1` 输出 `Smoke OK`。
- `pwsh scripts/bench.ps1` 数值与本文基线无数量级退化。
- `tests/HfsSharp.Tests/AotAuditTests.cs` 的依赖白名单、禁用 API 扫描与单文件产物检查通过。

更细的测试场景清单与测试数据生成方式见 [testing.md](testing.md)；脚本/Node 依赖替代审计见 [porting-audit.md](porting-audit.md)。
