# AGENTS.md

本文件面向在本仓库工作的编码代理，适用于整个仓库。面向用户的说明见 [README.md](README.md)；本文件只保留代理开始工作所需的结构、命令和约束。

## 项目速览

跨端传输助手：Windows、Linux、Android 共享 Avalonia 客户端，ASP.NET Core 服务端提供文本、剪贴板和文件中继。默认远程服务是 `https://118.25.43.55:5077`，客户端按 TLS 证书 SHA-256 指纹固定校验。

技术栈：.NET 8、Avalonia 11.3、CommunityToolkit.Mvvm、ASP.NET Core Minimal API。共享依赖版本集中在 `Directory.Packages.props`。

## 开始之前

- 需要 .NET 8 SDK，命令从仓库根目录执行。当前环境若 `dotnet --info` 失败，先安装或定位 SDK；不要因为 `bin/` 里有旧产物就认为可以构建。
- Android 构建额外需要 .NET Android workload 和 Android SDK。
- 不要直接构建整个解决方案来验证普通改动：`TransferAssistant.sln` 包含 Android 项目，缺少 workload 时会失败。使用下面的定向命令。
- 当前 checkout 已初始化 Git（`main` 分支），可用 `git diff` 和提交历史回滚；修改前仍要确认目标文件，避免把生成物或临时文件带进提交。

## 常用命令

### 构建与测试

```powershell
dotnet build TransferAssistant.Server/TransferAssistant.Server.csproj
dotnet build TransferAssistant.Desktop/TransferAssistant.Desktop.csproj
dotnet run --project TransferAssistant.UnitTests
dotnet run --project TransferAssistant.IntegrationTests
```

单元测试是 xUnit v3 控制台程序，使用项目内置的 in-process runner；不要改用 `dotnet test`（本机 VSTest 枚举进程会被拒绝）。当前共 41 项，覆盖身份/房间、设置原子读写、客户端 URL 与下载校验、进度模型、文件下载规划，以及 `MainViewModel` 的标签/会话模式。

集成测试是控制台程序，不是 xUnit 项目；失败时抛出异常并返回非零退出码。它有以下固定依赖：

- 先构建 **Debug** 版服务端。测试直接使用 `TransferAssistant.Server/bin/Debug/net8.0/TransferAssistant.Server.dll`，即使测试本身以 Release 运行也一样。
- 会占用 TCP `5089`（测试服务端）和 UDP `5078`（局域网发现）；运行前先释放这两个端口。测试只预检 TCP `5089`，UDP `5078` 需要手工确认。
- 会从仓库外的临时工作目录启动服务端，并用 `GET /healthz` 每 200ms 轮询就绪（最长 20 秒），替代固定等待；失败时会打印服务端输出。通常总耗时约 10–20 秒（含 v2 配额/TTL 测试），局域网发现测试本身要等待约 6 秒，不要误判为卡死。
- 服务端启动不再写入 Windows EventLog，因此不需要 `Logging__EventLog__LogLevel__Default` 覆盖；日志使用 Console provider。
- 测试优先使用当前 `dotnet` 主机，其次 `DOTNET_ROOT`，最后 PATH；如果 PATH 指向没有 ASP.NET Core 运行时的 `C:\Program Files\dotnet`，请把 `C:\Users\ASUS\.dotnet` 放到 PATH 前面或设置 `DOTNET_ROOT`。
- 在受限文件系统上运行时，把 `TEMP`/`TMP` 指向仓库内可写目录（例如 `.tmp-test`），否则设置文件写入系统临时目录可能被拒绝。
- 默认只访问本机。测试覆盖事件推送、文本原样传输、密钥隔离、文件中继、32 MiB 大文件、v2 gzip 分块上传/去重/续传、房间配额与 TTL 清理、健康/就绪探针、缺密钥/超长文本/超大请求体/损坏房间、校验和、局域网直连、接收状态、失败不覆盖已有文件，以及服务端重启恢复。当前共 17 项。

远程冒烟测试会连接生产服务并创建临时传输空间，只有用户明确要求时才运行：

