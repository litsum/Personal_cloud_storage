# 跨端传输助手：架构说明

> 本文描述**当前 checkout 的实现**（`C:\Users\ASUS\Downloads\Super_File_Transfer_Assistant`，2026-10-26）。仓库已初始化 Git（`main` 分支）并有 GitHub Actions CI；为避免行号漂移，本文以文件、类型和方法名定位，不把具体行号当作契约。源码与测试才是事实来源；`README.md`、`ppt随记.txt` 属于产品/部署说明，已知差异在第 10 节列出。

## 1. 系统组成

```mermaid
flowchart LR
    subgraph clients["客户端"]
        D["Desktop<br/>TransferAssistant.Desktop<br/>Windows / Linux"]
        A["Android<br/>TransferAssistant.Android"]
        B["Browser WASM<br/>TransferAssistant.Browser<br/>独立项目，不在 .sln"]
        W["网页备用 UI<br/>TransferAssistant.Server/wwwroot"]
    end
    C["共享客户端库<br/>TransferAssistant.Core"]
    S["服务端<br/>TransferAssistant.Server<br/>ASP.NET Core Minimal API"]
    F[("STORAGE_DIR<br/>房间 JSON + 中继文件 + uploads/")]
    D --> C
    A --> C
    B --> C
    C -->|"HTTPS（默认远程地址固定指纹）或私有网段 HTTP<br/>X-Transfer-Key 摘要 + X-Device-Id"| S
    W -->|"同源 REST；密钥摘要由 Web Crypto 计算"| S
    S --> F
    D ---|"UDP 5078 发现 + TCP 直连（不加密）"| A
```

- 服务端同时提供 REST API、SSE 事件流、v2 分块上传和一份**静态备用网页**。网页不是 Avalonia WASM 客户端；`TransferAssistant.Browser/` 是独立项目，`TransferAssistant.Server/wwwroot/` 是原生 HTML/JS 入口。
- 默认远程服务是 `https://118.25.43.55:5077`，客户端按 TLS 证书 SHA-256 指纹固定校验（`TransferAssistant.Core/ServerDefaults.cs`）。
- 文本与文件元数据始终走服务器；文件可走服务器中继，也可在发现同房间 peer 时走局域网直连。

## 2. 项目与产物

| 路径 | 产物 / 入口 | 职责 |
| --- | --- | --- |
| `TransferAssistant.Core/` | 类库 | `RelayClient`、`LanPeerService`、`TransferIdentity`、`ClientSettingsStore`、`UploadProtocol`、`TransferItem`、`ServerDefaults`、`ProgressStreamContent` |
| `TransferAssistant/` | 共享 Avalonia UI | `ViewModels/MainViewModel.cs`（全部界面状态、命令、连接/剪贴板/传输编排）；`Views/MainView.axaml` 与极薄的 `Views/MainView.axaml.cs`（拖放与平台适配）；`Views/TransferRow.cs`（进度行状态）；`Services/IUserInteraction.cs` + `AvaloniaUserInteraction.cs`（剪贴板/文件选择器边界）；`Services/TransferFileService.cs`（Avalonia 文件适配）；`TransferFilePlan` 的纯规则在 Core；`ClipboardChangeHub`、`MobileSyncHub` |
| `TransferAssistant.Desktop/` | Avalonia 桌面应用 | Windows/Linux 入口；Windows `WM_CLIPBOARDUPDATE` 与 X11 XFixes 监听 |
| `TransferAssistant.Android/` | Android APK | 主 Activity、前台剪贴板同步服务 `ClipboardSyncService` |
| `TransferAssistant.Browser/` | WASM 客户端 | 独立 Avalonia WebAssembly 项目，**不在** `TransferAssistant.sln` |
| `TransferAssistant.Server/` | `net8.0` Web 应用 | Minimal API、房间持久化、中继文件、v2 分块上传、`wwwroot/` 备用 UI |
| `TransferAssistant.IntegrationTests/` | 控制台程序 | 本机集成测试与远程冒烟入口；不是 xUnit |
| `TransferAssistant.UnitTests/` | xUnit v3 控制台程序 | `TransferIdentity`、`ClientSettingsStore`、`RelayClient` 校验、`TransferProgress`、`TransferFilePlan` 等纯逻辑单测 |
| `tools/CertificateTool/` | 控制台工具 | 生成自签名证书并输出 SHA-256 指纹 |
| `deploy/` | 部署产物 | 已被忽略；`deploy/server-web/` 是旧网页副本，不是源码 |

