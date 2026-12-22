# TODO —— 未完成事项
> **Gate 4 自动阶段（2026-12-21，验证 HEAD `119a313`，全量 1623/0；新增 114）**：FD-019~022、110~126 已逐项处理；**FD-020 部分未闭环**（宿主失联 UI 对账、SessionId 串行化、服务停止总时限）；FD-019/022 等管理员真机与畸形包 fuzz 待验。未 push、未进入 Gate5。详见 `docs/Gate4_宿主安全与并发修复执行记录_20261221.md`。
> **2026-12-22 Gate4 第一轮真机（用户授权）**：在既有授权源盘 K:（Disk8）完成：正式 UI 启动→自动 CHAP 登录→正常停止自动回联机；杀 UI 后 EngineHost 保活且重开重新附着；medium 连宿主管道被拒/提权可连、凭据 ACL 仅 SYSTEM+Administrators；无/错 CHAP 被拒、正确登录成功；Rescue 运行中/仅宿主时守卫均 exit3 拒绝；实网超大 ExpectedDataTransferLength（0x7FFFFFFF/0x80000000）被拒且宿主存活、随后重登成功；最终基线 mismatch0、无进程/缓存、Disk8 Online !RO。**第一轮当时 FD-020 未闭环、未做宿主被杀注入（当日晚第二轮已补并测，见下）。** 详见 `FlyDisk/docs/Gate4_真机测试记录_20261222.md`。
> **2026-12-22 晚 Gate4 第二轮真机（用户授权 G:）**：FD-020 三项补齐（`d4b2aa1`），并修真机发现的“未知会话空快照误清失联”（`212ba12`，未知会话读RPC统一 UnknownSession）；全量 **1641/0**、gate4-020 **30/0**。G(Disk5 EAGET)+K(Disk8) 实机：多盘成功启动（3260/3261）；FD-113（0.0.0.0/70000）与 FD-117（65535 多盘溢出）都在脱机前拒绝；host-kill→UI“与引擎宿主失联”不自动起宿主→空宿主重连仍显示“未找到原加速会话”；Rescue --restore 清理2条残留并恢复两盘。FD-118 真机恢复成功但同身份双候选/10s超时分支与服务20s预算真机未单独观测；**仍不宣称完整 Gate4 通过**。详见 `FlyDisk/docs/Gate4_真机测试记录_20261222.md` §6。
> **Gate 3 自动阶段交付（2026-12-21，验证 HEAD `d8f5bbb`，全量1509/0）**：16项自动范围交付；未做管理员真机/未push。残余：FD-023 ModeSense10与真实HDD RPM；FD-017 >4M槽同步回退/SLA；FD-018/024/109等管理员真机待验。详见 `docs/Gate3_停止启动与读路径修复执行记录_20261221.md`。
> **Gate 2 完成（2026-12-21，验证 HEAD `c2ec22d`，全量 1388/0）**：W9 状态机 **25/25 关闭**（高优先 8/8）；**FD-091 已按方案 B 实现异步检查点**（短暂停快照/后台写 index.async.tmp/尾日志续接，16/0）。按 G2-05 可通过 Gate2；正式延迟 SLA 基准、双 File.Replace 崩溃注入为残余验证项。详见 `docs/Gate2_W9账本修复执行记录_20261221.md`。


> **§31 最新（2026-12-20，T-M09-S2 修复通过，代码 `155c608`；全量 1248 passed / 0 failed）：** `CloneVolumeLock.AcquireBounded` 把 `FSCTL_LOCK_VOLUME` 放在独立线程，25s 有界等待、50ms 轮询用户「跳过本轮」、超时/取消只拒绝本轮停止；迟到取得的锁由 continuation 自动 UnlockAndClose，单飞闸防叠线程，`LockTimeout/LockBusy/LockCanceled` + 中英提示。真机 tm09g：23:09:50 点停→23:10:15.427 记 `等待 25000 毫秒仍未返回，按超时拒绝停止`→预置点击器立即点「强制停止」→`TargetReset`、drain 3 连败后 **撤销 62383 块/255520768 B、写回日志保留、W9 脏提交、state LastJournalRecoveryBlocks=62383**；旧心跳（含Get-Disk）在23:10:15.409→23:11:23.967无采样，但日志一直到23:10:22.393仍有记录，不能据此断言全系统停顿；23:11:23审计落盘，UI 23:11:50 显示 **已强制停止（账本：脏）**，不再永久挂死。**T-M09 源盘持续写失败边界关闭；按现有 G1-05 清单可进入 Gate2（开始前待用户确认）。** 基线已恢复、`--check L:` exit0；详见 §31。
> **§30 前序（2026-12-20，T-M09c 真机复现；未改产品代码，HEAD `5a81fd6`）：** 按同样场景（v4 DrainTimeoutMs=60000、DeferredWindowMs=10000、1GiB 确定性4K随机写→`Set-Disk -Number 7 -IsReadOnly $true`→真鼠标点停止）复现成功：22:35:52 UI/日志进入 **`正在停止：锁定克隆卷（刷空并卸载）`**（待写回58238块），22:36:13 `写回健康降级` 30000ms；心跳 22:36:30→22:39:01 停 150.5s、事件 13115 条；22:39:00 iSCSI ConnectionFailure，随后 **`停止加速：克隆卷锁定失败或无法确认，拒绝停止（…错误码5）`**（开始停止约188s，UI可见203s），根本没有走到 drain 超时提示。**这是已复现的 T-M09 源盘持续写失败缺口（前序误以为未复现，现更正）；T-M09 额外边界未通过，完整 Gate1/G1-05 不通过，不能进 Gate2。** 已清只读、联机、删自建测试文件/缓存、恢复 baseline；`--check L:` exit0。详见 Gate1 真机验收记录 §30。
> **§29 前序（2026-12-20，T-M09 真机补齐；未改产品代码，HEAD `9ff2bd6`）：** 连续两轮 100ms drain 超时（17000→15976 块）→ 在提示等待中真实重启 → 21:52:12 关机信号走强制停止同路径：保留 wb.journal 154,368,248 B、W9 脏、state 审计 15976 块/65437696 B；21:53:07 重启后 T6 重放 37501 块（31837 条记录）成功，1 GiB 文件 SHA-256 与期望一致；AutoReonlineAfterStop=true 自动联机、false 保持脱机且提示一致；清理后 `--check L:` exit0、baseline 恢复。**但额外用 `Set-Disk -Number 7 -IsReadOnly $true` 注入源盘只读 → 介质写保护19、写回降级 30000ms、约 3.5 分钟无日志、Windows 事件风暴并 iSCSI ConnectionFailure/卡死，未进入受控 drain；该边界未验并转未关闭风险。** T-M09 书面验收句通过，但**完整 Gate1/G1-05 仍不能宣称通过，不进入 Gate2**；未 push。详见 Gate1 真机验收记录 §29。
> **§29-S1（2026-12-20，只改测试）：** 新增并发写失败回归 6 项 PASS（降级唤醒全部写者、写组快速拒绝、有界 DrainWrites、日志保留）；`--tm09-s1` 6/0，全量 **1241/0**。未复现代码级死锁，真机源盘只读卡死风险仍未关闭。