```powershell
dotnet run --project TransferAssistant.IntegrationTests -- remote https://118.25.43.55:5077
```

### 本地运行

```powershell
dotnet run --project TransferAssistant.Server
dotnet run --project TransferAssistant.Desktop
```

服务端默认监听 `http://127.0.0.1:5077`，数据默认写入服务端构建输出目录的 `storage`，不是仓库根目录。可用 `LISTEN_URL` 改监听地址、`STORAGE_DIR` 改数据目录。桌面客户端默认连接远程生产地址；本地联调时在“设置”中改为 `http://127.0.0.1:5077`，loopback 地址允许 HTTP。

服务端提供无需密钥的 `GET /healthz`（进程存活）和 `GET /readyz`（存储可写）用于探测；中继文件请求体上限为 2 GiB，`/api/text` 请求体上限 8 MiB、`/api/direct-files` 请求体上限 1 MiB，文本上限为 1,000,000 字符。内容根固定为服务端输出目录，`wwwroot/` 在构建时复制到输出；修改网页后要重新构建 Debug 服务端再跑集成测试。服务端日志只注册 Console provider，不依赖 Windows EventLog 权限。

v2 上传的资源参数：`MAX_FILE_BYTES`（默认 2 GiB）、`ROOM_QUOTA_BYTES`（默认 20 GiB）、`MIN_FREE_BYTES`（默认 1 GiB）、`UPLOAD_TTL_SECONDS`（默认 86400，最小 5）、`CLEANUP_INTERVAL_SECONDS`（默认 300，最小 5）、`ENABLE_HTTP3`（`1`/`true`/`yes` 开启，需 `TLS_CERT_PATH`）。v2 使用 4 MiB 分块、gzip 请求压缩、同房间 SHA-256 去重和 `.partial` 下载续传；旧 `/api/files` 必须保留给旧客户端和网页备用入口。HTTP/3 需要客户端设置 `TRANSFER_HTTP3=1`，且不会自动回退 HTTP/2。

局域网联调需要服务端监听可访问地址，并放行 UDP `5078` 和直连使用的 TCP 随机端口：

```powershell
$env:LISTEN_URL = 'http://0.0.0.0:5077'
dotnet run --project TransferAssistant.Server
```

### 平台项目

```powershell
# Android（需要 workload、Android SDK；无 workload 的机器不要运行）
dotnet build TransferAssistant.Android/TransferAssistant.Android.csproj

# Avalonia WebAssembly 客户端（不在 .sln 中）
dotnet build TransferAssistant.Browser/TransferAssistant.Browser.csproj
```

## 架构地图

| 路径 | 职责 |
| --- | --- |
| `TransferAssistant.Core/` | 共享协议和客户端能力：`RelayClient`、`LanPeerService`、`TransferIdentity`、`ClientSettingsStore`、`UploadProtocol`（v2 DTO）、传输记录。不要在这里引入 Avalonia 或平台 UI 依赖。 |
| `TransferAssistant/` | 共享 Avalonia UI、视图和主业务逻辑。 |
| `TransferAssistant.Desktop/` | Windows/Linux 桌面入口和原生剪贴板监听（Windows 消息、X11 XFixes）。 |
| `TransferAssistant.Android/` | Avalonia Android 入口、前台剪贴板同步服务和通知。 |
| `TransferAssistant.Browser/` | 独立的 Avalonia WebAssembly 客户端，未加入解决方案。 |
| `TransferAssistant.Server/` | Minimal API、房间持久化、文件中继、v2 分块上传（`UploadManager`），以及内置的备用网页 UI `wwwroot/`。 |
| `TransferAssistant.IntegrationTests/` | 控制台集成测试和远程冒烟入口。 |
| `TransferAssistant.UnitTests/` | xUnit v3 控制台单元测试；引用 Core 和共享 UI 项目，覆盖纯逻辑与 `MainViewModel` 状态机。 |
| `docs/` | 面向新工程师的架构与安全说明；`ARCHITECTURE.md` 描述组件、协议和数据流，`SECURITY.md` 描述信任边界、威胁和限制，`HIGHLIGHTS.md` 汇总项目亮点、取舍和验证结果，`GAPS.md` 记录生产化缺口、改进优先级和发布前检查。 |
| `tools/CertificateTool/` | 生成自签名服务器证书并输出 SHA-256 指纹。 |
| `deploy/` | 已忽略的发布产物和部署脚本；不是源码事实来源。 |