`TransferAssistant.sln` 只包含共享 UI、Desktop、Android、Core、Server 和 `Directory.Packages.props`；IntegrationTests 与 Browser 不在解决方案中。

## 3. 身份、密钥与房间隔离

1. 用户输入任意非空字符串作为个人密钥；大小写与空白原样保留。
2. 客户端计算 `KeyDigest = SHA-256(UTF-8(key))` 的十六进制大写字符串（`TransferIdentity.KeyDigest`），只发送 `X-Transfer-Key` 摘要，另带 `X-Device-Id`；明文密钥不进入 HTTP。
3. 服务端要求 64 位十六进制摘要，否则 401；房间 ID 为 `SHA-256("room:" + 摘要大写)`（`Program.cs` 鉴权中间件）。
4. 同一摘要共享房间；不同摘要完全隔离。房间按需创建并加载 `STORAGE_DIR/<roomId>.json`。
5. 服务端不接收、不保存明文密钥；网页端同样只在浏览器内计算摘要。

该摘要本身是**可重放的访问凭据**；密钥不检查长度或复杂度。完整安全分析见 [SECURITY.md](SECURITY.md)。

## 4. 数据模型与持久化

### 4.1 传输记录

```text
TransferItem(Guid Id, string Kind, string Sender, string? Text, string? FileName,
             long Size, DateTimeOffset CreatedAt, string Status, string Transport,
             string? Sha256 = null)
```

- `Kind`：`text` / `file`。
- `Status`：`已传至服务器`、`等待接收`、`已接收`。
- `Transport`：`中继` / `局域网直连`。
- `Sha256`：中继文件或直连文件发布时携带的 SHA-256 十六进制摘要；文本为 `null`。
- `Sender`：设备 ID，同时用于直连寻址与剪贴板回声抑制；服务端从 `X-Device-Id` 取值。

### 4.2 房间

`Room` 位于 `TransferAssistant.Server/Program.cs`，由鉴权中间件按 `roomId` 缓存：

- 内存 `List<TransferItem>`（新记录插入队首），持久化为 `STORAGE_DIR/<roomId>.json`；默认 `JsonSerializer` 的 PascalCase 属性名属于内部格式。
- 追加记录超过 200 条时移除尾部，并删除被淘汰的**中继文件**。
- `Save()` 先写 `*.json.tmp` 再 `File.Move(..., overwrite: true)`；没有目录 fsync，掉电时可能保留旧文件。
- 启动加载时若 JSON 损坏/不可读，隔离为 `<roomId>.json.corrupt-<UTC 时间戳>`，然后以空房间启动。
- `POST /api/items/{id}/received` 将状态改为 `已接收` 并立即持久化。
- 房间对象、SSE 订阅和上传会话都在单进程内存中；没有跨进程协调，`STORAGE_DIR` 被多个实例同时写同一房间 JSON 没有加锁。
- `UsedBytes` 只统计**中继文件字节**；文本记录不占文件配额，但受 200 条记录上限约束。

### 4.3 上传会话

`TransferAssistant.Server/UploadManager.cs` 管理 v2 上传：

```text
UploadSession(
  Guid Id, string RoomId, string Sender, string FileName, long Size, string Sha256,
  int ChunkSize, int TotalChunks, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
  string Directory)
```

