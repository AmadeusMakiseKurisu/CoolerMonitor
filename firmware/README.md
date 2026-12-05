# CoolerMonitor Firmware

ESP32 Arduino 固件（Phase 1）：5 点曲线、动态槽位、手动挡位、PWM、OLED、实体按键、NVS、二进制帧 + ACK/NAK、5 Hz `#RPM`。

完整项目说明、读取顺序、硬件与接手注意事项：

```text
../README.md
```

当前仓库标签：`v3.0.0`（对应固件行为 `v2.5 / Phase 1`），分支 `main`。

## 源码

```text
CoolerMonitorFirmware/CoolerMonitorFirmware.ino
```

## 编译/刷写

详细命令见父目录 `固件说明_增强版.md` 第 6 节。关键参数：

- Arduino core：`esp32:esp32 2.0.17`
- FQBN：`esp32:esp32:esp32`
- 刷写：COM3 / 460800 / esptool 5.7.0
- 四区：bootloader `0x1000`、partitions `0x8000`、boot_app0 `0xe000`、app `0x10000`
- 日常升级不要 `erase_flash`；会清 NVS 配置并可能需要重新配对蓝牙

PC 运行走蓝牙 COM7；刷写会复位 ESP32，PC 端会自动重连，重连前风扇可能短暂落到离线风速 30%。
