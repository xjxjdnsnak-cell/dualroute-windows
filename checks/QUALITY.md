# DualRoute 1.5.0 质量与费用验证

**有条件采用显式下载。暂缓透明代理和驱动。** 适合反复下载、服务可标注、两条路径的质量差异持续存在的用户。一次性小文件、未知用途或依赖登录态的业务，保留原客户端更合适。第三方应用的自动模式仍只给建议。

## 路线取舍

- [WinHTTP 快速回退](https://learn.microsoft.com/en-us/windows/win32/winhttp/option-flags#winhttp_option_ipv6_fast_fallback)启用后可对首个 IPv6 尝试给 300 ms，然后用普通超时尝试 IPv4，必要时重试 IPv6。不同程序可以有不同实现。[双栈套接字](https://learn.microsoft.com/en-us/windows/win32/winsock/dual-stack-sockets)本身不负责选择业务服务器。本实验保留 WinHTTP 的默认地址策略，没有主动开关该选项。
- [Chromium 159 的特性定义](https://github.com/chromium/chromium/blob/159.0.8154.108/net/base/features.cc#L114-L161)区分 V2、V3 与构建环境。[连接任务](https://github.com/chromium/chromium/blob/main/net/socket/tcp_connect_job.cc#L459-L515)还有基于历史时延的路径。[Edge 137 起的 V3 策略](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-policies/happyeyeballsv3enabled)涉及地址族和 HTTP 协议竞速。不能用一个固定等待时间代表所有浏览器。没有实测浏览器、连接池或 HTTP/3 页面加载。
- [libcurl 默认间隔](https://curl.se/libcurl/c/CURLOPT_HAPPY_EYEBALLS_TIMEOUT_MS.html)为 200 ms，[地址候选实现](https://github.com/curl/curl/blob/curl-8_21_0/lib/cf-ip-happy.c#L420-L445)会推进后续尝试。首个连接已成功时，后续路径 MTU、TLS、限速或响应错误仍可能影响任务，见 [RFC 8305 第九节](https://www.rfc-editor.org/rfc/rfc8305.html#section-9)。本轮同时使用真实 WinHTTP 和独立 curl 作为对照。
- [Mihomo 进程规则](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/rules/common/process.go#L30-L49)匹配流量，[DIRECT](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/adapter/outbound/direct.go#L24-L101)拥有新出站套接字，[地址族拨号](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/component/dialer/dialer.go#L210-L349)可控制候选。DualRoute 现有 [WFP ALE](https://learn.microsoft.com/en-us/windows/win32/fwp/ale-layers) 规则只知道应用路径和地址族，不能决定下一次 HTTPS 请求用途。[重新授权](https://learn.microsoft.com/en-us/windows/win32/fwp/ale-re-authorization)可能影响在途连接，[动态会话](https://learn.microsoft.com/en-us/windows/win32/fwp/object-management)也无法跨崩溃提供持续保护。
- [Proxifier 的目标规则](https://proxifier.com/docs/win-v4/rules.html)可区分程序和端口，但[远端解析](https://proxifier.com/docs/win-v4/dns.html)会改变本地可见的目标。即使能看到 CONNECT 的主机名，也无法区分同域加密连接中的认证与视频。共享 CDN、复用连接和代理出口都使猜测式 IPv4 白名单有计费风险。当前只接受用户明确交给下载器的单笔任务。
- [ThousandEyes HTTP 测试](https://docs.thousandeyes.com/product-documentation/tests/http-server-tests)和[事务测试](https://docs.thousandeyes.com/product-documentation/tests/web-layer-tests)分层验证服务。双栈能核对自己接收的文件。对第三方应用，只能给出 TCP、DNS、ETW 和用户主动报告的结果，不能从心跳推断登录或支付完成。

## 证据如何使用

1. 智能下载使用系统 curl 的连接、TLS、首字节时间。连接时间扣除 curl 内部解析阶段，TLS 扣除 TCP 时间。首字节从 curl 开始算。外层计时覆盖环境检查、解析、子进程、传输、校验和保存。有效速度是成功文件字节数除以该时间。文件长度约每 50 ms 采样，进度停顿受缓存和磁盘影响。未取到的握手指标显示未知。
2. 以主机、端口、人工服务标签和大小档（128 KiB、4 MiB 两个分界）隔离。每族最多 7 个样本，有效期 10 分钟。网络和代理特征、地址候选集合、客户端文件时间或大小变化会使相应证据过期。同地址背后的 CDN 更换、应用内代理或切换到相同网络配置仍可能漏检。环境未知时性能模式恢复客户端默认，经济模式不启用付费回退。
3. 成功要求 HTTP 200、完整长度、正常结束和用户提供的可选摘要。只采纳部分可归属的连接、超时、截断、收发失败和 HTTP 5xx，排除取消、4xx、摘要不符及证书异常等不宜归因的结果。界面样本分母只含可用证据。实验完成率另按全部任务计算。
4. 每族至少 3 个样本。完成率差达 25 个百分点先选较可靠的一族。均至少 80% 完成时，以成功任务中位速度比较，首次优势须超过 20%，反转须超过 40%。最近失败或完成率低于 60% 的候选不强制。只有明确授权才用请求补样，连续选中成功 12 次后可用下一笔复核。没有补样或自然出现的另一族样本时可能一直沿用默认。阈值是保守启发式，未校准为统计置信区间。
5. 独立的严格、经济约束先于性能。经济模式的连续尝试数在预留正文时累计，取消、4xx、摘要不符也不能绕开复核。直接下载拒绝旧版 [curl 文件上限](https://curl.se/libcurl/c/CURLOPT_MAXFILESIZE_LARGE.html#History)实现。指定地址时按族过滤 [resolve 候选](https://curl.se/docs/manpage.html#--resolve)，避免候选覆盖地址族开关。不跟随跳转，连接前失败的受控换族仅用于性能和串行对照。不给额外副本发业务请求。
6. 直接下载不使用系统代理，域名解析可能产生 IPv4 流量。严格模式要求 IPv6 字面地址或手动指定地址。[Schannel 证书检查](https://curl.se/docs/sslcerts.html#windows--schannel)、NAT64、隧道、回环代理等不能纳入目标正文上限。传输子进程在收到 URL 前绑定退出清理作业。文件标记互联网来源，失败时清理临时文件，操作系统强制终止仍可能留下部分文件。

## 隔离对照

```powershell
.\build.ps1 -Smoke
.\bin\DualRoute.Smoke.exe --basic
.\bin\DualRoute.Smoke.exe --lab
.\bin\DualRoute.Smoke.exe --quality-lab
python -I -B checks/TransportLab.py
pwsh -NoProfile -File checks/TransportLab.Quic.ps1
```

Windows 11 26200，系统 curl 8.21.0，Schannel，无 HTTP/3。后两项分别需 Python 3.10+ 和 cryptography，以及 PowerShell 7.4+ 和可用的 System.Net.Quic。每次矩阵运行覆盖 54 组，每组 20 项。原始记录保存在 `bin/checks/quality-lab.txt`，下一次运行会覆盖。

- 仅双族回环、同一随机端口、同一 HTTP/1.1 源、同轮同内容、顺序轮换。每个文件新连接，一次 GET，服务端计数，客户端逐字节核对成功文件。已有 IPv4 和 IPv6 两条独立长连接在每项后验证。无实际 WFP 或公网故障注入。
- WinHTTP 直连，原生默认地址选择。curl-raw 为独立系统 CLI，curl 为同一下载器保留默认选族的开销对照。串行先 IPv6，连接未建立才回退。1.4 调用实际自动规则得出不限制，再运行同一默认客户端。1.4 当时没有内置下载器。性能模式与这三项共用保存、标记和校验流程。实验路径省略外部 DNS 和真实网络指纹读取，换网用环境标识切换。性能差距包含进程创建，不含公网 TLS、登录和证书查询。
- 三次独立冷启动，保留第三次状态，再做七次授权学习，最后十次留出任务仍更新历史，关闭主动探索。训练文件 384–512 KiB，测试换为 576–768 KiB，慢路径额外等待由 115–143 ms 变为 146–194 ms。慢路径先发响应头，快路径反而多等 12 ms。测试只改变文件大小和时序，不能代表未知真实站点的分布。
- 组合任务需两个服务都完成，耗时和首字节分别相加。P50/P95 为成功任务的最近秩，每轮 10 次的 P95 即最大值。有效 MB/s 只计完整成功任务正文，总时长含失败。IPv4/IPv6 是源端写出的正文含截断部分。CPU 为宿主含夹具与核对加子进程，工作集抽样可能漏峰。恢复从首次失败结束算到以后第一次成功，只加该客户端活跃时间，不自动重试。

## 实验结果

两次完整复测 A、B 各 1,080 项、1,320 个 GET，共 2,160 项、2,640 个 GET。均未发现重复请求，既有双族连接新增中断 0。宿主与测试夹具峰值工作集分别为 57.0、51.5 MiB。包括失败任务的原始时序保留在本地实验包。此前一次集成验证也通过了 1,080 项，未混入以下汇总。

### 两项服务快路径相反

同一目标的两个服务，配置在 IPv4 传输快，资源在 IPv6 传输快。每项要求两个文件均成功。每组冷启动 3/3、留出 10/10，全部 20/20。时间单位为毫秒，表中 A、B 是两次完整运行。

| 客户端 | 冷 P50 A / B | 留出 P50 A / B | 留出 P95 A / B | 留出有效 MB/s A / B | 全 20 项总耗时 A / B |
| --- | ---: | ---: | ---: | ---: | ---: |
| WinHTTP | 159.4 / 158.9 | 207.8 / 194.0 | 410.3 / 226.9 | 5.96 / 6.95 | 4030 / 3528 |
| 独立 curl | 205.5 / 212.9 | 262.9 / 266.2 | 305.8 / 1230.7 | 5.16 / 3.82 | 4807 / 5764 |
| 下载器默认选族 | 220.3 / 228.5 | 267.0 / 270.9 | 362.6 / 516.1 | 4.89 / 4.58 | 5060 / 5282 |
| 传统串行 | 225.3 / 221.2 | 269.2 / 283.6 | 301.0 / 465.3 | 5.21 / 4.52 | 5185 / 5296 |
| 1.4 自动策略 + 下载器 | 223.7 / 225.2 | 273.5 / 280.6 | 308.6 / 378.7 | 5.11 / 4.84 | 5229 / 5118 |
| 1.5 智能性能 | 226.9 / 240.8 | **118.6 / 126.4** | 170.3 / 236.7 | **10.97 / 9.97** | 3893 / 3545 |

逐轮对齐后，留出任务分别有 19/20 次快于 WinHTTP 和独立 curl。两轮中位时间比 WinHTTP 低约 43% 和 35%，比独立 curl 低约 55% 和 53%。首字节之和反而更长，A 轮为 26.1 ms，对照为 16.2 和 13.9 ms。计入学习阶段后相对 WinHTTP 一胜一负，B 轮尾部也较差。独立 curl 有一次超过 1 秒，保留在统计中，不靠该离群点得出中位优势。

### 反例与恢复

| 留出场景 | WinHTTP P50 A / B | 独立 curl P50 A / B | 1.5 智能性能 P50 A / B |
| --- | ---: | ---: | ---: |
| 正常双栈 | 8.2 / 12.5 | 40.4 / 42.1 | 45.5 / 49.6 |
| IPv6 先响应但正文慢 | 21.7 / 27.1 | 200.1 / 201.0 | 62.8 / 59.9 |
| 变更环境后 IPv4 慢 | 167.0 / 167.1 | 53.6 / 62.5 | 58.5 / 66.4 |
| IPv4 中途停顿 | 183.2 / 168.4 | 38.3 / 38.8 | 50.1 / 52.3 |
| IPv6 正文截断 | 5.5 / 6.3 | 均 0/10 | 44.1 / 46.9 |
| 两个服务各一族返回 503 | 均 0/10 | 均 0/10 | 85.2 / 93.5 |

有时长的留出组各完成 10/10。正常任务均完成，A 轮每项 CPU 均值 WinHTTP 4.69 ms、独立 curl 31.25 ms、新版 42.19 ms。新版留出正常吞吐 14.53 MB/s，低于独立 curl 的 15.33 和 WinHTTP 的 58.76。新版两轮各组留出中测到的 curl 进程工作集为数 MiB。冷启动和小文件使用独立进程的代价很明显。

截断时每轮新版全阶段完成 15/20，WinHTTP 20/20，独立 curl 0/20。连续序列首次失败后，下一笔成功用时 52.3 / 44.6 ms。互补 503 时两轮新版各 12/20，两个基线各 0/20。连续序列需再做 6 项才首获成功，活跃时间 486.3 / 551.1 ms。503 是服务故障，双族 TCP 均可建立。真正的 IPv4 单栈登录与 IPv6 单栈下载另在 `--lab` 验证，双栈保留回退时完成 1/1。历史版模型的模拟中断次数见[原记录](RESULTS.md)，没有把模拟串行等待当作原生对照。

### 费用约束

校园场景仅模拟 IPv4 每 GB 1 元、IPv6 免费，IPv6 正文多等待约 30 ms。两轮分别有 20/20 完成。WinHTTP 各使用 11,136 KiB IPv4 正文。独立 curl、经济优先、授权经济和严格模式均使用 11,136 KiB IPv6、0 KiB IPv4。经济模式全阶段 P50 为 66.9 / 72.4 ms，WinHTTP 为 25.2 / 25.2 ms。与独立 curl 相比没有新增正文节省。性能模式在两轮消耗 1,344 和 8,960 KiB IPv4，不能代替费用约束。

在 IPv6 持续截断时，严格或未授权经济模式各 0/20，IPv4 正文为 0。授权经济模式每轮在 1,536 KiB 限额下使用 IPv4 1,408 KiB 和 IPv6 2,432 KiB，完成 3/20，余量不足后不放行。首次失败后再做 3 项才完成一项，活跃时间 169.0 / 123.9 ms。单元测试另覆盖 100 对 80 MB/s 优先经济路径、100 KB/s 与失败组合、授权关闭、单次费用超额、预算不足和连续尝试计数。这些数字均不代表真实账单。

### 独立传输实验

- Python 3.12.7、OpenSSL 3.0.15，独立临时证书仅被本次测试进程信任。每族 20 次正常和 20 次中途暂停接收 15 ms 的 1 MiB TLS 1.3 上传，80/80 经接收端内容核对，另拒绝 2 次损坏内容。IPv4 和 IPv6 正常 TLS P50 各 1.08 和 0.94 ms，握手后到接收端确认的有效 MB/s 中位数分别由 341.42 降至 42.45、501.38 降至 58.84。[TCP_INFO_v0](https://learn.microsoft.com/en-us/windows/win32/api/mstcpip/ns-mstcpip-tcp_info_v0) 仅采自己套接字的快照，重传字节 P50/P95 为 0，不能推出公网无丢包。上传实验未接入第三方应用。
- UDP 两族正常各 24/24，IPv6 接收端每四次刻意不回复一次后为 18/24，相邻连续成功序号的 RTT 绝对差均值 1.82 ms。它只测回包，无法判定是哪一段丢包。真实 .NET QUIC 客户端向无回复的本地 UDP 端口建连，0/6 完成，同期 TCP 回显 6/6。750 ms 取消请求后，任务到约 3.75 秒才返回。没有实测正常 HTTP/3，不能据此设置浏览器回退时间。[QUIC 的确认与丢包判定](https://www.rfc-editor.org/rfc/rfc9002.html#section-4)需要协议层证据。

## 独立复核与剩余风险

独立只读复核提出并修正了指定候选覆盖族选择、换网弹窗授权、旧 curl 正文上限、失败付费尝试漏计和子进程退出清理等问题。基础验证覆盖回环指定地址、中文新文件、摘要错误、302、取消和关闭作业后子进程退出。无鼠标 GUI 在独立 Windows 桌面验证默认关闭公网探测、默认严格下载和原有归组、策略、试用界面。管理员过滤、真实 ETW 计费归属、实际换网、强制崩溃后的 WFP 回收、公网 HTTPS/CDN、运营商计费和第三方应用端到端表现仍未验证。

本轮选显式下载器获取可验证的文件结果，没有实现本地转发代理，无法据此估算代理额外开销。透明转发既无法恢复加密业务的完成语义，还需处理 [WFP 重定向与防回环](https://learn.microsoft.com/en-us/windows-hardware/drivers/network/using-bind-or-connect-redirection)、进程归属、QUIC 和崩溃恢复。下一步先在隔离环境用可复用连接的显式客户端对照真实 HTTPS 负载，验证计入学习成本后的净收益和费用归属。当前没有充分证据投入透明代理或驱动。
