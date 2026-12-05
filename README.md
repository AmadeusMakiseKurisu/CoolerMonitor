# CoolerMonitor PC

Windows WPF / .NET 9 散热器控制端：AIDA64 温度采集、蓝牙 SPP、5 点曲线、动态槽位、挡位、SmartControl、时间表、噪音校准。

完整项目说明、读取顺序、硬件与接手注意事项：

```text
..\README.md
```

当前版本：`v3.0.1`，Git 分支 `main`，标签 `v3.0.1`。

## 快速构建

```bash
dotnet build CoolerMonitor.csproj -c Release
```

自包含单文件发布：

```bash
dotnet publish CoolerMonitor.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish-standalone
```

## 先看这些文件

1. `Transport/CoolerSerialClient.cs`：连接、Phase 1 帧、CRC、ACK/NAK、握手。
2. `MainWindow.xaml.cs`：界面编排、Smart、时间表、槽位同步。
3. `Models/FanCurve.cs`、`Models/FanSpec.cs`：曲线/槽位/挡位和 RPM 换算。
4. `Services/CurveLibraryStore.cs`：`profiles.json` v1→v2→v3 迁移。

运行配置在 `%AppData%\CoolerMonitor`；不要把该目录和构建产物提交进 Git。
