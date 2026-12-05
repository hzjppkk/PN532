# 架构与兼容性升级方案

本项目面向 **PCR532**、**LongYan_V1.0** 及标准开源 **PN532 / Chameleon（GP 与 Ultra）** 硬件，提供纯 C# .NET 11 全离线桌面端实现，无外部原生工具进程或云端接口依赖。

## 1. 兼容设备范围

| 设备类型 | 接入方式 | 协议栈 |
|---|---|---|
| 标准开源 PN532 / CH340 USB 读卡器 | Win32 串口（115200–921600 bps） | NXP PN532 HSU |
| PCR532 一体机（含变色龙 GP 角色） | Win32 串口 / Windows 原生 BLE | PN532 HSU + MCU 扩展 + Chameleon GP 文本/XMODEM |
| LongYan_V1.0 蓝牙双模设备 | Windows 原生 BLE（`0000FF00`） | PN532 HSU + Chameleon GP + 10 秒心跳保活 |
| ChameleonUltra / 超级卡 | Windows 原生 BLE（`6E400001`）/ 串口 | 二进制 LRC 帧协议 |

## 2. 分层结构

```
src/
├── PN532.Core              纯域模型：卡布局（Mini/1K/2K/4K）、CardProfile 卡种分类、Dump 编解码（BIN/MCT/EML/JSON）、值块与校验
├── PN532.Contracts         跨模块接口契约（IReaderService、IChameleonService、IUltraService、IDocumentWorkspace）
├── PN532.Platform          本地基础设施：Win32 串口、DeviceSession 并发/保活、KeyStore 与内置 677 条精选密钥、设置持久化
├── Modules/
│   ├── PN532.Modules.Reader     PN532 分部协议栈（核心/MIFARE/魔术卡/扩展）、SmartReadPipeline 6 阶段解卡管线、Nested/StaticNested/Darkside/Hardnested
│   └── PN532.Modules.Chameleon  Chameleon GP 文本/XMODEM 控制、离线 Mfkey32/64 算密、ChameleonUltra 二进制客户端与 Nordic DFU
├── PN532.Presentation      MVVM 视图模型（不引用任何 UI 框架）
├── Shells/PN532.Shell.Modern   WPF 桌面界面
└── PN532.Desktop           宿主组合根（集成 WindowsBlePorts 原生 BLE 传输层）
```

**分层约束**（由 `LayeringTests` 自动守护）：
- `Modules.*` 与 `Presentation` 不引用 WPF/WinForms。
- `Modules.*` 之间互不引用，也不引用 `Shells.*`。

## 3. 构建与测试

```powershell
dotnet build PN532.slnx
dotnet test tests/PN532.Tests/PN532.Tests.csproj
```