- 会话目录：`STORAGE_DIR/uploads/<uploadId:N>/`。
- 元数据：`session.json`；分块：`chunk-00000.bin`、`chunk-00001.bin`…（固定 4 MiB，最后一块可短）。
- 上传 TTL 默认 86,400 秒；每次成功分块会续期；过期由后台清理任务删除。
- 分块先写 `.tmp`，校验长度与 `X-Chunk-Sha256` 后原子改名；重复 PUT 同一分块是幂等的。
- 完成时按序拼接到 `STORAGE_DIR/<itemGuid:N>`，边写边算 SHA-256；全文件摘要匹配后才登记 `TransferItem`。
- 文件级去重：同一房间内已有相同 SHA-256、相同大小、仍存在的中继文件时，`Init` 直接返回已有记录，`Deduplicated=true`，不重复传输/存储。
- 配额：房间默认 20 GiB（`ROOM_QUOTA_BYTES`）；`Init`、`Complete`、旧版 `/api/files` 和文本/直连登记都会检查；磁盘剩余空间默认保留 1 GiB（`MIN_FREE_BYTES`）。
- 服务器记录在 `storage` 中按 `uploads/` 与房间 JSON 分离；清除会话不会删除已完成的中继文件。

## 5. HTTP 与 SSE 接口

所有 `/api/*` 端点都经过同一鉴权中间件；`/healthz`、`/readyz` 和静态页面不要求凭据。静态 UI 在鉴权之前注册，因此页面本身可打开，但 API 仍受保护。

### 5.1 基础端点

| 方法与路径 | 鉴权 | 说明 |
| --- | --- | --- |
| `GET /`、`/app.js`、`/style.css` | 否 | 输出目录存在 `wwwroot/` 时启用；否则告警禁用 |
| `GET /healthz` | 否 | 存活探针：`{status:"ok",service,version,uptimeSeconds}` |
| `GET /readyz` | 否 | 就绪探针：在 `STORAGE_DIR` 创建/删除临时文件；成功 200，失败 503 |
| `GET /api/items` | 是 | 房间记录快照（文本最新在前） |
| `GET /api/events` | 是 | SSE：先 `data: ready`，之后每次变更 `data: changed`，不携带数据 |
| `POST /api/text` | 是 | 1~1,000,000 字符；请求体上限 8 MiB；写入 `已传至服务器`/`中继` |
| `POST /api/files?name=` | 是 | 旧版单请求中继上传；上限 `MAX_FILE_BYTES`，默认 2 GiB；流式 SHA-256 |
| `POST /api/direct-files` | 是 | 仅登记直连元数据（`等待接收`/`局域网直连`）；请求体上限 1 MiB |
| `GET /api/files/{id:guid}` | 是 | 下载中继文件，`enableRangeProcessing: true` |
| `POST /api/items/{id:guid}/received` | 是 | 接收确认，状态改为 `已接收` |

### 5.2 v2 分块上传端点

| 方法与路径 | 说明 |
| --- | --- |
| `GET /api/v2/capabilities` | 返回 `ServerCapabilities`：`apiVersion=2`、`chunkedUpload`、`compression`、`deduplication`、`http3`、`maxFileBytes`、`chunkSize`、`roomQuotaBytes` |
| `POST /api/v2/uploads` | 请求体 `UploadInitRequest`；返回 `UploadSessionInfo`；命中文件级去重时 `deduplicated=true` 且 `item` 为已有记录 |
| `GET /api/v2/uploads/{id:guid}` | 查询会话状态、`uploadedBytes`、`uploadedChunks`、`expiresAt` |
| `PUT /api/v2/uploads/{id:guid}/chunks/{index:int}` | 上传一个分块；支持 `Content-Encoding: gzip`；可选 `X-Chunk-Sha256`；请求体上限 8 MiB |
| `POST /api/v2/uploads/{id:guid}/complete` | 拼接并校验全文件 SHA-256；返回 `{item,deduplicated}` |
| `DELETE /api/v2/uploads/{id:guid}` | 取消并删除会话目录；成功 204，不存在 404 |