> **§28 前序（2026-12-20，T-M04 多连接通过；T-M07 --deep /r 通过；提交 `81d861b`、`3b6fb2e`、`190c58a`；此前 §27 两个观察已由 `1d9bd63` 修复）：** 用户确认按推荐方案施工后：T-M04 目标上限 `MaxConnections=4`，会话级 CommandGate + CmdSN 乱序排队/按序交付，已有会话新连接须重新 CHAP；新增 13 项回归。真实 Windows MSiSCSI `QLoginTarget` CHAP 后 `QAddConnection`：无/错密钥「身份验证失败」，正确凭据 exit0，`SessionList 连接数量 2`（CID `01 00`+`0a 00`），L Healthy。T-M07 Rescue：`--timeout <秒>`（1..86400，超时 exit5）、`--deep /r` 额外警告/确认（`--yes` 也不豁免，`190c58a`）、逐行流式输出+约 5s 心跳、Ctrl+C 取消 exit130、Job Object KILL_ON_JOB_CLOSE 清进程树；Rescue self-test **47 checks**。真机 `--repair L: --deep --yes --timeout 20` → exit5/20136 ms、chkdsk 残留0，真实 Ctrl+C → exit130/4065 ms；事后 `--check L:` exit0。全量 **1235 passed / 0 failed**（`b_tm04_full.log`）。base 已恢复：schema2、mismatch0、无进程/缓存/iSCSI 盘、Disk8/9 Online。**T-M04、T-M07 通过；T-M09（关机中断/源盘持续失败）未做；完整 G1-05 仍未过，不进入 Gate2**。详见 `docs/Gate1_真机验收记录_20261220.md` §28；下方旧「T-M04/T-M07 待办」为历史状态。

> **§27 真机更新（2026-12-20，T-M05 通过、T-M11 补齐后通过，未改产品代码）：** 本机 SCM 已允许建服务：`FlyDiskEngineHost` 注册/启动成功（PID9148 Session0，管道可连，UI 只有该服务宿主并由它启动 L 加速）；结束 UI 后服务宿主仍活，重开 UI 显示已重新附着 1 个加速会话；带活动会话 `sc stop` 583 ms 到 STOPPED（`shutdown stop: orderly stop done; ledger=Clean; cleanupComplete=True`），先关 UI 再 `sc stop` 23 ms，无 FlyDisk/EngineHost 残留，随后删服务、恢复 baseline。**T-M05 通过。** T-M11 补齐：K+L 双保护启动成功；停止全部→停止中再点「跳过本轮（强制停止）」→确认，Disk8 撤销 **2412 块 / 9,879,552 B** 并保留 journal 57,924,544 B、W9 脏、state `LastJournalRecoveryBlocks=2412`；关掉 `写回尚未落盘…` 通知后粘性标志仍生效，Disk9 也「已跳过本轮，正在强制停止（账本将记为脏）」并被强制停止（FD-081）。用独占 TCP 监听占住 127.0.0.1:3261 令第二盘端口绑定失败：UI `启动失败` 点名磁盘9 `通常每个套接字地址…只允许使用一次`，已起的 K 会话整体回滚停止、无 iSCSI 克隆残留。**T-M11 通过。** 未改产品代码；全量仍 1218/0 未重跑；baseline 已恢复（mismatch0、无进程、无缓存、服务已删、Disk8/9 Online）。剩余：T-M04 已有会话新连接、T-M07 --deep /r 进度/取消/超时、T-M09 关机中断/源盘持续失败；完整 G1-05 仍未过、不进 Gate2。详见 Gate1 真机验收记录 §27。

