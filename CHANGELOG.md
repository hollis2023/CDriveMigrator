# 更新记录（CHANGELOG）

## v0.1.13（2026-12-17）

- 「CPU 与内存」支持一键勾选可正常关闭的应用、逐项调整并查看勾选数量。确认后才发送关闭请求。

## v0.1.12（2026-12-17）

- 扫描时如因上级目录是联接或符号链接而跳过 Chrome 缓存，在扫描页显示路径及可读取的目标位置。

## v0.1.11（2026-12-17）

- 新增「CPU 与内存」页，按进程组查看短时 CPU 占用和私有提交内存。
- 选中可关闭的应用后，可一次发出正常关闭请求，并查看优化前后的 CPU 占用和可用物理内存。

## v0.1.10（2026-12-16）

- 在 AppData 扫描中单独列出 Chrome 网页缓存与 Service Worker 网站缓存。支持默认配置和编号配置，沿用扫描大小阈值。
- 两类缓存均按中风险逐项确认迁移。已迁移或含链接的上层目录沿用原迁移记录管理。普通缓存清理仍使用原白名单。
- 打包脚本按 UTF-8 读取版本配置，兼容 Windows PowerShell 5.1。

## v0.1.9（2026-11-12）
- **查看差异**：「④ 迁移备份」页新增「查看差异」按钮和右键菜单；删除备份的「安全检查未通过」对话框改为 是 / 否 / 查看差异。
  - 对比备份目录（如 `C:\Users\WK\AppData\Local\Kingsoft.cdm-backup-20261112131144`）与迁移目标（如 `D:\CDriveMigrator\C\Users\WK\AppData\Local\Kingsoft`），按第一、二层子目录列出两边大小/文件数和「仅在备份中」的字节数与文件数，按差异从大到小排序。
  - update/cache/temp/download/log/crash*/installer/package* 等目录标为「缓存/更新，可安全删除」；程序升级后被新版本取代的旧版本号目录（如 `12.1.0.29161`）标为「旧版本，可安全删除」；其余标为「需确认」。顶部给出结论行。
  - 后台线程执行，只读，可取消，60 秒上限（超时显示部分结果），跳过联接/符号链接；文字可选中，可「复制全部」。
- **重启后删除**：删除备份时先删除所有能删的内容（清除只读、短暂重试）；仍因拒绝访问/共享冲突删不掉的文件（例如被 explorer.exe 作为 WPS 右键菜单扩展加载的 `kdesktopshellext64.dll`），由管理员组件用 Windows 标准的 `MoveFileEx(路径, NULL, MOVEFILE_DELAY_UNTIL_REBOOT)` 登记重启后删除，再依次登记变空的父目录（由深到浅）和备份根目录。
  - 登记前只读地查明占用者（Restart Manager + 句柄表）；explorer 等受保护进程不会被结束，结果提示「被 explorer.exe 占用（右键菜单扩展），已登记重启后删除；也可在任务管理器中重启 Windows 资源管理器后再点删除」。
  - 不关闭其他进程的句柄、不结束受保护进程、不加载驱动；只允许登记 `*.cdm-backup-*` 目录内的路径。
  - records.json 记录 `BackupPendingReboot` 状态、待删路径和已释放大小；下次启动若备份已不存在，自动改为「备份已删除」。备份页与已迁移页显示「重启后删除」。
- **分卷打包**：新增 `build/split-package.sh`、`build/split-package.ps1` 和 `build/join.cmd.template`，生成的 join.cmd 为 CRLF、纯 ASCII，检查分卷是否齐全，`copy /b /y` 合并，`certutil -hashfile` 校验 SHA256，显示 [OK]/[ERROR]，结尾 pause；同时生成 SHA256SUMS.txt。`build.ps1 -Split` 一并生成。
- 版本号统一为 0.1.9。

更早版本见 README.md「更新记录」。