v2 的 JSON 请求体上限 1 MiB；分块端点上限 `ChunkSize * 2`（8 MiB），给 gzip 编码留余量。全局 Kestrel `MaxRequestBodySize` 为 `MAX_FILE_BYTES`，但每个端点的更小限制优先。

常见状态码：`400` 参数/分块长度/哈希格式错误；`401` 摘要缺失或非 64 位 hex；`404` 会话不存在；`409` 分块冲突、会话未完成或全文件哈希不匹配；`410` 会话过期；`413` 文件/分块/请求体超限或分块数过多；`507` 房间配额或磁盘空间不足。

### 5.3 配置

| 配置键 | 默认值 | 作用 |
| --- | --- | --- |
| `LISTEN_URL` | `http://127.0.0.1:5077` | 未设置 `TLS_CERT_PATH` 时的监听地址 |
| `TLS_CERT_PATH` | 空 | 设置后固定监听所有网卡 `5077` HTTPS，忽略 `LISTEN_URL` |
| `STORAGE_DIR` | 服务端输出目录下 `storage` | 房间 JSON、中继文件、`uploads/` 根目录 |
| `MAX_FILE_BYTES` | `2147483648`（2 GiB） | 单文件中继/分块上传上限 |
| `ROOM_QUOTA_BYTES` | `21474836480`（20 GiB） | 每房间中继文件配额 |
| `MIN_FREE_BYTES` | `1073741824`（1 GiB） | 上传前要求保留的磁盘空间 |
| `UPLOAD_TTL_SECONDS` | `86400` | v2 会话空闲 TTL，最小 5 秒 |
| `CLEANUP_INTERVAL_SECONDS` | `300` | 过期会话清理周期，最小 5 秒 |
| `ENABLE_HTTP3` | `false` | `true`/`1`/`yes` 且设置 TLS 证书时启用 HTTP/3 |

`ENABLE_HTTP3` 是**显式启用**：HTTP/3 需要 TLS、支持 QUIC 的平台和 UDP 通路；未满足时不要开启。服务端只有在确实设置了证书且开关为真时，才把 `http3` 报告为可用。

## 6. 上传、续传与下载流程

### 6.1 客户端分块上传

```mermaid
sequenceDiagram
    participant C as 客户端
    participant S as 服务端
    C->>C: 计算文件 SHA-256 与大小
    C->>S: GET /api/v2/capabilities
    alt 服务端不支持 v2
        C->>S: POST /api/files（旧协议，整文件）
    else 支持 v2
        C->>S: POST /api/v2/uploads {fileName,size,sha256}
        S-->>C: sessionId / uploadedChunks / deduplicated
        loop 未上传的分块（2–8 并发）
            C->>S: PUT .../chunks/{i}（可 gzip，带 X-Chunk-Sha256）
            S-->>C: {index,length,sha256,alreadyPresent}
        end
        C->>S: POST .../complete
        S-->>C: {item,deduplicated}
    end
```

- `TransferAssistant.Core/RelayClient.SendFileAsync` 先探测 `/api/v2/capabilities`；404/405 自动回退旧版单请求上传。
- 每块 4 MiB；客户端对每块用 `GZipStream` 压缩，只有压缩后更小才发送，并加 `Content-Encoding: gzip`。
- 自适应并发：初始批次为 `Clamp(ProcessorCount,2,4)`，上限 8；单批超过 8 秒或吞吐低于上一批 65% 时缩小批量。
- 每块最多重试 3 次（250ms/500ms），只重试超时、429、5xx 和网络错误；非重试 4xx 直接失败。
- 续传：客户端先 `GET` 会话或使用 `UploadSessionInfo.uploadedChunks` 跳过已完成分块；服务端会话在 TTL 内保持。
- 完成后服务端重新计算整文件 SHA-256；匹配才写入 `TransferItem`，随后删除会话目录。

