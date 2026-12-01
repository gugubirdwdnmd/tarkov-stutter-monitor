# Program Performance Diagnostics

[简体中文](README.md) · [Download for Windows x64](https://github.com/gugubirdwdnmd/tarkov-stutter-monitor/releases/latest)

A Windows recorder for investigating stutter, sustained FPS drops, crashes, and hangs in games and desktop apps. The report connects event timestamps with frame intervals, resource pressure, and nearby process activity.

1. Extract the entire release ZIP and run `TarkovMonitor.exe`. Elevate from the app to enable PresentMon frame capture.
2. Select the running app and start recording. Press `Ctrl+Alt+F9` to mark a hitch you noticed.
3. Stop recording and open the report. Select a category card to filter the timeline, then select an event to see its evidence.

The ZIP contains the event summary and raw CSV files. Reports can include process names and device metrics. The recorder stores them locally. Escape from Tarkov has additional game-log and Unity crash analysis. For other apps, internal errors may require their own logs.

Build on Windows x64 with `.\Build.ps1 -FetchPresentMon`. The project uses .NET Framework, WinForms, and C# 5. See the [Chinese documentation](README.md) for screenshots, sampling details, and case studies.
