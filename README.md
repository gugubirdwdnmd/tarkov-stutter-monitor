# 塔科夫卡顿记录器 1.2 源码

这是 Windows x64 WinForms 程序，使用 .NET Framework。

- `TarkovMonitor.cs` 是程序入口和窗口。
- `TarkovGameWatch.cs` 负责游戏启动和退出判定。
- `TarkovProcessAudit.cs` 负责进程、逻辑核、磁盘和网卡采样。
- `TarkovMetrics.cs` 负责录制会话和逐帧数据。
- `TarkovProSensors.cs` 负责温度、频率和功耗传感器。
- `TarkovStutterWindow.cs` 汇总卡顿前后的指标。

从解压后的目录运行以下命令。默认在 `dist` 输出 `TarkovMonitor.exe`。

```powershell
.\Build.ps1
```

逐帧采集依赖 Intel PresentMon 2.6.0 x64。可以从已经下载的 1.2 运行包中取出官方 EXE，或让脚本下载并校验官方发行文件。

```powershell
.\Build.ps1 -PresentMonPath 'C:\path\to\PresentMon-2.6.0-x64.exe'
# 或者
.\Build.ps1 -FetchPresentMon
```

运行前确认 `PresentMon-2.6.0-x64.exe` 与编译出的 EXE 在同一个文件夹。点击程序内的「管理员模式」以启用自动录制和逐帧采集。NVIDIA 指标由显卡驱动附带的 `nvidia-smi` 提供。

[PresentMon v2.6.0 上游源码](https://github.com/GameTechDev/PresentMon/tree/v2.6.0) · [官方发行包](https://github.com/GameTechDev/PresentMon/releases/tag/v2.6.0) · [许可证](PresentMon-LICENSE.txt)

## 进程采样和报告空间

`process_samples.csv` 按 CPU、I/O、GPU、私有提交和页面错误分别保留过门槛的前 8 个进程，合并后去重。游戏与出现突增的进程始终写入。入选后只要仍可见，就至少连续写 10 批（含入选当批）。所有可见进程仍参与突增检测，可结合 `process_index.csv` 和 `process_spikes.csv` 阅读。具体门槛和规则版本写在 `report.txt`。窗口显示报告目录的大小快照，原始文件与 ZIP 仍由用户管理。
## 崩溃与卡顿诊断

录制结束后的 ZIP 包含 `diagnostics.txt`。窗口中的「查看诊断」可重新分析最新一次已停止的录制，补入稍晚写到 Windows 的错误事件。命令行也可用 `--diagnose <录制目录> <输出文件>` 回查单独的录制。

诊断对齐主要交换链的长帧、秒级硬件样本、Steam 版战局阶段、Windows 错误事件和 Unity 崩溃记录。转储只提取异常类型和地址。遇到应用崩溃时，还会对照近七天的模块签名及相邻驱动事件。报告末尾列出缺失证据，硬件采样用于提供时间关联。
