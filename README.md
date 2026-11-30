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
