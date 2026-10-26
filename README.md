# 跨端传输助手

Windows、Linux 和 Android 共用 Avalonia 客户端代码；本地 .NET 服务负责跨网络同步与文件中继。当前以 Windows 本机为验证平台。

## 本机运行

需要 .NET 8 SDK。分别打开两个终端：

```powershell
dotnet run --project TransferAssistant.Server
dotnet run --project TransferAssistant.Desktop
```

客户端默认连接 `https://118.25.43.55:5077`。用户输入任意非空自定义密钥，首次连接自动创建传输空间；其他设备输入完全相同的密钥即可加入，共享文本、剪贴板和文件。“保存登录态”会在本机保存密钥并在下次启动时自动连接；“仅本次传输”会清除本机保存的密钥，退出应用后需重新输入。登录选项只在连接前显示，点击“退出”会清除保存的密钥。“设置”选项卡可更改服务器地址并保存在本机。远程默认地址使用固定的 TLS 证书 SHA-256 指纹校验；更换服务器证书时须同时更新客户端中的指纹。服务端数据默认保存在其构建输出目录的 `storage` 文件夹；可用 `STORAGE_DIR` 指定其他目录。Windows 使用系统剪贴板变更通知，Android 在前台使用系统剪贴板监听，Linux X11 使用 XFixes 事件；服务器以事件流立即通知同密钥在线设备。历史显示最近 10 条文本。桌面端剪贴板和文件列表可主动刷新，文件页可拖入文件发送；Android 列表使用刷新按钮刷新，返回前台会立即检查本机剪贴板。

连接同一局域网的设备时，服务端需监听可访问的地址。例如在 PowerShell 中设置 `$env:LISTEN_URL = 'http://0.0.0.0:5077'`，然后启动服务；客户端在“设置”填写服务器的局域网 IP。UDP 5078 用于设备发现，文件直连使用系统分配的 TCP 端口，需要防火墙允许。发现到同密钥设备时新文件走直连，发送端必须保持客户端运行和源文件可读；否则走服务器中继。中继文件上限为 2 GiB。

新版客户端对支持 v2 的新服务端自动使用分块上传：4 MiB 分块、按网络状况在 2–8 个分块间自适应并发、对可压缩分块做 gzip 传输压缩、断点续传未完成的上传；同房间内 SHA-256 相同的文件会复用已有中继记录。下载使用稳定的 `.partial` 文件和 `.partial.json` 侧车记录，从已下载字节处继续，完成校验后再原子改名。旧服务端没有 v2 接口时自动回退到原来的单请求上传，不要求客户端和服务端同时升级。

文件页的每条记录显示自己的进度条、百分比、速度与预计剩余时间；从续传开始的任务会标注已恢复的字节数，使用旧接口时标注“兼容旧接口”。进行中的任务可以取消，取消后已下载的部分会保留以便下次续传；失败的任务显示错误原因和“重试”按钮。这些状态只影响本地显示，不会改变传输记录本身。

连接失败会给出可操作的原因：服务端未启动、端口不对、地址无法解析、证书已更换，或服务端不是本站服务（HTTP 401）。登录模式（“保存登录态”或“仅本次传输”）以点击连接时的选择为准，连接成功后不再读取已隐藏的单选按钮。

远程 Windows 10 上的服务由本机发布的 `win-x64` 自包含可执行文件运行，没有在服务器上编译。部署目录是 `C:\TransferAssistant`，数据目录是 `C:\TransferAssistant\data`，开机任务名为 `TransferAssistantData`。远程 Windows 防火墙与云安全组现已允许 TCP 5077；已从本机通过公网完成证书校验、文本和文件往返测试。用于本次部署的证书私钥保存在本机忽略提交的 `deploy/server.pfx` 与远程部署目录中。备用网页入口同样使用 HTTPS 5077，支持通过浏览器剪贴板 API 复制文本，以及文件上传与下载；网页文件一律走服务器中继，不使用局域网直连。服务器证书是自签名证书，普通浏览器首次访问会提示证书不受信任。

## 平台构建

- Windows：`dotnet build TransferAssistant.Desktop/TransferAssistant.Desktop.csproj`
- Linux：在装有 .NET 8 SDK 和 Avalonia 所需图形依赖的 Linux 环境执行同一桌面项目命令。
- Android：安装 .NET Android workload 与 Android SDK 后构建 `TransferAssistant.Android/TransferAssistant.Android.csproj`，再用 ADB 安装 APK。已用 `D:\ObjectDetectionLab\android-sdk` 构建签名 APK；MI 9 的 MIUI 拒绝 ADB 自动安装，APK 已放在手机“下载/TransferAssistant.apk”。手机连接本机服务时需填写电脑的局域网 IP，而非 `127.0.0.1`。

