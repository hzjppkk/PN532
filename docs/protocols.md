# 传输与设备协议兼容说明

## 1. 串口与 Windows 原生 BLE 传输

- **高速串口切换**：默认 `115200` bps 握手，支持切换 `230400`、`460800`、`921600` bps。发送 `SetSerialBaudRate (0x10)` 收到 `D5 11` 后，在旧速率下发送主机 ACK（`00 00 FF 00 FF 00`），断开重连新速率并重新初始化验证。
- **Windows 原生 BLE GATT**（`WindowsBlePorts`）：
  - `0000FF00-0000-1000-8000-00805F9B34FB`（写 `0000FF02` / 通知 `0000FF01`）：用于 `LongYan_V1.0` 等透明串口蓝牙设备。
  - `6E400001-B5A3-F393-E0A9-E50E24DCCA9E`（写 `6E400002` / 通知 `6E400003`）：Nordic UART Service，用于 ChameleonUltra 及同类硬件。
  - 写入按 BLE 默认 20 字节分包，枚举格式为 `BLE:<设备名> [<12位MAC>]`。
- **空闲保活**：连接 `BLE:` 设备后，`DeviceSession` 每 10 秒在空闲窗口自动发送一次轻量心跳（读卡器发 `0x02`、变色龙发 `SETTING?`），防止电池设备自动断电休眠。

## 2. PN532 与扩展指令（TFI `0xD4`）

| 能力 | 指令 / 机制 | 兼容设备 |
|---|---|---|
| 基础寻卡与读写 | `InListPassiveTarget (0x4A)`、`InDataExchange (0x40)`、`InCommunicateThru (0x42)` | 全部 PN532 |
| Gen1a 后门 | 关 CRC/奇偶校验，发送 `HALT` → 7 位 `0x40` → 8 位 `0x43` | 后门 UID 卡 |
| FUID 解锁 | 关 CRC/奇偶校验，发送 `HALT` → 7 位 `0x20` → 8 位 `0x23` | FUID 卡 |
| UFUID 锁定 | Gen1a 解锁后发送 `E1 00 E1 EE` 与 `85 ... 08 18 47` | UFUID 卡 |
| GDM 魔术卡 | `0x80`/`0x81` Crypto1 认证，`0xA8` 加密写块 | GDM 卡 |
| 复旦微 FM11RF08S 后门 | `0x64`/`0x65` 后门认证（内置 `A396EFA4E24F`、`A31667A8CEC1`、`518B3354E760`）+ Crypto1 加密读块 | FM11RF08S |
| 125kHz 低频 ID / HID | `0xAC` 读 ID、`0xB2` 写 ID、`0xAD` 读 HID、`0xAB` 写 HID | 双频 PCR532 / LongYan |
| 射频低功耗 | `RFConfiguration (0x32 01 00)` 关场 + `PowerDown (0x16 FF 00)` | 全部 PN532 |
| M1 值块原生指令 | `Decrement (0xC0)` / `Increment (0xC1)` / `Restore (0xC2)` + `Transfer (0xB0)` | 全部 PN532 |
| NTAG 高级指令 | `GET_VERSION (0x60)`、`READ_SIG (0x3C)`、密码/PACK/AUTH0 配置写页 | NTAG213/215/216 |
| PN532 模拟卡目标 | `TgInitAsTarget (0x8C)`、`TgGetData (0x86)`、`TgSetData (0x8E)` | 全部 PN532 |
| 板载 MCU 批量验密 | `A5 5A A5 11` 握手探测，`0xC0` 装密、`0xC1` 批量验密 | 带 MCU 的 PCR532 |

## 3. 变色龙 GP 与 ChameleonUltra 协议

- **GP 文本与 XMODEM**：连接 `BLE:` 变色龙前自动发送 `HELP` 清空缓冲，再以 `PCRPANDA?` 握手；支持 `SETTING=`、`GROUPS=`、`SAKMODE=`、`UIDMODE=`、`CONFIG=`、`UID=`、`CLEAR`、`STORE`、`IDENTIFY`、`RSSI?`、`RESET`、`RBUTTON=` 与任意 AT 指令。
- **33 字节侦测帧与离线 Mfkey32/64**：`PCRDETECTION?` 下载的 33 字节记录（含 `AuthType`、`BlockNumber`、`Nt`、`NrEnc`、`ArEnc`）由本地 `Crapto1Sharp` 直接恢复 48 位密钥并自动入库，另支持单组双向认证的 `RecoverKey64`；Hardnested 支持奇偶和属性与首字节比特翻转偏差分析及并行离线过滤，Darkside 支持多帧离线交集求解。
- **ChameleonUltra 二进制 LRC 帧**：`0x11 0xEF` 帧头 + 命令/状态/长度 + LRC2 头部校验 + 负载 + LRC3 整帧校验，覆盖版本（1000）、芯片 ID（1011）、活动槽位（1003/1018）、分组（1038/1039）、槽位昵称（1007/1008/1021）、灯效（1015/1016）、按键短/长按（1026-1029）、保存/重置/清空 FDS/进 Bootloader（1010/1013/1014/1020）、电量（1025）、MF1 模拟块（4000/4008）与 125K EM410x ID（5000/5001）。
- **Nordic Secure DFU**：支持 SLIP 编码与 `Select` / `Create` / `SetPrn` / `WriteData` / `CalcChecksum`（IEEE CRC32）/ `Execute` 固件与 Init 包传输。