### UI 逻辑的实际位置

共享 UI 采用 MVVM：`TransferAssistant/ViewModels/MainViewModel.cs` 持有连接、剪贴板同步、发送/接收、设置和列表状态，并暴露 `ICommand` 绑定；`TransferAssistant/Views/MainView.axaml.cs` 只保留拖放回调和 `AvaloniaUserInteraction` 的构造，是薄视图层。剪贴板与文件选择器边界在 `TransferAssistant/Services/IUserInteraction.cs`，Avalonia 实现在 `AvaloniaUserInteraction.cs`。文件路径与 staging 规则在 `TransferAssistant.Core/TransferFilePlan.cs`（可单测），Avalonia 文件适配在 `TransferAssistant/Services/TransferFileService.cs`，进度行状态在 `TransferAssistant/ViewModels/TransferRow.cs`。

`MainView.axaml` 使用 `x:CompileBindings="False"`，通过 `DataContext` 绑定到 `MainViewModel`；拖放仍由 code-behind 接收后转交 view model。新增界面行为应优先加属性/命令到 view model，而不是回到 code-behind。

## 必须保持的不变量

### 身份与房间

- 用户密钥大小写和空白都必须原样保留。`TransferIdentity.KeyDigest` 对 UTF-8 原文做 SHA-256；客户端只发送摘要，服务端用摘要计算房间 ID，不接收明文密钥。
- 服务端接受 64 位十六进制摘要，并统一转大写后匹配房间。不要增加 trim、规范化或“更友好”的密钥处理，否则已有传输空间会失联。
- 修改摘要、房间 ID 或请求头格式属于协议变更，会同时影响已部署的客户端和服务端，必须协调发布并更新测试。不要只改一端。
- 服务端房间按需创建；同密钥设备共享文本和文件，不同密钥完全隔离。

### 文本与事件

- 文本必须原样往返，保留 LF、CRLF、制表符、前后空格、中文和 `<br>` 等字面 HTML 字符。当前文本接口上限为 1,000,000 个字符。
- `/api/events` 只推送“有变化”的信号，客户端收到后重新拉取 `/api/items`。不要假设事件里携带数据。
- 服务端保留最近 200 条记录；桌面 UI 显示最近 10 条文本。服务端保存 JSON 元数据并采用临时文件加替换的写入方式。
- `TransferItem.Kind` 使用 `text` / `file`；`Status` 和 `Transport` 是中文显示值，且被测试、网页 UI 和客户端逻辑共同依赖。不要随意改动 `已传至服务器`、`中继`、`已接收`、`等待接收`、`局域网直连` 等值。

### 文件传输