### 6.2 下载与断点续传

`RelayClient.DownloadAsync` 现在使用稳定临时名和 sidecar：

- 临时文件：`<target>.partial`；状态文件：`<target>.partial.json`，记录 `{id,sha256,size}`。
- 已有 `.partial` 且 sidecar 与当前记录一致时，发送 `Range: bytes=<已下载长度>-`。
- 服务端 `/api/files/{id}` 支持 Range；客户端接受 `206` 追加、`200` 从头重下、`416` 视为已完成。
- 完成后校验完整 SHA-256，再原子移动到目标路径，删除 `.partial` 与 sidecar。
- 失败时保留 `.partial` 供下次续传；若全文件哈希不匹配，删除 `.partial`，下次从头开始。
- 目标文件已存在且校验失败时不覆盖，这是测试覆盖的行为。

旧版 `/api/files` 仍保留，供旧客户端、网页和直连回退使用。

### 6.3 SSE 与 UI

- `RelayClient.WatchAsync` 断线后每 5 秒重连；事件只是“有变化”的信号，客户端收到后重新 `GET /api/items`。
- 网页备用 UI 不订阅 SSE，连接成功后每 10 秒轮询。
- 共享 UI 采用 MVVM：`MainViewModel` 持有连接、剪贴板、发送/接收、设置与列表状态，并暴露可绑定命令；`MainView.axaml.cs` 只保留拖放回调和 `AvaloniaUserInteraction` 的构造。`ConnectAsync` 先 `GetItemsAsync` 成功再替换旧客户端；`RunSafeAsync` 统一处理异常；`_connectGate/_refreshGate/_fileGate` 防止重入；`_sessionEpoch` 丢弃旧会话的迟到结果。文件路径与 staging 规则在 `TransferFilePlan`，Avalonia 文件适配在 `TransferFileService`，进度行状态在 `TransferRow`。
- 文件发送：发现同房间 peer 时走局域网直连并登记元数据，否则走 v2/旧版中继。
- 接收：中继记录走 HTTP（支持续传），直连记录走局域网 TCP；成功后统一确认接收。
- 文本界面显示最近 10 条，服务端保留最近 200 条。

### 6.4 传输进度与重试

```mermaid
sequenceDiagram
    participant C as RelayClient/LanPeerService
    participant R as TransferRow（UI 记录）
    participant U as 用户
    C-->>R: IProgress<TransferProgress>{Transferred,Total,Resumed,Compressed,Legacy}
    R->>R: 节流后 Dispatcher.UIThread.Post 更新进度条/百分比/速度/剩余时间
    alt 用户点击取消
        U->>R: 取消
        R->>C: TransferToken.Cancel()
        C-->>R: OperationCanceledException
        R->>R: 标记“已取消”，保留 .partial 以便续传
    else 失败
        R->>R: 记录 LastError，显示“重试”
        U->>R: 重试
        R->>C: 以新 TransferToken 重新下载（复用 .partial）或重新上传（复用会话）
    end
```

- `TransferAssistant.Core/TransferProgress.cs` 是唯一的进度模型：`Transferred`/`Total` 为逻辑载荷字节，`Resumed` 是本次尝试前已有字节，`Compressed` 为压缩后线上字节（0 表示不可测量），`Legacy` 表示服务端只支持旧接口。
- `TransferAssistant/Views/TransferRow.cs` 的 `TransferRow` 按记录维护状态：`Begin` → `Report` → `Complete`/`Fail`，`UpdateDetail` 写文件大小/传输方式/状态，`LastError` 供重试提示，`TransferToken` 是该记录的取消令牌。
- 取消后保留 `.partial` 与 sidecar，重试时 `DownloadAsync` 会从已下载字节处 `Range` 续传；上传重试会重新 `POST /api/v2/uploads` 并跳过 `uploadedChunks`。
- 局域网直连没有断点续传，取消或失败后重试会从头开始。