> 只记**还没做完 / 卡在哪 / 下一步动什么**；路线与 W8+ 顺序以 `D:\机械增压\FlyDisk_下一步工作清单与方案.md` 为准。
> 已完成的 W2–W7、W8.0、W8.1、界面重构、AntdUI 并线、W8.2 非真机批次与停止方案 K、W8.3 组提交、2026-12-17 启动兜底修复 / `smoke_startup.ps1` / 独立救援工具 `FlyDisk.Rescue` 不再重复；历史见 `docs/` 与 Git 历史。
> **仅代码复核 §23（2026-12-20，无新真机、未改产品代码）：** T-M04「已有会话新连接需 CHAP」在现版不可达——`FlyDisk.ISCSI/ISCSI/ISCSI.Server/ISCSIServer.Parameters.cs:24` 固定 `MaxConnections=1`，`ISCSIServer.Login.cs:400` 夹回 1，`:168-171` 在 CHAP 分支前返回 TooManyConnections（§10 实机「连接太多。」一致），T-M04 仍部分；T-M07 `--deep /r` 只读复核未见进度/取消/超时实现（`FlyDisk.Rescue/Program.cs:843,852,853,1120-1124` 输出退出后才打印、`timeoutMs=0`→WaitInfinite，无 CancelKeyPress/超时 CLI），未真机运行，仍待验。详见 `FlyDisk/docs/Gate1_真机验收记录_20261220.md` §23；完整 G1-05 仍未过、不进入 Gate 2。

> **T-M11 多盘真机（2026-12-20，§24，部分通过，未改产品代码）：** 仅 L:/K: 源盘、M: 整盘缓存。多选 K+L → 逐盘占用预检（真实捕获「正在检查占用」第 1/2 块盘（磁盘 8）、已检查 131 / 162 个进程、14% 进度）→ 在第二盘 Disk9(L) 占用提示选「终止启动」后两盘仍 Online !RO、状态未误记。启用自动 iSCSI 登录后两次实启成功：iSCSI Disk10(K) / Disk11(L) Online !RO，原盘 8/9 Offline，UI `多盘同时加速：2/2 块在运行`，日志 `全部 2 块盘已启动`；停止全部后 K 自动回 Online、L 因 L2 保持 Offline，账本干净。曾因临时 config `EnableAutoIscsiLogin=false` 只起 target 未挂卷（非产品缺陷），改 true 后重测成功。未实际触发第二盘硬失败或停止中途「强停/跳过」确认分支，仍 T-M11 部分通过；完整 G1-05 未过、不进 Gate2（全量仍 1218/0 未重跑；baseline 恢复、无进程/无缓存）。

> **T-M12 重建发布包复验通过（2026-12-20，§26，未改产品代码）：** 经用户 m09366 确认，重建的 20261220 两套 zip 解压后仅用包内文件复验通过：完整版自包含 56,583,426 B（SHA-256 `94f3a944…`）、lite 9,879,287 B（SHA-256 `79cf2813…`）。两包主程序均正常显示主窗口（完整 PID19732 / lite PID19616），`FlyDisk.EngineHost.exe` 独立启动且命名管道连接成功，`FlyDisk.Rescue.exe --self-test` 输出 `self-test passed (42 checks)`；帮助 237930 B、8 份许可证、docs 30 文件及支持文件哈希与源一致，三 exe `FileVersion=0.9.0.0`、`ProductVersion=0.9.0-beta+15a5aae…`。lite 的 EngineHost 为框架依赖多文件（需 .NET 10 Desktop Runtime，散装 DLL 须保留）。旧 §25 的 v0.9.0-beta 旧包 FAIL 为历史；baseline 已恢复、无进程/无缓存，全量仍 1218/0（未重跑）；完整 G1-05 仍未过（T-M04 新连接、T-M05、T-M07 --deep 等、T-M09 关机等、T-M11 强停/硬失败等），不进入 Gate2。

> **T-M12 旧发布包（2026-12-20，§25，历史 FAIL；§26 重建已复验通过，未改产品代码）：** 两套官方 v0.9.0-beta zip 解压到 scratch 后主程序均启动即崩：退出码 -532462766 (0xE0434352)，.NET Runtime 事件 `InvalidOperationException: 只要在线程上创建了任何控件，则线程异常模式将不能再有任何更改。` at `FlyDisk.Program.Main()`（旧 Program.cs:103；完整版 .NET10.0.15、lite10.0.9）。zip 条目 313/40 均无 FlyDisk.EngineHost.exe / FlyDisk.Rescue.exe；有8份许可证/README/docs，帮助因启动崩未验证。无进程/无缓存，config/state SHA256与baseline一致。**T-M12 FAIL（需用户确认后重建/重打包再验）；完整G1-05未过、不进Gate2。**


