# 余迹 0.3.2 · 验证记录

适用于 Windows 11 x64 免安装实测版。本版修复 0.3.0／0.3.1 的临时流量助手在资源管理器启动路径下缺少 .NET 运行时的问题，并修复停止时助手可能与读取端互等而留下进程的问题。其余功能沿用 0.3.1：长时间低速发送、退出后残留追踪、实测内专属规则试运行。

## 问题与根因

2026 年 12 月 24 日 16:54 和 19:06 的两轮 0.3.0／0.3.1 实测中，UAC 确认后出现了 `Afterglow.Probe.exe` 进程，但实测阶段始终没有流量轮次，界面仍显示未连接应用流量，也没有提醒。

- Windows 应用程序日志在 16:54:52 和 19:06:59 两次记录 `.NET Runtime` 事件 1023：`Afterglow.Probe.exe` 需要 `Microsoft.NETCore.App 10.0.0 (x64)`，但 `.NET location` 显示为解压包目录，并给出“No frameworks were found”。
- 当时的免安装包中，主程序是自包含程序，临时助手 Afterglow.Probe.exe 却只有约 0.3 MB、以框架依赖方式发布。主程序自带运行时时会把助手的运行时查找位置带到自己的程序目录；那里没有 `shared\Microsoft.NETCore.App`，助手因此停在运行时报错宿主中，既不连接管道，也不创建 ETW 会话。
- 现场核查：0.3.0 的旧助手进程从 16:54:52 一直留到 18:50 以后，即使父程序已在两小时上限后退出；0.3.1 的新助手也在 19:06:59 留下。两份进程均没有对应的 `Afterglow.Network.Trial` ETW 会话，也没有残留命名管道。两个卡住的旧助手进程已在本轮修复过程中终止（PID 2316、7112）。
- 复现：把旧 0.3.1 包的 `DOTNET_ROOT`／`DOTNET_ROOT_X64` 指向该包目录后，直接启动旧 `Afterglow.Probe.exe`，5 秒内不退出，并再次写入同一条 1023 事件。把同一环境交给 0.3.2 的自包含助手，未再出现运行时事件。

## 修复内容

1. **随包助手**：`src/Probe/Probe.csproj` 在指定 RID 时改为自包含；`build.ps1 -Lab` 以 `--self-contained true` 发布。0.3.2 的 `Afterglow.Probe.exe` 约 73.7 MB，自带 .NET 运行时，不依赖系统安装的 .NET 10，也不受父进程 `DOTNET_ROOT` 影响。
2. **停止顺序**：`TrialFeed.RunAsync` 在进入停止等待前先关闭自己的命名管道服务端，使助手看到读取端断开并正常退出；如果 9 秒内仍未退出，则结束本次启动并校验过的那一个助手进程。停止重试不再默认留下进程；失败信息会带上可取得的退出码。
3. **打包回归**：`tests/CheckPackages.ps1 -Lab` 解压最终 ZIP 后，把 `DOTNET_ROOT`／`DOTNET_ROOT_X64` 强制指向解压目录，直接启动随包 `Afterglow.Probe.exe`（无参数），要求 15 秒内以用法错误码 11 退出。旧框架依赖助手会卡在运行时错误宿主，因此该检查会失败；0.3.2 通过。
4. **版本与文档**：实测版版本升为 0.3.2；0.3.0／0.3.1 文档已标注历史问题；`build.ps1` 与 `CheckPackages.ps1` 使用 0.3.2 文件名，不覆盖旧包。

## 自动化结果

使用项目内 SDK 10.0.405，以 `-Offline -Lab` 构建 Release，0 警告、0 错误。

| 测试组 | 结果 |
|---|---:|
| NetworkTests | 32 项 |
| CoreTests | 38 项 |
| RulesTests | 63 项 |
| ActionsTests | 41 项 |
| AdvisorTests | 31 项 |
| FieldTests | 61 项 |
| DesktopTests | 33 个界面状态，全部通过 |

