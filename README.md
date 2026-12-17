# 双栈 · DualRoute

双栈是一个 Windows 10/11 x64 便携工具，可以给不同应用分别设置 IPv4 和 IPv6 策略。

1. 点「添加应用」，按软件名称、图标或窗口标题选择。也可以把「拖到窗口」的准星拖到桌面上的目标窗口。
2. 在右侧确认这条规则会匹配的程序文件，再选择自动择优、IPv4 优先、IPv6 优先、仅 IPv4、仅 IPv6 或跟随 Windows。
3. 点「启用规则」并确认管理员权限。让目标应用重新连接，可以在列表里查看两种协议的已连接 TCP 数。

自动策略每 30 秒探测公开地址的 TCP 握手，综合连通数和握手耗时选择地址族。自动择优和优先策略在等待首次探测或两种协议均探测失败时跟随 Windows。需要始终限定一种协议时，请选「仅 IPv4」或「仅 IPv6」。

启用或切换规则后，Windows 会在已建立的出站连接下一次收发数据时复查它。与当前规则冲突的传输会被阻止，目标应用可能需要重新连接。列表每 3 秒统计一次 TCP 连接数，包含空闲和入站连接，排除本机回环。目标只提供另一种协议时，连接可能失败。暂停或退出会撤销临时规则。应用策略保存在 `%LOCALAPPDATA%\DualRoute\profiles.xml`。

## 构建

在装有 .NET Framework 4.8 或更新版本的 x64 Windows 上，从仓库目录运行以下 PowerShell 命令。生成的便携程序位于 `bin\DualRoute.exe`。

```powershell
.\build.ps1
```

## 验证

```powershell
.\build.ps1 -Smoke
.\bin\DualRoute.Smoke.exe --basic
.\bin\DualRoute.Smoke.exe --gui
```

`--basic` 检查策略、旧配置读取、多进程归组和 TCP 计数。`--gui` 需要交互式 Windows 桌面，会临时打开测试窗口并移动鼠标，验证拖放、添加、编辑与移除。

改动涉及 Windows 过滤规则时，可以用管理员 PowerShell 运行 `bin\DualRoute.Smoke.exe --wfp`。它会用临时测试程序验证规则隔离、地址族切换和撤销。
