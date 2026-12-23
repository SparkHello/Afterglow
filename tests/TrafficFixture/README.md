# 本机回环流量样本

从仓库根目录运行，使用 .NET 10。无需提升权限、启动服务或启用 ETW。

```powershell
. .\env.ps1
dotnet restore tests/TrafficFixture/TrafficFixture.csproj --source work/nuget
dotnet run --project tests/TrafficFixture/TrafficFixture.csproj -c Release --no-restore
dotnet run --project tests/TrafficFixture/TrafficFixture.csproj -c Release --no-build -- --observe
```

同一测试进程创建两端套接字，仅绑定 127.0.0.1 或 ::1 的系统分配临时端口。收发双方互相核验端点。只接受可选的 --observe 参数，不能指定其他目标地址、端口、协议或文件。

每个协议与地址组合发送 1024 个 1024 字节的合成数据块，逐块比对接收内容。标准运行直接完成。观察模式开始等待 4 秒，每组约持续 4 秒，结束后等待 5 秒，便于后续对照对应 PID 的回环统计。若系统禁用 IPv6，应明确记录对应失败项。成功退出码为 0，通信失败为 1，参数不合法为 2。

## 本机自测

2026-12-22 在 Windows 11 x64 上完成 Release 构建，普通模式和观察模式均通过。IPv4 TCP、IPv4 UDP、IPv6 TCP、IPv6 UDP 四组均为发送 1,048,576 字节，实际接收 1,048,576 字节。每轮合计发送和接收各 4,194,304 字节，全部数据块逐字节一致。

这些数值是应用层有效载荷。后续接入流量监测时应核对回环活动是否独立列示、有没有被算为公网上传。此样本不覆盖互联网、局域网、代理或 ETW 实测。
