# 余迹 Afterglow

面向 Windows 11 x64 的后台活动监测工具。当前的 0.3.2 免安装实测版可以对比关窗和从托盘退出后的表现，并识别长时间低速发送、追踪退出后的残留进程、在实测中试运行专属规则。使用「应用活动」查找应用，点「开始实测」。按需开启流量核验，结束后临时助手退出。0.3.2 的临时助手自带 .NET 运行时，修复了 0.3.0／0.3.1 从资源管理器启动时流量核验助手找不到运行时而失败的问题。

- [0.3.2 实测版使用指南](docs/Lab-0.3.2.md) 介绍长时间低速提醒、残留追踪、规则试运行、随包助手和完全退出。
- [0.3.2 验证方法](docs/Validation-0.3.2.md) 说明助手启动修复、回归验证与待实测范围。
- [0.3.1 实测版](docs/Lab-0.3.1.md) 与 [0.3.0 实测版](docs/Lab-0.3.0.md) 保留历史版本说明；两者的临时助手依赖外部 .NET 10 x64 环境，请使用 0.3.2。
- [0.3.0 验证方法](docs/Validation-0.3.0.md) 保留百度网盘真实客户端对照与统计边界。

- [使用指南](docs/UserGuide.md) 介绍免安装观察版、安装测试版和数据清理。
- [免安装版 0.2.0 验证记录](docs/Preview-0.2.0.md) 和 [0.1.0 验证记录](docs/Validation.md) 区分本机实测、模拟测试和待验证部分。
- [应用识别](docs/Core.md) 与 [网络采集](docs/Network.md) 介绍信号、权限和盲区。
- [手动操作](docs/Actions.md) 与 [AI 规则](docs/Advisor.md) 介绍确认和恢复方式。
- [关窗后上传提醒样例](examples/after-close.json) 可在指定应用的规则编辑器中导入试跑。

## 从源码构建

使用 Windows 11 x64、PowerShell 7 和 .NET 10 SDK。本次构建使用 10.0.405。首次还原需 NuGet 源，SDK 自带 WPF 目标。项目根目录如果已有 work\dotnet\dotnet.exe，构建脚本会优先使用该本地 SDK。源代码压缩包不包含工具链、构建缓存或实际用户数据。

```powershell
# 构建与常规测试
.\build.ps1

# 生成 0.3.2 实测版并检查打包后的界面和后台运行
.\build.ps1 -Lab
.\tests\CheckPackages.ps1 -Lab -Smoke

# 同时生成旧版免安装观察版和安装测试版
.\build.ps1 -Preview -Package -Iscc 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'

# 校验免安装 ZIP 与安装版暂存目录，含约 72 秒托盘观察
.\tests\CheckPackages.ps1 -Smoke
# 仅检查重新打包的免安装版
.\tests\CheckPackages.ps1 -PreviewOnly -Smoke
```

安装包使用 Inno Setup 6.7.3，按实际位置设置 -Iscc。生成 0.3.2 免安装版可以使用 .\build.ps1 -Lab，无需 Inno Setup。项目本机已准备好 work\nuget 离线源及 work\inno\tools\ISCC.exe 时，可直接执行 .\build.ps1 -Offline -Package -Preview。生成物在 dist 目录。构建脚本不会执行安装程序。常规测试会使用临时 SQLite 库、本机回环模拟端点和屏幕外窗口。

## 代码结构

| 路径 | 作用 |
|---|---|
| src/Afterglow | WPF 窗口、系统托盘、提示、设置、事件分析与规则预览 |
| src/Core | 应用识别、进程和窗口采样、系统清单、持续占用与反复启动判断 |
| src/Shared、src/Agent | 客户端、服务身份检查、本地管道、ETW 采集与聚合 |
| src/Probe | 免安装实测版临时助手，单向管道、进程身份核对与退出清理 |
| src/Rules | SQLite 账单与历史、提醒判断、单应用时间线、导出、版本匹配、AI 报告与校验 |
| src/Actions、src/Limiter | 进程复核、启动项备份和恢复、独立提权限网助手 |
| tests | 7 组常规测试、回环收发样本、实测与离线回放、打包校验脚本 |
| installer、licenses | 安装与卸载脚本、依赖许可与声明 |

桌面端常规采集间隔约三秒。账单按分钟写入本机，约每 30 秒提交一批，正常退出时刷新。突然断电或崩溃可能损失未提交的末段。当前上传规则用路径、大小、文件时间与版本元数据生成适用范围标记，仅用于匹配提示条件。任何操作均需另外复核进程实例和权限。

## 附加验证

```powershell
# 仅在 SDK 随项目存放时执行下一行
. .\env.ps1
dotnet run --project tests/CoreTests -c Release -- --probe --perf
dotnet run --project tests/AdvisorTests -c Release -- --full-timeout
dotnet run --project tests/DesktopTests -c Release -- --smoke
dotnet run --project tests/TrafficFixture -c Release -- --observe
```

回环样本独立于解决方案，见 [本机流量样本](tests/TrafficFixture/README.md)。界面测试截图在 work\previews，使用合成数据。构建环境与开发实测临时记录在 work 中，可能包含本机应用名，请勿将整个工作目录对外分享。0.3.0 临时助手曾在开发环境中完成一次完整的授权、采样与正常退出对照；0.3.1 的规则和界面只做了合成与离线验证，且后来发现其随包助手的运行时依赖问题。0.3.2 已修复助手随包运行和停止清理，最终包助手通过了用户确认 UAC 的一次真实只读自检与正常退出；界面点击路径和真实应用对照仍待重新试用。安装版服务、升级卸载、异常断电和真实限网仍需在专用隔离环境验收。

## 许可

除 `licenses/` 中列明的第三方组件外，本项目原创源代码与文档以 [MIT License](LICENSE) 发布。