## 7. 局域网直连

```mermaid
sequenceDiagram
    participant A as 发送端
    participant N as 局域网广播
    participant R as 接收端
    A->>N: UDP 5078 每 5 秒广播 "roomId|deviceId|tcpPort"
    N-->>R: 同房间且不同 deviceId 的公告
    R->>R: 记录 peer（20 秒 TTL）
    A->>R: POST /api/direct-files 登记元数据（经服务器）
    R->>A: TCP 连接，发送 64 字节摘要 + 16 字节文件 GUID
    A->>R: 固定时比较摘要；命中则返回长度 + 文件字节
    R->>R: 写 .partial-*，校验 SHA-256 后原子移动并确认接收
```

- `LanPeerService` 绑定 UDP 5078，广播 `$"{roomId}|{deviceId}|{port}"`；只接受同房间、非本机、端口合法的公告。
- 直连 TCP 使用系统分配端口；发送端必须在线且源文件可读，否则 UI 回退中继。
- 直连没有传输加密，也没有断点续传；完整性依赖 SHA-256。
- 没有“接收端失败后自动回退中继”的已实现逻辑。

## 8. 平台差异

| 平台 | 剪贴板 | 文件 | 备注 |
| --- | --- | --- | --- |
| Windows | 消息窗口 + `AddClipboardFormatListener` | 选择器、拖放、保存 | 主要验证平台 |
| Linux | X11 XFixes | 同桌面端 | Wayland 未实现 |
| Android | 前台监听本地复制；API 29+ 后台不能读取本地剪贴板 | 选择器、直连/中继接收 | 前台服务 `DataSync`；后台写剪贴板需真机验证 |
| Browser WASM | Avalonia 浏览器后端 | 受沙箱限制 | 独立项目，不在 `.sln` |
| 网页备用 UI | 优先 `navigator.clipboard.writeText`，失败回退 `execCommand` | 仅中继；直连记录只读 | 非安全上下文禁用连接 |

网页文本与文件名全部用 `textContent`/`createElement` 渲染，没有 `innerHTML` 汇聚点；静态响应没有 CSP，属于纵深防御缺口。

## 9. 安全与部署要点

- 远程默认地址使用 HTTPS + 固定证书指纹；换证书必须同时更新 `ServerDefaults.CertificateSha256` 并重新分发客户端。
- 公网必须 HTTPS；HTTP 只用于 loopback 或私有网段。局域网直连、UDP 公告均明文。
- 明文密钥不写日志、不发 HTTP 头；保存登录态时密钥仍以明文 JSON 存在本机（Linux 0600）。
- `deploy/server.pfx`、私钥和证书密码不能提交或写入日志；`deploy/` 已被 `.gitignore` 忽略。
- 当前没有端到端加密、设备撤销、限速、审计、房间删除或多实例协调。

## 10. 文档与代码不一致清单

| 位置 | 原文陈述 | 实际代码 | 处理 |
| --- | --- | --- | --- |
| `ppt随记.txt:64` | 网页端不调用浏览器剪贴板 API | `wwwroot/app.js` 优先 `navigator.clipboard.writeText`，失败回退 `execCommand` | 产品报告过时；功能保留，页面提示如实说明 |
| `README.md:14` | 原“Android 列表可下拉刷新” | 代码只有刷新按钮，没有下拉手势 | 已改为“Android 列表使用刷新按钮刷新” |
| `deploy/server-web/` | 旧网页副本（仅文本、无文件页） | 真实源码是 `TransferAssistant.Server/wwwroot/` | 旧副本不参与构建，禁止作为部署依据 |
| `ppt随记.txt` 关于断点续传/去重的描述 | 未描述 v2 | 当前实现 v2 分块上传、下载续传、gzip、去重、配额和清理 | 以本文和测试为准，产品报告待更新 |