> **2026-12-20 SMART 修复与管理员页真机复验通过（1210/0，T-M10 管理员 SMART 页路径）**：用户确认后修 `FlyDisk/Engine/SmartCounters.cs` 的 SCSI ATA PASS-THROUGH 12/16 CDB、0x72 sense、直连 ATA 任务文件静态对齐，新增8项回归，全量 **1210 passed / 0 failed**。重启恢复后管理员 FlyDisk SMART 页成功读取 L: #9 WDC（25°C、22属性，有 F1/F2）与 K: #8 USB 3.1 Device HDD2（31°C、17属性，无 F1/F2），均显示“SMART 已读取”（§20）；§19 的 UASPStor/I/O 无响应为历史阻塞，已恢复并清理 baseline。T-M10 管理员 SMART 页临时探测路径通过；完整 G1-05 仍未过。详见 `docs/Gate1_真机验收记录_20261220.md` §18–§20。 **§21：** 用 65 B 合成非空 wb.journal（M: 自有 scratch，明确非真实日志）做 Rescue 门探针：`--status` 能检出；但 `--check L:` EXIT=0 无警告；L: 经确认盘号/身份并 Offline 后，`--online 9 --yes` 与 `--restore --yes` 均直接联机 EXIT=0（restore 仅建议警告）。**§21（修复前历史，§22 已修复并通过）：当时真机证实 T-M07 的 nonempty-journal online/check/restore 门 FAIL**（FD-111 当时未实现）；该轮未改产品代码，清理恢复 baseline、无进程/无缓存，当时仍 1210/0。 **§22（2026-12-20，用户 m08484 确认后已修复真机通过）：** Rescue 写回日志门共用主程序只读探针（`FlyDisk/Engine/JournalTrustProbe.cs`），`--check` / `--restore` / `--repair` / `--online` 在改动磁盘/日志前对非空/损坏/未知日志 fail-closed **exit 3**，普通 `--yes` 不绕过；仅 `--journal-risk-override` 且终端准确输入 `OVERRIDE-JOURNAL-RISK` 才能越障并写 `rescue.log` 审计。自动全量 **1218 passed / 0 failed**（1210+8），Rescue self-test **42 checks**；仅 L:/K: 源盘、M: 整盘缓存真机用 65 B 合成哨兵：四命令 exit3 且未改盘/哨兵不变，错词 exit1 仍脱机，正确词 exit0 联机并留审计，删除哨兵后 `--check L:` exit0；baseline/无进程/无缓存已恢复。**T-M07 的非空 journal 门已修复真机通过；T-M07 整体仍部分（`--deep /r` 等未验）；完整 G1-05 仍未过，不进入 Gate 2。** 详见 `FlyDisk/docs/Gate1_真机验收记录_20261220.md` §22。
> **2026-12-20 真机续测补丁 T-M06（提交 `d5af938`）**：提权 EngineHost 管道 ACL 收紧，修复前同账号 UAC 过滤令牌可连接 → 修复后被拒，提权客户端仍可连接；新增 5 项回归，当时全量 **1202 passed / 0 failed**（1197 + 5；SMART修复后为1210/0，见下条），详见 `docs/Gate1_真机验收记录_20261220.md` §9。T-M05 服务创建被本机 SCM 拒绝而阻塞；完整 Gate 1/G1-05 仍未通过，不进入 Gate 2。**T-M04 后续轮次（部分通过，全量仍 1202/0）**：真实 Windows MSiSCSI 手动 CHAP 正例与无/错密钥负例实测通过；已有会话新增第二连接未取得真机负例（返回“连接太多。”）。手动 QLogin 会话下的正常停止被 ExternalConnections 拒绝，强制停止成功、账本脏，手动重联后 L:/M: Healthy，环境已恢复；细节见 `docs/Gate1_真机验收记录_20261220.md` §10。**T-M07 后续轮次（代码 `67b4923`，部分通过，全量仍 1202/0）**：Rescue 写入门改为同时检查 FlyDisk.exe 与 FlyDisk.EngineHost.exe；无 UI、仅宿主存活时旧版未拒绝，修复后 `--status` 明示宿主、`--online 999 --yes` 被 exit 3 拒绝，selftest 27 项。真实只读 --check L: 已通过（fsutil 无损坏、chkdsk /scan exit 0、1.09 秒）；真实 offline 盘的 `--online 7 --yes` 已通过（§15）；`--restore --yes` 的后续真机通过见 §16；§17 `--repair L: --yes` 实际 `chkdsk /f` 已通过（退出码1发现并修复 MFT/卷位图标记，1104 ms；修复后 `--check L:` exit0）；`--deep /r` 与非空 journal 门当时仍未验（§21 为修复前 FAIL 历史；§22 已修复并经真机通过，1218/0），见同记录 §11、§15、§16、§17、§21、§22；环境已恢复 baseline、无进程残留。 **T-M09 后续轮次（部分通过，未改代码，全量仍 1202/0）**：临时 DrainTimeoutMs=1000 ms，在 L: 上 256 MiB 确定性随机 4K 写后真鼠标停止；1044 ms 有界超时提示（剩余 2626 块 / 10,756,096 B），真鼠标选择继续等待一轮后排空、W9 账本干净；手动重联后整文件 SHA-256 与期望一致。后续 §14 已补强制停止保留日志→待恢复审计→T6 重放通过；源盘持续失败、关机中断等仍未验，见 `docs/Gate1_真机验收记录_20261220.md` §12、§14；环境已恢复 baseline、无进程残留。 **T-M08 后续轮次（通过，未改代码，全量仍 1202/0）**：真实回环强制 CHAP raw iSCSI 客户端单条 SCSI WRITE(16) 16 MiB（LBA 913496、32768 块、CDB 16 字节）在极速·保护模式下成功返回；读回哈希一致，16,777,328 B 写回日志排空，写源 4 次共 16.0 MiB，停止→重联后源盘前 16 MiB SHA-256 与期望一致。证据 `docs/Gate1_真机验收记录_20261220.md` §13；环境已恢复 baseline、无残留。 **T-M09 强制停止/保留日志续测（§14，未改代码，全量仍 1202/0）**：临时 DrainTimeoutMs=100 ms，L: 上 1 GiB 确定性随机 4K 写后真鼠标停止，113 ms 时提示剩余 11724 块 / 48,021,504 B；真鼠标选“强制停止”后 journal 仍 64,850,272 B（mtime 未变），state 记 LastJournalRecoveryBlocks=11724（LastDropped=0）并弹出待恢复提示；下次启动 T6 报 15831 块，真鼠标“重放”成功（268 条记录/15831 块），停止→重联后整文件 1 GiB SHA-256 与期望一致；环境已恢复 baseline、无残留。关机中断/源盘持续失败等仍未验。 **T-M07 Rescue `--restore --yes` 续测（§16，未改代码，全量仍 1202/0）**：管理员 Set-Disk 制造 Disk7 真脱机的起点下，`--restore --yes` exit0，清理 0 会话→联机命令执行→已验证在线；Get-Disk 7 Online !RO、L/M Healthy；仅新增 rescue.log（172B）并已随 baseline 恢复清除，无进程残留。`--repair`/`--deep` 当时未验（后续 §17 已补测 `--repair`；`--deep` 仍待验，非空 journal 门已在§21真机证实 FAIL），T-M07 仍部分通过。 **T-M07 Rescue `--repair L: --yes` 续测（§17，未改代码，全量仍 1202/0）**：向 `--repair L:` 喂 n 时 66 ms 取消 EXIT=1、卷状态不变；带 `--yes` 实际运行 `chkdsk L: /f`，报告 MFT/卷位图标记问题并“Windows 已更正文件系统”，chkdsk 退出码1（发现并修复，1104 ms），坏扇区 0 KB；随后 `--check L:` exit0、扫描无问题（1056 ms），Disk7 Online !RO、L/M Healthy；已恢复 baseline、清 rescue.log、无进程。`--deep /r`、进度/取消/超时仍未验；非空 journal 门已在§21真机证实 FAIL，T-M07 仍部分通过。
> **最后更新：2026-12-20（Gate 1 中低 32 项完成：FD-053～084，中 23 低 9；静态测试当时1197/0（SMART修复后1210/0） = 基线 752 + 高优先 246 + 中低 199；验证代码 HEAD `7d0b90b`，04 区间 30 个逻辑提交；此前高优先 15 项已完成（998/0）；管理员真机已授权并完成部分验收（见 docs/Gate1_真机验收记录_20261220.md）；完整 Gate 1/G1-05 仍未通过，不进入 Gate 2）**。

