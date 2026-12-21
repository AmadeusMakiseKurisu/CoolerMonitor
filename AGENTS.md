# AGENTS.md

给在这个仓库里工作的 AI 助手（Claude Code、Codex、Cline、本地 Agent 等）的入口说明。
给人看的说明在 [`README.md`](README.md)（英文：[`README.en.md`](README.en.md)）。

## 这个仓库是什么

一个“PC + ESP32”双向散热控制器：Windows WPF 电脑端（读取 AIDA64 温度、经蓝牙 SPP 推给散热器）+
ESP32 固件（按 5 点温度→占空比曲线调速、驱动 OLED）。两端共用协议 v4，**必须配套**。

```
根目录           PC 端工程（CoolerMonitor.csproj + MainWindow/MainWindow.xaml.cs + Controls/ Models/ Services/ …）
firmware/        固件（CoolerMonitorFirmware/CoolerMonitorFirmware.ino）
tests/           自测（pc-selftest、schedule-selftest），引用 bin/Release 下的 CoolerMonitor.dll
docs/            固件说明、使用指南、AI 指南、发布记录、images/
```

## 先读哪份文档

| 要做什么 | 读 |
|---|---|
| 带人安装/排障、读日志 | [`docs/AI指南.md`](docs/AI指南.md) |
| 解释界面与操作 | [`docs/使用指南.md`](docs/使用指南.md)（与程序内「？」抽屉同一份） |
| 设备行为、按键、协议、优先级的权威表 | [`docs/固件说明_增强版.md`](docs/固件说明_增强版.md) |
| 版本变化与已知问题 | [`docs/发布记录.md`](docs/发布记录.md) |

## 构建与自测

```bash
dotnet build CoolerMonitor.csproj -c Release           # 必须 0 警告 0 错误
dotnet run --project tests/pc-selftest -c Release      # 打印 ALL PASS
dotnet run --project tests/pc-selftest -c Release -- gui   # 额外渲染截图到 tests/pc-selftest/bin/Release/net9.0-windows/shots/
dotnet run --project tests/schedule-selftest -c Release
```

改代码后**先构建主工程再跑自测**：自测引用 `bin/Release/net9.0-windows/CoolerMonitor.dll`，主工程没重建就是测旧 DLL。

## 硬约束

- **固件与电脑端配套**：PC 端只和本仓库固件（协议 v4）通信；不要把它说成兼容别家固件。
- **温度只来自 AIDA64**（共享内存或注册表）；不支持其他来源。
- 固件用 **ESP32 Arduino core 2.x**（实测 2.0.17）编译；不要改成 3.x。
- `firmware/CoolerMonitorFirmware/` 这个文件夹名不能改（Arduino 要求目录名等于 ino 名）。
- 仓库 `.gitattributes` 为 `* -text`：编辑已有文件时**保留它原有的换行符**（有 LF 也有 CRLF）。
- 代码风格：MV-lite，大量 code-behind；中文注释，密度与语气跟周围一致。
- 文档语言：`docs/` 与 `README.md` 用中文；`README.en.md` 是英文镜像，**两份内容要同步**。

## 不要做的事

- **不要**在代码、文档、截图、提交信息里出现：作者真实姓名/邮箱、设备 MAC、具体 COM 口号、用户名路径、本机盘符路径。
- **不要**改动 git 身份（仓库本地已配置公开 noreply 身份，不要用 `--author` 覆盖，也不要删本地 `user.*`）。
- **不要**提交 `bin/`、`obj/`、`publish*/`、`*.pdb` 或固件编译产物（已在 `.gitignore`）。
- **不要**建议用户 `erase_flash`、删除 `%AppData%\CoolerMonitor\` 或重装系统蓝牙栈来解决连接问题。
- **握手超时**不要断言是固件问题（蓝牙首包丢失也会这样）。

## 改了界面文案之后

`docs/使用指南.md` 里的按钮/徽标名与程序界面逐字对应，而且它作为资源编进 exe，由「？」抽屉渲染。
改界面文案时同步改这份指南，并跑 `gui` 路径确认章节定位、图片解析和抽屉断言仍然通过。
