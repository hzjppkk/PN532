# PN532

面向 **PCR532**、**LongYan_V1.0** 及标准开源 **PN532 / Chameleon** 设备的纯 C# .NET 11 全离线兼容升级工具，集成 Win32 高速串口、Windows 原生 BLE 蓝牙直连（含空闲保活）、多核并行离线解卡与变色龙管理。

## 目录结构

| 目录 | 说明 |
|---|---|
| [src](src/) | 纯 C# .NET 11 源码（Core、Contracts、Platform、Reader/Chameleon 模块、Presentation、WPF 界面与桌面宿主） |
| [tests](tests/) | 单元测试与分层架构守护测试 |
| [docs](docs/) | 工程文档：见下表 |
| `third-party/` | 参考资料与上游对照仓库（不参与构建） |

## 文档

- [架构与兼容性升级方案](docs/architecture.md)
- [传输与设备协议兼容说明](docs/protocols.md)
- [功能清单](docs/features.md)

## 构建与运行

需要 .NET SDK 11.0（Windows 10/11）：

```powershell
dotnet build PN532.slnx
dotnet test tests/PN532.Tests/PN532.Tests.csproj
dotnet run --project src/PN532.Desktop
```