## 现在最该做的（发布后优先）

| 事项 | 现状 / 下一步 |
|---|---|
| **Gate 1 中低优先（2026-12-20 已完成）** | FD-053～FD-084（中 23、低 9）全部完成并逐项关闭：04 区间 30 个逻辑提交（29 个代码修复 + FD-072 契约文档；FD-060/FD-073 由 FD-044/FD-050 同源修），全量 **1197 passed / 0 failed**（998 → 1197，+199）。验证代码 HEAD `7d0b90b`，记录 `docs/Gate1_中低优先修复执行记录_20261220.md`。**下一步：按 G1-05 清点剩余真机项（管理员真机已部分通过，仅允许 L: 源盘 / M: 整盘，其余待验）；完整 Gate 1 未过，不进 Gate 2。** |
| **SMART 读取修复（2026-12-20 已修，1210/0；管理员 SMART 页真机复验通过，§20）** | 用户 m07114 扩权机械源盘 L:/K:、缓存仍 M: 整盘。已修 `FlyDisk/Engine/SmartCounters.cs` 的 SAT CDB12/16（`LBA_LOW=0x01` 等布局/flags）、0x72 sense、ATA 任务文件静态对齐；新增8项回归（1202+8=1210 passed / 0 failed）。管理员 FlyDisk SMART 页在 L: #9 WDC 读到 25°C/22属性/F1+F2、在 K: #8 USB 3.1 Device HDD2 读到 31°C/17属性/无F1F2，均“SMART 已读取”；T-M10 管理员 SMART 页临时探测路径通过（未测加速会话内读/主页温度卡片）。§19 为历史阻塞，详见 `docs/Gate1_真机验收记录_20261220.md` §18–§20（含 J: 只读越界披露）。 |
| **Gate 1 高优先（2026-12-20 已完成）** | FD-001～FD-004、FD-042～FD-052 全部完成并逐项提交（基线 `5bcd4f4` 起 14 个提交），全量 **998 passed / 0 failed**（752 + 新增 246；另有 3 项回环 fuzz）。记录：`docs/Gate1_高优先修复执行记录_20261220.md`。**Gate 1 中低 32 项（FD-053～084，04 册）已于 2026-12-20 完成（全量 1197/0，见新增行）**；**管理员真机已获授权并完成部分验收**（源盘只用 `L:`、缓存盘只用 `M:` 整盘；T-M01/停止→手动重联/L2校验修复→启动/32MiB写读→重联后哈希一致，后续 T-M06 ACL、T-M04 手动 CHAP 正反例（部分通过，§9/§10）、T-M07 Rescue 与 T-M09 限时排空/强制保留日志+T6重放（部分通过，§11/§12/§14）、T-M08 单条 16 MiB SCSI WRITE(16)（通过，§13），记录 `docs/Gate1_真机验收记录_20261220.md`；其余待验）；**完整 Gate 1 验收未通过，不进入 Gate 2**。 |
| **W8.2 收尾** | 主体已落地（原 557/557，现基线 593/593）：A-1/A-5/L2 可信/A-2a/A-4/A-2b/B-3/B-4/B-9/B-2/C 组/B-1/C-6、停止安全门 K（锁卷→克隆盘临时脱机→锁保持中登出）均已落地并真机复验。**R9 空闲环境复测已于 2026-12-16 通过**（16 MiB 工作集、8 KiB 块、三遍中位：4K QD1 13,974.78 IOPS、4K QD32 82,764.99 IOPS、64K 顺序 427.77 MB/s、1 MiB 顺序 704.00 MB/s，见 docs/W8.2-0_真机预验证记录_20261215.md §七）。**T6 真机界面可执行项 2026-12-16 已验证**（三档启动与状态栏、重联页/手动与自动联机、快速测速对比、自启任务创建/删除、120 DPI；修复弹窗 `**` 标记、占用日志重复词、测速路径双反斜杠），记录见 docs/UI导航重构与主页改版_施工计划_20261209.md 末尾；仅剩硬件/重启受限项（真实 SMART 温度、实际重启自启、H 加速前后测速对比）。 |
| **Gate A（2026-12-17 完成，不写产品代码）** | POC-0 **判死**（同 target 第二次登录 `0xEFFF003F` 被拒；双 target 同一 LUN 触发 disk 158 + partmgr 59，第二块盘 Offline+ReadOnly；未装 MPIO）→ 多会话不进产品、不启动 POC-1。W11 无应用收益（热读 FlyDisk 缓存 156–219 MB/s < Windows 文件缓存 666 MB/s；写/复制慢于裸盘，极速·保护最慢）→ 不启动 POC-1/W12。E2 L1 独立价值 <10%（实测为负）→ 需出 L1/预热简化书面计划（不改默认值）。L2 RTO 5.35 GiB 占用崩溃后校验 43.9–95.4 s，推算 256 GiB 35–76 min/1 TiB 2.3–5.1 h → **W9 优先**。附带发现：L2 校验后直接启动触发 partmgr 59/克隆盘只读。反作弊快筛按用户指示暂缓。详见 `docs/GateA_低成本生死判定_记录_20261217.md`。 |
| **W9 写放大方案 A 已落地并真机复测通过** | 2026-12-17 实现最终格式：v5 检查点 13 B/槽 + LogVersion=2 紧凑分帧日志（18 B/Insert，≤64 op/帧），静态 707/707。免管理员真机复测（`docs/测试报告/W9/raw_acceptance_20261217_compact.txt`）：700k 块（8 KiB，5.34 GiB）强杀 Recovered load 1.16 s / 进程 1.78 s，保留 99.9954%（未落帧尾批 32 op = 256 KiB miss）、2000/2000 正确；M1 12.87 MB vs v4 实际 14.70 MB = **0.875× 通过**；M2 多会话 10 轮 **0.0084–0.0136× 通过**；v4 迁移通过。**待做**：物理盘脱机/iSCSI/L2Verify/SMART/USB 无 SMART T6 真机（需管理员权限）；空闲窗口检查点优化。 |
| **L1 方案 A 已采用** | 2026-12-17 用户确认：`EnableMemoryCache`/`EnablePreheat` 默认 `false`；预热同时要求 L1 开启；`ConfigSchemaVersion=4`，`TryMigrate` 把 v2/v3 配置迁移到 v4 并关闭旧默认的 L1/预热（给一次性提示，其它配置保留）。全量测试 702/702；方案 A 性能数据见 `docs/GateA_低成本生死判定_记录_20261217.md` §4.1/§4.2（热读约慢 2×但仍慢于 Windows 文件缓存；释放约 4 GiB）。方案 B 固定小上限仍为备选。原始日志 `docs/测试报告/GateA/raw/optionA/`。 |
| **W8.4 本地 iSCSI 访问控制（已完成，管理员真机待补）** | 2026-12-17 落地：fork 服务端/客户端 RFC 3720 单向 CHAP（算法 5=MD5，失败 `AuthenticationFailure` 并先发后关，授权回调仅成功后触发；已有会话第二连接也要求 CHAP）；`TargetService` 启动强制 CHAP；`IscsiInitiator` 登录选项带凭据（ANSI 缓冲清零）；`IscsiCredentialStore` 16 位随机密钥 + DPAPI 本机加密 + ACL Admin/SYSTEM，存 `%ProgramData%\FlyDisk\iscsi-chap.dat`；设置页「本地 iSCSI 访问密钥…」显示/复制/重置；中英帮助文档手动挂载 CHAP 步骤；协议/凭据测试 29 项通过。**待补**：真实 Windows MSiSCSI 发起程序 + 真实盘端到端（需管理员）。 |
| **W14 引擎/UI 分离（已完成，管理员真机待补）** | 2026-12-17 落地推荐方案：独立 `FlyDisk.EngineHost.exe`（控制台/受监护 + `--service` Windows 服务模式），命名管道 JSON 行 IPC + 管道 ACL（SYSTEM/Administrators/当前宿主用户）；`IEngineSession` 统一本机 `TargetService` 与 `RemoteEngineSession`；UI 关闭/崩溃不中断会话，重开自动 `listSessions` 重新附着；`LogService` 跨进程共享写+重试；宿主语言同步；W14 16 项进程/IPC 测试通过。**待补**：Windows 服务注册、真实脱机盘/iSCSI 端到端（需管理员）。 |
| **UI 稳定性/性能修复（2026-12-17 已落地）** | Form1 日志有界队列+批量刷新、告警合并、SMART 重入保护、1 秒心跳合并、卡片仅变化刷新；Inspector 最小化速度方块继续刷新、聚焦/滚动不被重置；共享字体/图标缓存；NavItemsPanel 动画打断颜色；UiAnimationClock/LocalizationManager 安全遍历；SmartInfoForm/ReportForm/BenchForm/ReonlinePage/L2Manage/PickerForm 竞态、剪贴板异常、异步加载/关闭竞态、新行主题、磁盘环境快照缓存。 |
| **界面真机验收** | 2026-12-16 已完成可执行项（三档启动/状态栏、重联动作、快速测速对比、自启任务创建/删除、120 DPI）；真实 SMART 温度/健康属性显示已于 2026-12-20 管理员 SMART 页真机通过（§20：L 25°C/22属性/F1+F2；K 31°C/17属性/无F1F2）；仍待实际重启后的自启静默拉起、H 加速前后快速测速对比。 |
| **未闭环的真机验收** | W6 写回（4K QD1 确认约 1.2 ms、仍高于 1 ms；100 GB 安装、drain 不丢）、W7 512 B / 非对齐压测、W2 L1 上限 32 GB 压测、W4 L2 守卫极端配置、W5 预热应用级量化、4Kn / 520 / 528 / 4104 字节扇区；W8.3 已完成进程强杀+日志重放 20 轮（见 `docs/W8.3_组提交_实现与真机验收_20261216.md`）。 |

