# FolderScanRegression

从仓库根目录运行。项目链接生产扫描核心、SQLite 扫描 partial、AddFolderViewModel、FolderCommands 和 FFmpeg 探测器；只替换平台依赖，不连接用户数据库。

```powershell
dotnet run --project _tools/FolderScanRegression --disable-build-servers
```

FFmpeg 用例需要先构建主项目的 Debug x64 输出。临时音频和 SQLite 库在独立临时目录创建并清理。`-- --legacy` 是负向重现：应抛出慢文件阻塞全部批次的断言错误。

若 NuGet 的全局临时锁目录不可写，可以只为当前 PowerShell 进程指定临时目录，并禁用构建服务器：

```powershell
$env:NUGET_SCRATCH = Join-Path $env:TEMP 'codex-folder-scan-nuget'
dotnet restore _tools/FolderScanRegression --disable-build-servers -p:NuGetAudit=false -nr:false
```

调度分配测量使用合成输入，不代表实际音频扫描吞吐、完整应用内存或 WinUI 帧时间。

标签延迟写入回归链接生产队列代码，使用真实 SQLite 和 Windows 文件共享锁，覆盖占用/释放、快照、重复保存、重新打开数据库、扫描保护及失败恢复。标签写入器用文本写入替身隔离，因此不验证 ATL 各音频格式或真实播放器的句柄释放时机。

## 曲库重扫与性能门禁

```powershell
dotnet run --project _tools/FolderScanRegression -c Release -- --library-storage-gate
```

测试生成 512 个文件，并在 WAL 模式下对照两遍相同的启动扫描。断言覆盖活动曲目的编号、归属和修订，各业务表行数，撤销、歌词和待写标签的载荷字节数，以及检查点后的主库大小与已用页数。`LIBRARY_STORAGE_GATE_JSON` 同时记录检查点前后的主文件和 WAL 长度，未测量文件系统实际写入量。

同一进程测量重开连接后的首次全库读取、热全库读取、单首和 16 首增量读取、保存标签并读取增量，以及八条各带 1 MiB 封面的占用重试。重开连接时系统文件缓存仍可用。热路径报告七次测量的中位数，分配为进程范围内的托管分配。门禁检查增量的行数、投影和 SQLite 主键查找，并将分配与同次运行的整库读取及宽封面基线对照。毫秒数用于趋势观察。测试范围是 SQLite 和文件共享锁，扫描元数据读取和实际标签编码使用替身。