- 中继文件上限 2 GiB（`2_147_483_648` 字节），可由 `MAX_FILE_BYTES` 调整；服务端同时检查 `Content-Length` 和实际读取长度。
- v2 上传使用 `/api/v2/uploads` 分块协议：固定 4 MiB 分块，`session.json` 记录已上传块，块可 gzip 压缩并带 `X-Chunk-Sha256`，完成时重新校验整文件 SHA-256。旧 `/api/files` 单请求上传必须保留给旧客户端和网页备用入口，客户端按 `/api/v2/capabilities` 自动回退。
- 同房间内相同 SHA-256 的文件可去重复用已有记录；房间中继文件总量受 `ROOM_QUOTA_BYTES` 限制，超限返回 507；未完成会话受 `UPLOAD_TTL_SECONDS` 约束，后台按 `CLEANUP_INTERVAL_SECONDS` 清理。不要移除配额、TTL 或去重时的房间隔离。
- 下载使用目标旁的 `.partial` 文件和 `.partial.json` 侧车记录；有侧车时发送 `Range: bytes=<len>-`，只接受 206 追加、200 重下或 416 已完成，校验 SHA-256 后原子移动到最终路径。失败时保留已下载部分和既有目标文件，这是续传和测试共同依赖的行为。
- 中继文件存放在 `STORAGE_DIR` 下以文件 GUID 命名的文件；元数据在 `<roomId>.json`。清理旧记录或配额淘汰时会删除对应的旧中继文件，不要破坏该关联。
- 局域网直连通过 UDP `5078` 广播发现，文件走系统分配的 TCP 端口，发送端必须保持在线且源文件可读。当前发送端在发现同密钥设备时会选择直连，未发现时才上传中继；不要把“接收端可以回退中继”当成已有行为，也不要移除校验或“先把文件直接写到目标路径”的优化。
- `Sender` 同时用于直连寻址、v2 会话归属和剪贴板回声抑制。不要把发送者字段从记录、v2 初始化请求或请求头中去掉。

### 传输进度与重试

- `TransferAssistant.Core/TransferProgress.cs` 是 UI 唯一的进度模型：`Transferred`/`Total` 是逻辑载荷字节，`Resumed` 是本次尝试开始前已有的字节（复用上传会话或残留 `.partial`），`Compressed` 是压缩后实际发送的线上字节（0 表示不可测量，例如旧版单请求上传），`Legacy` 表示服务端只支持旧接口。新增进度信息应扩展这个记录，不要把格式化字符串塞进 Core。
- `RelayClient` 和 `LanPeerService` 只通过 `IProgress<TransferProgress>` 上报，且回调可能在工作线程上触发；UI 必须通过 `Dispatcher.UIThread` 或代理进度包装后再改控件。
- `TransferAssistant/ViewModels/TransferRow.cs` 的 `TransferRow` 负责把进度渲染成进度条、百分比、速度与剩余时间；`Begin/Report/Complete/Fail/Refresh/UpdateDetail` 是记录级状态机，`MainViewModel` 的 `TrackTransfer/UntrackTransfer` 负责集合生命周期。失败必须保留错误原因（`LastError`），重试按钮依赖它；`TransferToken` 是记录级取消令牌，取消后仍要保留已下载的 `.partial` 以便续传。
- 已完成的文件行不显示取消/重试；失败行显示重试；正在进行或可取消的行显示取消。改动这些可见状态时同步更新 `AGENTS.md`、`README.md` 和 `docs/ARCHITECTURE.md`。

### 连接与错误提示

- `ConnectAsync` 在发请求前读取登录模式并作为参数传给 `AttachClientAsync`/`PersistSettings(rememberLogin)`；不要恢复成“连接成功后再读单选按钮”，因为那时 `_activeKey` 已赋值、模式面板已隐藏，容易把“仅本次传输”误存成保存登录态。
- 连接失败按类型区分：401 表示服务端拒绝了摘要（通常是地址指向了别的服务），`SocketError.ConnectionRefused` 提示服务端未启动或端口不对，`HostNotFound` 提示地址错误，`AuthenticationException` 提示证书已更换。新增错误分支时保持中文、面向用户可执行的措辞，并把原始异常信息作为兜底。
- `RelayClient` 构造函数会拒绝公网 HTTP 地址和非法 URL，这类错误在 `ConnectAsync` 之外抛出，捕获时不要假定一定有 `HttpRequestException`。

## 代码约定