## 缓存 / 存储 backlog

| 事项 | 现状 / 卡点 / 计划 |
|---|---|
| **L2 账本崩溃安全（W9）** | **核心实现已落地（2026-12-17，702/702）**：v5 检查点 + append-only 日志 + 重放/校验/故障注入/检查点轮换/v4 迁移/L2Verify/TryClear；Recovered 仍受 W8.2-3 可信门约束。**真机验收未做**：16 GiB RTO/强杀/写放大；计划与实施记录见 `docs/W9_L2账本增量日志_施工计划_20261217.md`。 |
| **L2 容量上限改「槽位数上限」+ 启动两级警告** | 字节上限已放开，容量受卷空间与 `1<<30` 槽数存储上限约束；剩余两级阈值口径、启动警告形态、“本次不再提醒”、与 L2 管理合计行关系。 |
| **L2 寿命 / 写放大** | QLC / 无 DRAM 的盘做 L2 时 4K 随机写敏感；考虑小型内存缓冲 / 顺序写；与 W9 相关。 |
| **L2 容器是否加 `FileOptions.WriteThrough`** | 未定。现在是 `None`：脏页延迟回写、吃系统内存，但页缓存也是一层免费缓存，需要权衡。 |
| **L1 预读取 / 手动缓存快照** | 未实现。可记录 L1 块号清单按清单预读（命中 L2 不打源盘），或保存/录制缓存快照（完整数据/仅索引两种格式）。 |
| **缓存与 Windows 文件缓存的重叠** | 未量化；用 W11 的 E2 实验（Windows 热 vs FlyDisk 安全模式热）决定 L1 独立价值。 |
| **缓存管理移出读写路径** | 最小化对前台 IO 的影响；与多会话 / W14 评估一起看。 |
| **机械盘本身优化 / 智能缓存管理** | 远期；按访问记录判断文件相关性、提前预读、顺序文件不入缓存等，未立项。 |
| **SMR 盘探测 / 告警** | SMR 持续随机写只有个位数 IOPS，缓存救不了；启动时识别并提示；见路线 W10。 |