Windows 客户端、服务端和 Android APK 已在本机编译。Linux 自包含客户端此前已在 Ubuntu 虚拟机图形用户会话中启动，但虚拟机桌面当前是黑屏/锁屏，尚未完成可视化交互验证。Ubuntu 已通过临时 SSH 转发与正式服务验证 LF、CRLF、字面 `<br>` 和中文原样往返；虚拟机目前没有直接公网出口。Android 后台服务可接收其他设备推送的文本；Android 10 及以上不允许普通应用在后台读取本机剪贴板，本机后台复制需返回应用后同步。

## 大文件与服务器配置

v2 的默认限制和服务端环境变量：

| 配置 | 默认值 | 说明 |
| --- | --- | --- |
| `MAX_FILE_BYTES` | 2 GiB | 单个中继文件上限，Kestrel 全局请求体上限也取此值 |
| `ROOM_QUOTA_BYTES` | 20 GiB | 每个传输空间已用中继文件总量上限，超限返回 507 |
| `MIN_FREE_BYTES` | 1 GiB | 开始上传前要求的最小剩余磁盘 |
| `UPLOAD_TTL_SECONDS` | 86400 | 未完成分块会话的存活时间，最小 5 秒 |
| `CLEANUP_INTERVAL_SECONDS` | 300 | 过期上传会话的清理周期，最小 5 秒 |
| `ENABLE_HTTP3` | 关闭 | 设为 `1`/`true`/`yes` 且配置 `TLS_CERT_PATH` 时启用 HTTP/3；客户端同时设置 `TRANSFER_HTTP3=1` |

文本请求体上限 8 MiB、文本长度 1,000,000 字符；直连文件元数据 1 MiB；v2 JSON 请求 1 MiB、分块请求体 8 MiB；旧版 `/api/files` 仍按 2 GiB 上限工作。房间保留最近 200 条记录，超过后淘汰最旧记录及其中继文件。HTTP/3 需要 TLS 证书和可用的 QUIC/UDP 网络；启用后客户端不会静默回退到 HTTP/2。

## 文档

- [项目亮点汇总](docs/HIGHLIGHTS.md)：核心能力、设计取舍、验证结果和局限。
- [不足与改进路线](docs/GAPS.md)：未完成能力、生产化缺口、发布前检查和优先级。
- [架构说明](docs/ARCHITECTURE.md)：组件、协议、数据流和配置。
- [安全说明](docs/SECURITY.md)：信任模型、攻击面和限制。

## 验证

```powershell
dotnet build TransferAssistant.Server/TransferAssistant.Server.csproj
dotnet build TransferAssistant.Desktop/TransferAssistant.Desktop.csproj
dotnet run --project TransferAssistant.UnitTests
dotnet run --project TransferAssistant.IntegrationTests
```

单元测试使用 xUnit v3 的 in-process runner，共 41 项，覆盖身份/房间、设置原子读写、客户端 URL 与下载校验、进度模型、文件下载规划，以及 `MainViewModel` 的标签/会话模式。集成测试覆盖事件推送、原样换行与 HTML 字符、密钥隔离、二进制文件校验、32 MiB 中继、v2 gzip 分块上传与去重、下载续传、房间配额与 TTL 清理、超长文本/超大请求体、健康/就绪探针、局域网发现和直连、接收状态、错误校验不覆盖已有文件，以及服务端重启恢复记录。测试从仓库外临时目录启动服务端，并通过 `/healthz` 轮询就绪；通常约 20 秒。

## 安全边界

自定义密钥不检查长度或复杂度，因此短密钥可能被猜到。客户端发送密钥的 SHA-256 摘要作为访问凭据，服务端不接收明文密钥；该摘要仍属于可重放的凭据。保存登录态会把密钥写入当前用户的本机应用设置文件，临时模式和退出登录会清除它。远程服务使用 HTTPS，局域网 HTTP 和直连 TCP 均未加密，只应在可信网络使用。v2 的分块、压缩、去重和续传改善的是效率与资源治理，不是保密性；服务端仍能看到明文。当前版本提供房间配额、上传会话 TTL 和可选 HTTP/3，但不提供端到端加密、设备撤销、按来源限速或审计；公网开放时应限制来源 IP。网页端复制功能使用浏览器剪贴板 API，是否可用取决于浏览器权限与安全上下文；文件大小上限为 2 GiB。
