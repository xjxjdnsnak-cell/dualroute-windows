# 双栈 1.4.0 验证记录

## 结论

建议保留自动诊断，暂不让公共探针自动改变整组程序的地址族。下列任务里，新版减少了旧版造成的阻断，与允许双栈回退的基线持平。没有证据表明它能加速真实应用。

[PR #5](https://github.com/xjxjdnsnak-cell/dualroute-windows/pull/5) 把 1.3 的服务测试、限时试用和监测合入 `fix/baidu-netdisk-coverage`。[PR #6](https://github.com/xjxjdnsnak-cell/dualroute-windows/pull/6) 又把 1.3.1 的界面改动合入同一分支。此次基线为合并提交 `342c275`，与 `fd4c29e` 的 Git 文件树相同。核对时默认分支 `main` 仍为 `5c53b2d`（1.1.1）。

## 可重复测试

运行 [README 中的构建与验证命令](../README.md#验证)。日志写入本机忽略目录 `bin/checks`。

- 基础测试先在旧选择器复现失败。给定 IPv4 [19 ms, 失败]、IPv6 [失败, 155 ms]，按 Any、IPv4、IPv6 三种前态，旧输出为 IPv6、IPv4、IPv6，新输出均为 Any。同一模拟会话中先给两个组件下发强制规则，再改自动并提交空规则集，断言两个旧限制均撤销。
- `--basic` 覆盖有效配对、15 ms 边界、单族、显式优先和强制、10 秒稳定条件、45 秒过期、时钟回拨、代理与换网、DNS 歧义与 TTL、延迟返回、心跳和任务失败、路径变化、失败回退及试用超时。WFP 实测仅打开和关闭空会话、解析程序标识，不安装过滤器。
- `--gui --no-input` 在独立 Windows 桌面运行，使用临时配置和窗口进程，通过应用选择、服务测试、自动建议免启用、任务标记、编辑、移除、撤销与试用确认窗口关闭。未运行真实鼠标拖放。
- `--lab` 使用内存规则会话和合成任务。另用本机回环服务检查响应完整性，不读取用户应用请求，不改系统网络。测试不需要提升权限。

### 11 个离散故障场景

| 策略 | 首次完成 | 新增中断 | 错误限制 | 复测撤销或换族 | 暂停时释放 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Windows 回退模型 | 10/11 | 0 | 0 | 0 | 0 |
| 1.3.1 自动 | 3/11 | 1 | 6 | 2 | 9 |
| 1.4.0 自动建议 | 10/11 | 0 | 0 | 0 | 0 |

[PolicyScenarios.cs](PolicyScenarios.cs) 冻结 1.3.1 自动算法。新模式和 Windows 模式走实际规则规划函数。客户端逐步骤尝试可用地址族，只有所有必要步骤都能完成且在途流未被中断才算首次完成。错误限制指原可完成的任务至少有一步被封死。新增中断指本来健康的在途流在下一次收发时被限制。模型假设应用能尝试可用备选，真实程序的回退能力各不相同。

覆盖正常双栈、有在途 IPv4 任务的双栈、两族分别故障、交叉失败、IPv6 仅握手成功、混合依赖、IPv6 心跳正常但下载依赖 IPv4、IPv6 UDP 无响应、切网、服务离线。最后一项是三组都不能恢复的负对照。测试刻意集中于误判风险，不代表日常故障分布。

旧版中，1 个中断任务在第 1 秒重试完成，2 个在第 30 秒复测后于第 31 秒完成，4 个在第 60 秒暂停后于第 61 秒完成。两次规则变化包括一次解除和一次换族，换族后的规则也在暂停时释放。三组暂停后均无模拟规则残留。这些秒数来自预设重试计划，不能用作操作系统实际恢复耗时。

### 回环试验与竞速原型

[LoopbackLab.cs](LoopbackLab.cs) 只连接本进程的 IPv4、IPv6 回环端口。按系统返回的 localhost 顺序用 .NET 双模式套接字下载，并对仅 IPv4 登录加仅 IPv6 下载的组合任务做对照。无地址限制和新版均完成 2/2，旧版候选列表限制完成 1/2。这一对照在客户端限制候选地址，没有调用 WFP。

- IPv6 TCP 握手和独立心跳均正常时，故意只返回 512/4096 字节。客户端检验完整内容并判定失败。另起一次显式 IPv4 读取才成功。UDP 丢回复时判失败，新请求可正常收发。没有推断 QUIC。
- 向首族连接注入 750 ms 等待并失败，第二族用真实回环套接字。一次对照中串行完整下载 780 ms，错峰 250 ms 后拨第二族为 266 ms，两次均校验通过，已有心跳连接保持可用。墙钟耗时随调度变化，不作为固定通过条件。
- 在另一组试验中先胜出的连接只能返回截断响应。竞速首个握手不能保护应用层任务，也不应自动重放登录或上传。

## 技术依据与下一步

1. **进程归属与实际拨号分开处理。** [Mihomo 规则](https://wiki.metacubex.one/en/config/rules/)结合进程、目标与传输协议选路。[Windows 查找实现](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/component/process/process_windows.go#L60-L98)通过本地端点定位 PID 和路径，[进程规则](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/rules/common/process.go#L30-L49)再匹配名称或路径。[DIRECT](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/adapter/outbound/direct.go#L24-L101)能为目标新建 TCP 套接字并单独处理 UDP 解析。[双栈拨号](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/component/dialer/dialer.go#L210-L349)可以并行启动两族，在指定偏好时暂存成功的备选，等待首选或回退时机并关闭败者。这里的 300 ms 计时用于回退判断，两族起拨不必相隔 300 ms。
2. **同一目标才适合竞速。** [RFC 8305 第 3–6、9 节](https://www.rfc-editor.org/rfc/rfc8305.html)讨论异步 A/AAAA、候选排序、交错尝试、取消剩余连接和网络变化。无历史时推荐的连接尝试间隔是 250 ms。TLS、HTTP 和路径 MTU 问题仍可在 TCP 成功后出现。不同公共地址之间的握手差不能替代同一目标的候选比较。
3. **保留证据的适用范围。** [Proxifier 规则](https://proxifier.com/docs/win-v4/rules.html)可以按应用、目标与端口选择直连、代理或阻断。[代理端解析](https://proxifier.com/docs/win-v4/dns.html)可能让本机看到占位地址。[ThousandEyes 端点监测](https://docs.thousandeyes.com/product-documentation/global-vantage-points/endpoint-agents)可以从实际连接派生测试。[HTTP 测试](https://docs.thousandeyes.com/product-documentation/tests/http-server-tests)区分连接、响应和内容验证，[多步骤事务](https://docs.thousandeyes.com/product-documentation/tests/web-layer-tests)可验证用户操作。双栈只拥有连接表、流量元数据、[本地缓存](https://learn.microsoft.com/en-us/windows/win32/fwp/wmi/dnsclientcimprov/msft-dnsclientcache)和用户主动测试，无法从中自动确认登录状态或下载完整性。
4. **现有 WFP 后端的边界。** [ALE 连接层](https://learn.microsoft.com/en-us/windows/win32/fwp/ale-layers)涵盖 TCP 和 UDP。当前按应用 ID 和地址族阻断的规则没有目标事务和重试语义，[重新授权](https://learn.microsoft.com/en-us/windows/win32/fwp/ale-re-authorization)还会影响在途流。事务回滚会保留上次提交的规则，失败后应关闭[动态会话](https://learn.microsoft.com/en-us/windows/win32/fwp/object-management)。[ETW 会话](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-starttracew)有单独的生命周期，不能假定进程崩溃后一起清理。

下一阶段适合试验可显式接入的连接器或本地代理。按同一目标和同一网络环境比较应用默认行为、顺序回退与错峰拨号，分别记录连接耗时、完整任务成功率、重复请求和在途连接损失。只有收益可复现且不增加中断，才值得讨论[透明重定向所需的 callout 驱动与防回环](https://learn.microsoft.com/en-us/windows-hardware/drivers/network/using-bind-or-connect-redirection)。当前版本未接管连接。

未在宿主机运行需要管理员权限的 `--wfp`、`--traffic`。真实 WFP 更新、重新授权、崩溃回收、ETW 收发归属、真实网络切换和试用撤销时延仍需隔离 Windows 环境验证。