## 产品 / 兼容性

| 事项 | 现状 / 卡点 / 计划 |
|---|---|
| **iSCSI 克隆盘被判「冗余路径」根因** | 绕行方案（检查 + 自动恢复 + 脱机起步）有效，根因未查明；USB 目标盘联机起步 / 重启时序仍可能触发 partmgr 59。**Gate A 新证据（2026-12-17）**：L2 校验后源盘保持脱机直接启动触发 partmgr 59/克隆盘只读，先联机再按 `TryOffline`（含 IOCTL_DISK_UPDATE_PROPERTIES）脱机后启动正常；需在 W10B/partmgr 59 专项评估。详见 `docs/iSCSI克隆盘被判冗余路径_排障记录.md` 与 `docs/GateA_低成本生死判定_记录_20261217.md` §5.2。 |
| **读不到 SMART 0xF1 的桥 / 盘** | 已改为 fail-closed：读不到 / 未证明可靠 / 无基线一律不可信，启动时必须校验/清空/中止；隐藏 `AllowRiskBypass` 只是强警告里的风险接受。未做：厂商专有 SMART 命令。 |
| **“使用前请知悉”按版本确认** | 每次修改风险文案的新版本都要用户重新点同意；下次改文案时一起做。 |
| **本地化** | 更新已有中英文表述；增加更多语言。 |
| **支持 CLI** | 独立救援工具 `FlyDisk.Rescue.exe` 已提供 `--status/--restore/--cleanup/--online/--check/--repair`（2026-12-17，分离项目，不依赖主程序 UI）；主程序自身的 CLI/开机自动加速仍与自启一起设计。 |
| **开机自动加速** | 开机自启程序已落地（任务计划登录触发 + 最高权限，不弹 UAC）；**开机自动开始加速未做**，会碰 L2 账本可信判据，需与 CLI 一起设计。 |
| **多盘同时加速每盘单独启停** | 现在是多盘一起停止；需要会话级独立控制。 |
| **帮助文档 / 设置页 / 模式页** | 帮助文档已同步三档模式、L2 可信、写回日志；但仍内嵌旧对话框（`TopLevel=false`），要彻底页内控件化，需把 `Settings` / `ModeManageForm` 改成 UserControl（含 `DialogResult`/`Close` 改事件、本地化改手动刷词）。 |
| **`DeferredWindowMs` 仍在模式页** | 路线建议收进 `config.json` 高级项；现在仍暴露在模式页的「写回窗口」列。 |
| **多会话 iSCSI POC** | **Gate A POC-0 已判死（2026-12-17）**：无 MPIO 时同 target 第二次登录被拒、双 target 同一 LUN 触发 partmgr 59；不进入产品、不启动 POC-1。若未来重启评估，需先获用户同意安装 MPIO 并单独立项；文档见 `docs/多会话iSCSI_POC_施工计划.md`。 |
| **兼容性矩阵 / partmgr 59 专项** | 未做；见路线 W10B。 |