- 0.3.1 新增逻辑（长时间低速、残留、规则试运行）的合成与离线用例在本版继续通过，详见 [0.3.1 验证记录](Validation-0.3.1.md) 中的用例说明；该页的测试结论仍成立，打包结论已由本页取代。
- 打包检查 `tests\CheckPackages.ps1 -Lab -Smoke` 通过：解压后逐项比对暂存目录哈希，文件版本 `0.3.2` 校验通过；没有混入 `.pdb`、日志、SQLite 或设置文件；上面的自包含助手回归通过。
- 解压后的桌面程序集通过 33 个界面状态。重新加载已发布程序后运行 60 秒托盘冒烟：35 个应用，关闭主窗口后继续采样 36 次、观察到 18 次连续趋势样本；测试进程平均 CPU 占整机约 0.025%，工作集约 131.2–136.5 MiB；随后正常退出。冒烟未启用提权采集，因此该数字不包含流量助手的开销。

## 真实 UAC 只读核验

用户确认 UAC 后，使用 0.3.2 构建的测试驱动 `Afterglow.FieldRun.exe` 和**最终打包的同一份** `Afterglow.Probe.exe` 进行了一次 36.7 秒的只读核验。目标为未运行的 `notepad.exe`，因此本轮不评价目标应用字节归属，只核验助手启动、自检、流量帧和停止清理。

- 19:24:09 启动助手；UAC 确认后助手连接并开始自检。
- 自检结果：TCP 2,097,152 B、UDP 262,144 B；`流量自检通过`，`verified=true`。
- ETW 会话 `Afterglow.Network.Trial` 在运行期间存在；实测阶段共 12 个样本，其中连接前的 4 个没有流量帧，连接后收到 8 个完整流量帧（`FlowSamples=8`，`partialSamples=0`）。整机网卡计数在走，说明读取端和助手在持续通信。
- 19:24:39 写入 `Finish` 后测试驱动调用停止流程；`finished.json` 记录 `health.message="已停止应用流量"`、`exitCode=0`、`errors=0`。
- 停止后立即核查：`Afterglow.Probe.exe` 进程为 0、`Afterglow.Network.Trial` 会话不存在、19:24 之后没有新的 `.NET Runtime` 1023 事件。
- 目标记事本未运行，应用归属流量为 0 属于预期；这不代替真实应用的下载／上传对照。当前 0.3.1 界面仍在运行，本轮没有替换或关闭它，也没有修改系统设置、目标程序或已有数据目录。

## 交付与边界

- 产物：`dist\Afterglow-Lab-0.3.2-x64.zip`，135,782,906 字节，SHA-256 `A9E5CF04C4A583C4AEB0ADE8EEE2955E394D26A0B05A3157091B538089FA61DC`。包内 `Afterglow.Probe.exe` 的 SHA-256 为 `73B91578518830969EF5C60B62F6C68AC8985539EE441DFD66DF307F2DBA053E`，与上面真实 UAC 核验使用的助手完全相同。
- 0.3.2 修复的是**助手的运行时依赖与停止清理**。它没有改变 0.3.1 的长窗口阈值、残留判定或规则试运行语义。
- 真实应用 UI 启动路径尚未由用户从 0.3.2 窗口重新点击验证；FieldRun 核验使用同一 `TrialFeed`、同一协议和同一随包助手，但不等同于完整界面点击。建议退出旧版后打开 0.3.2，实际点击一次「核验流量」。
- 长时间低速识别、残留追踪、规则试运行仍未经真实应用对照；0.3.0 的百度网盘实机结果不能直接当作这些新增判断的精度证据。安装版、升级卸载、异常断电、限网和长期运行仍未验收，也未做代码签名。

## 复现

```powershell
. .\env.ps1
.\build.ps1 -Offline -Lab
.\tests\CheckPackages.ps1 -Lab -Smoke

dotnet run --no-build --project tests\RulesTests -c Release
dotnet run --no-build --project tests\FieldTests -c Release
dotnet run --no-build --project tests\DesktopTests -c Release
```

只读 UAC 核验可使用构建产出的 `work\runner-…\Afterglow.FieldRun.exe`，传入一个目标路径、新的结果目录和 `--collect-once`；在结果目录写入 `marker.txt` 内容 `Finish` 即可开始停止流程。助手只能在用户本人确认 UAC 后启动。