## 11. 当前行为与路线图

已实现：

- 摘要 + 房间隔离；文本原文往返；SSE 变更通知；最近 200 条记录。
- 旧版单请求中继；v2 4 MiB 分块、gzip、可续上传、文件级去重、房间配额、TTL 清理。
- 下载 Range + `.partial`/sidecar 续传 + SHA-256 校验 + 原子替换。
- 自适应并发、旧协议自动回退、HTTP/3 显式启用。
- 局域网发现与直连、Windows/X11 剪贴板、Android 前台服务、网页备用 UI。
- `/healthz`、`/readyz`、损坏房间 JSON 隔离、JSON 错误体、请求体端点级上限。

仍属路线图（**未实现**）：

- 设备管理与撤销、端到端加密、系统密钥链。
- 按房间/来源的限速、审计日志、房间删除、多实例协调与存储并发保护。
- 直连加密、公告签名、直连断点续传。
- 网页 CSP/安全响应头；Android/Linux/Browser 的真机/桌面验收。

## 12. 构建、运行与验证

环境要求：.NET 8 SDK；Android 需要 Android workload 与 SDK。定向构建命令：

```powershell
dotnet build TransferAssistant.Server/TransferAssistant.Server.csproj
dotnet build TransferAssistant.Desktop/TransferAssistant.Desktop.csproj
dotnet run --project TransferAssistant.UnitTests
dotnet run --project TransferAssistant.IntegrationTests
```

单元测试是 xUnit v3 控制台程序，使用项目内置的 in-process runner；不要用 `dotnet test`（本机 VSTest 枚举进程会被拒绝）。集成测试是控制台程序，不是 xUnit；需要先构建 **Debug** 服务端 DLL，并占用 TCP 5089（第二个测试服务端 5090）与 UDP 5078。测试会启动/停止服务端并清理临时目录，通常需要约 20 秒（含 11 秒 TTL 测试）。远程冒烟会访问生产服务，只有明确授权时才运行：

```powershell
dotnet run --project TransferAssistant.IntegrationTests -- remote https://118.25.43.55:5077
```

本次验证（2026-10-26）：

- Server、Desktop 构建成功，0 警告/0 错误。
- 单元测试 **41/41 PASS**（xUnit v3 in-process runner；新增 `MainViewModel` 标签/会话模式测试）。
- 集成测试 **17/17 PASS**：健康/就绪、无密钥 401、文本原文、SSE、32 MiB 中继、v2 gzip 分块/状态/完成/去重、下载 `.partial` 续传、配额与 TTL 清理、超长文本/超大请求体 413、损坏房间恢复、局域网直连、校验失败保护、重启恢复。
- HTTP/3 在本机以自签名证书 + `ENABLE_HTTP3=1` 启动，HTTP/1.1、HTTP/2、强制 HTTP/3 分别返回 200；`RelayClient` 以 `TRANSFER_HTTP3=1` 完成 v2 上传（5 MiB，服务器返回正确 SHA-256）。本机 `curl` 不带 HTTP/2/3 支持，所以协议协商用 .NET `HttpClient` 验证。
- **未验证**：桌面端完整手工交互、Android 真机、Linux 图形会话、生产环境、反向代理下的 Range/分块行为。

## 13. 相关文档

- 项目亮点汇总：[HIGHLIGHTS.md](HIGHLIGHTS.md)
- 不足与改进路线：[GAPS.md](GAPS.md)
- 安全边界与威胁分析：[SECURITY.md](SECURITY.md)
- 仓库约定：[AGENTS.md](../AGENTS.md)
- 用户说明：[README.md](../README.md)
- 产品报告（部分陈述过时）：[ppt随记.txt](../ppt随记.txt)
