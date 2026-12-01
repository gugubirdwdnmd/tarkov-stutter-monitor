# 程序性能诊断台

给 Windows 游戏玩家和应用用户用的故障记录器。录下掉帧、卡顿、闪退或无响应发生的时间，再对照那一刻的系统活动，缩小排查范围。

[下载 Windows x64 版](https://github.com/gugubirdwdnmd/tarkov-stutter-monitor/releases/latest) · [English](README.en.md)

## 界面预览

主窗口显示录制状态、帧时间与硬件趋势。

![程序性能诊断台主界面](docs/screenshots/main.png)

录制结束后，点击结论卡片筛选时间轴，再点一条事件查看证据。下面是一次真实录制。

![可点击的诊断时间轴和 2.09 秒卡顿详情](docs/screenshots/diagnosis.png)

## 功能

- **逐帧与掉帧分析**。记录帧间隔、1% Low、P99 帧时间和可用的 GPU 活动时间。
- **硬件与进程采样**。记录逻辑核、CPU/GPU 温度、频率、功耗、磁盘延迟、网卡吞吐及后台进程突增。读不到的指标留空。
- **卡顿前后对比**。把长帧附近的调页、内存和进程活动与此前基线对齐。
- **崩溃与无响应**。匹配 Windows 错误事件；塔科夫额外支持战局阶段、连接报错和 Unity 崩溃转储分析。
- **实时预警**。在高温、CPU 满载、显存紧张、内存调页压力或磁盘拥堵持续出现时提示，并记录触发时间。

## 下载与使用

1. 从 [Releases](https://github.com/gugubirdwdnmd/tarkov-stutter-monitor/releases/latest) 下载 Windows x64 ZIP，完整解压后运行 `TarkovMonitor.exe`。保持包内的 PresentMon 与主程序同目录，点「管理员模式」启用逐帧采集。
2. 点击「选择程序」并开始录制。开发版默认按窗口标题列出应用，可展开后台进程，塔科夫自动录制由你勾选开启。已发布的 1.4 在管理员模式会自动识别塔科夫。遇到明显卡顿，可按 `Ctrl+Alt+F9` 标记。
3. 目标退出或手动停止后，点「上次报告」（1.4 中叫「查看诊断」）看最近结束的录制及时间轴，或导出 ZIP。原始记录默认保存到 `%LOCALAPPDATA%\TarkovMonitor\Reports`。

没有管理员权限时，可先检查可用的资源采样和 Windows 报错。没有 NVIDIA 显卡或未读到传感器时，对应数据会留空。报告会包含进程名和硬件指标，分享前请先查看内容。工具在本地录制并保存，不会自动上传报告。

## 输出数据

| 文件 | 内容 |
| --- | --- |
| `diagnostics.txt`、`report.txt` | 异常结论、证据覆盖、预警、采集状态 |
| `frames.csv`、`seconds.csv` | 逐帧间隔和秒级硬件快照 |
| `markers.csv`、`stutter_windows.csv` | 手动和自动标记，标记前后各 5 秒及此前基线 |
| `process_index.csv`、`process_samples.csv`、`process_spikes.csv` | 进程标识、保留的进程采样及占用突增 |
| `cpu_cores.csv`、`devices.csv`、`observer.csv` | 逻辑核、磁盘和网卡，以及记录器本身的采样耗时 |

以下是示意行，从 `frames.csv` 选取四列：

```csv
time,session_seconds,game_pid,ms_between_presents
2026-12-01T11:51:46.088+08:00,768.49,1234,2090.3
```

`time` 是这一帧的本地时间，`session_seconds` 是距录制开始的秒数，`game_pid` 是目标进程 PID，`ms_between_presents` 是同一交换链两次提交之间的毫秒数。进程 CPU 的单核口径可超过 100%。网卡数据覆盖整个接口，进程 I/O 同时可能包含文件、网络与设备。

## 原理与设计

```mermaid
flowchart LR
    A["PresentMon / Windows ETW"] --> D["按会话时间对齐"]
    B["Windows PDH / 温度与显卡传感器"] --> D
    C["Windows 错误事件 / 游戏日志"] --> E["离线诊断"]
    D --> F["原始 CSV 与标记"]
    F --> E
    E --> G["结论卡片、时间轴与 ZIP"]
```

- **卡顿规则**。实时自动标记要求帧间隔至少 45 ms，且达到近期中位数的 2.5 倍。离线报告另统计至少 100 ms 的间隔，选最严重的五次展示证据。持续掉帧要求同一交换链连续三次有效采样都比此前五次的中位数低至少 30%。
- **采样周期**。PresentMon 通过 ETW 逐帧采集。整机硬件约每秒采样，CPU 温度约两秒更新，进程和设备约每 1.5 秒批量采样。磁盘和网卡来自 Windows PDH 的 PhysicalDisk 和 Network Interface 计数器。
- **采样取舍**。进程记录按指标保留过门槛的前 8 名，目标及突增进程始终写入，入选进程仍可见时至少保留 10 批。全部可见进程参与突增检测。秒级采样可能漏掉更短的资源变化。

### 真实案例

一局塔科夫在 **11:51:44** 出现了 **2.09 秒**的帧间隔。卡顿窗口内每秒磁盘读入内存页最高约 3,626，而此前对照窗口最多约 171。一个后台进程的最高 CPU 和 I/O 采样在卡顿结束后出现。可以据此确认卡顿附近发生过调页突增，但还需要结合当时是否加载、切屏或结算来判断触发原因。

另一次 **16:32** 的闪退里，NVIDIA 驱动先记录了事件 153，Unity 随后报告 D3D11 设备丢失，转储确认游戏写入空地址后崩溃。可以确认图形设备丢失到游戏闪退的顺序，设备为什么会丢失仍待查证。

## 从源码构建

Windows x64、WinForms、.NET Framework 自带的 C# 5 编译器。默认输出到 `dist`。

```powershell
.\Build.ps1
.\Build.ps1 -FetchPresentMon
# 或提供已有的官方 PresentMon 可执行文件
.\Build.ps1 -PresentMonPath 'C:\path\to\PresentMon-2.6.0-x64.exe'
.\dist\TarkovMonitor.exe --self-test .\dist\qa
```

已录制的目录可用 `--diagnose <录制目录> <输出文件>` 重新分析。自测结果写入指定目录的 `result.txt`。

[PresentMon 2.6.0 官方发布](https://github.com/GameTechDev/PresentMon/releases/tag/v2.6.0) · [PresentMon 许可证](PresentMon-LICENSE.txt)