- 保持现有 C# 风格：启用 nullable 和 implicit usings，使用文件范围命名空间；服务端和集成测试使用 top-level statements。项目是 C# 12/latest，优先使用现有 BCL/Avalonia 模式，不引入不必要的框架。
- 所有包版本写在 `Directory.Packages.props`，项目中的 `PackageReference` 不写 `Version`，避免集中包管理失效。
- 用户可见文案使用中文；代码标识符保持英文。新增界面文字应与现有“跨端传输”风格一致。
- 服务端保持 Minimal API 的简单结构，当前没有依赖注入容器、数据库或 MVC。除非任务明确要求，不要为了“更规范”引入 EF Core、控制器或大规模分层。
- 客户端设置保存在当前用户的 `LocalApplicationData/TransferAssistant/settings.json`。`RememberLogin` 为真时才会保存密钥；临时模式和退出登录必须清除已保存密钥。Linux 保存文件权限为 `0600`。
- 不要改动 `deploy/` 里的二进制或旧副本；服务端网页 UI 的源码在 `TransferAssistant.Server/wwwroot/`，`deploy/server-web/` 只是被忽略的部署副本。发布相关修改需要明确任务授权。
- 生成物 `bin/`、`obj/`、`storage/` 和整个 `deploy/` 已被 `.gitignore` 忽略，不要手工编辑或提交。

## 安全与部署约束

- 远程服务使用自签名 TLS 证书，指纹硬编码在 `TransferAssistant.Core/ServerDefaults.cs`。客户端只对默认远程地址使用固定校验。更换服务器证书时，必须同时更新该指纹并重新分发客户端，不能通过关闭校验来“修复连接”。
- 密钥明文不能写日志、不能通过 HTTP 头发送；只有 SHA-256 摘要会进入请求。保存登录态时密钥仍会以明文 JSON 存在本机设置文件中，不要宣称它是系统密钥链。
- `deploy/server.pfx`、任何私钥、证书密码和部署数据都不能出现在提交、日志或示例中。`deploy/` 已被忽略，但仍要避免泄漏。
- 客户端只允许 HTTP 用于 loopback 或私有网段；公网地址必须使用 HTTPS。服务端本身可通过 `LISTEN_URL` 监听 HTTP，但生产部署必须使用 HTTPS。局域网 HTTP/TCP 没有传输加密，当前也没有端到端加密、设备撤销、按来源限速或审计；已提供房间配额和上传 TTL，但不要把它描述成访问控制或保密能力。
- HTTP/3 通过 `ENABLE_HTTP3` + `TLS_CERT_PATH` 开启，客户端需 `TRANSFER_HTTP3=1`；它是显式 opt-in、需要 UDP/QUIC，且没有自动回退。QUIC 的 TLS 仍终止在服务端，不改变“服务端可见明文”的结论。
- 服务端设置 `TLS_CERT_PATH` 后固定监听所有网卡的 `5077` 端口并使用 HTTPS；仅在未设置证书时才读取 `LISTEN_URL`。修改监听行为时注意这一分支。
- 不要在未获明确要求时执行 `deploy/run-server.ps1`、连接生产服务器或发布新证书。它操作的是远端 `C:\TransferAssistant` 路径。
- Android 10（API 29）及以上不允许普通应用在后台读取本地剪贴板。前台服务可以接收远端文本并写入剪贴板，但不能在后台监听本地复制；相关代码和文案不要承诺做不到的行为。桌面端仅支持 Windows 和 X11，Wayland 剪贴板监听不在当前实现中。

## 验证与完成标准

- 修改 `Core`、服务端协议或传输逻辑：至少构建服务端和桌面端，并运行整套集成测试。若端口冲突或环境缺 SDK 导致无法运行，明确说明未验证的部分，不要写“测试通过”。
- 修改服务端历史、清理、重启恢复或校验逻辑：重点回归服务端重启、文件损坏/校验失败和已有文件不被覆盖场景。
- 修改 Avalonia UI、剪贴板或平台代码：至少在本机启动桌面端，手工验证文本（含换行、中文、字面 HTML）、剪贴板复制、文件发送/接收、保存登录态与退出。Android 变更需要实际构建并在设备上验证前台/后台行为。
- 修改网页 UI：内置备用页面没有构建步骤，浏览器端的 Avalonia WASM 项目与服务端 `wwwroot` 是两套东西，不要混淆；网页复制依赖浏览器剪贴板权限和安全上下文，下载依赖服务端中继。
- 改动完成后检查是否误改 `deploy/`、生成物或旧副本，是否把密钥/证书信息写进代码或输出。