## 已下线 / 不再做

- **远程加速**（2026-12-08 整体下线）：源码归档在仓库外；将来若要做远程缓存，用标准 iSCSI initiator 作为块源，不要自建私有协议。
- **缓存替换算法竞赛（ARC / S3-FIFO / TinyLFU）、W8.1 P2 接收线程内联**：已评估/已验证为负优化或收益不足，不再列入待办。
- **多会话、W9、W12 内核门**：必须等 Gate A 数据，不默认投入。

## 工程 / 发布

| 事项 | 现状 / 卡点 / 计划 |
|---|---|
| **测试工程在仓库外** | UI 测试源在 `E:\桌面\机械增压\_测试`（1197 项 = 基线 752 + Gate 1 高优先新增 246 + 04 册中低新增 199；含 W8.4 CHAP 29 项与 W14 EngineHost 16 项），仓库内现有 `smoke_stress.py`（交互式 I/O 冒烟）与 2026-12-17 新增的 `smoke_startup.ps1`（管理员启动真实 exe，检查窗口与 `crash.log` 后关闭）；长期考虑把可公开的单元测试/CI 迁入仓库。 |
| **FlyDisk.Rescue 发布打包** | 独立救援项目已在 `FlyDisk.Rescue/` 落地（自检 26 项通过，2026-12-17）；主程序当前自包含单文件，救援 exe 需单独 publish（或完整版改共享运行时目录布局），2026-12-20 已随重建的两套 zip 一并发布并经 §26 解压复验通过（完整版三者自包含；lite 主程序框架依赖单文件、EngineHost 框架依赖多文件，需 .NET10 Desktop Runtime，散装 DLL 须保留；旧 §25 FAIL 为历史）。 |
| **发布流程自动化** | 目前手动构建两套包（自包含 + 框架依赖单文件）+ 打包 + 创建 Release；可加脚本 / GitHub Actions，统一版本号、zip 命名、校验和与 Release 说明（当前发布仓库 `XuanJade/HDD-Supercharger`）。 |
| **贡献流程 / issue 模板** | 目前直接提 PR / Issue；需明确开发前 issue 确认、bug 报告模板（系统信息、盘型号、模式、日志片段）。 |
| **更新检查** | `UpdateService` 已指向发布仓库 `main` 的 csproj；若仓库默认分支或项目路径变化会静默失效（只影响提示，不影响程序）。长期可改用 GitHub Releases API / `releases/latest`。 |

## 已知风险（不是 TODO，是使用前提）

- **极速模式（无断电保护）**：断电、蓝屏、强杀会丢写回窗口内已确认写——设计如此，启动前红字强确认。
- **L2 失败关闭**：读不到 SMART 计数、没有基线、盘被外部写过的 L2 一律不可信，必须校验 / 清空 / 中止（风险接受需显式二次确认并审计）。
- **本地 iSCSI 认证（W8.4 已完成）**：强制 CHAP，密钥在设置页「本地 iSCSI 访问密钥…」查看/复制/重置；管理员真机端到端仍待补。
- **引擎宿主进程**：W14 起引擎在独立 `FlyDisk.EngineHost.exe` 中运行；不要在任务管理器直接结束它（等于强行中断加速）；请重新打开主界面停止加速。
- **Beta**：不要把它当作重要数据的唯一保障。
