# 枫屿网盘

只在存放文件的电脑上运行一个服务。手机、平板和其他电脑用浏览器访问，输入同一个密码即可看到同一份文件与文本。无需用户名、注册、客户端或外部数据库。

## Windows 快速开始

1. 解压整个 Windows x64 压缩包到固定的可写目录，保留 `wwwroot` 和程序的相对位置。自包含版无需另装 .NET。
2. 双击 **启动网盘.cmd**。第一次在服务器窗口输入两次新密码，每次按回车确认。输入不回显。密码为 8～256 位，大小写和前后空格均保留。
3. 保持窗口打开。本机浏览器打开 `http://127.0.0.1:5077`。其他设备连到同一个可信局域网，用浏览器打开窗口列出的局域网地址，输入密码。
4. 停止时在服务器窗口按 Ctrl+C。需要修改或忘记密码时，先停止服务，双击 **重设密码.cmd**，按提示设置后重新启动。文件和文本保持不变，所有浏览器需要重新登录。

直接双击 `TransferAssistant.Server.exe` 默认仅本机可用。启动脚本使用 `--lan`，监听本机及检测到的私有 IPv4 地址。若有多块网卡，选择与手机在同一网络的地址。若连不上，请检查 Wi-Fi 是否隔离设备，以及服务器防火墙是否允许来自该局域网的 TCP 5077。更换网络后重新启动服务。

**请勿把局域网 HTTP 端口直接映射到公网。** HTTP 会明文传输密码、会话、文件和文本。需要跨网络访问时使用受信任的 HTTPS 证书或可信的加密专用网络。程序不会自动修改防火墙、路由器或远程服务器。

## 使用

- 在“全部文件”里点“新建文件夹”，进入后可以继续新建。点击顶部路径中的任一级可返回，例如 `全部文件\旅行\照片`。搜索范围为当前目录。旧版文件默认位于根目录。
- 勾选文件或文件夹后点“移动到”即可整理已有内容。文件夹可以改名，同级文件夹名称不能重复。只能删除空文件夹。
- 点击“上传文件”或将文件拖到页面，可一次上传多个文件到当前目录。切换目录不会改变排队或重试任务的目标。网页直接流式上传，支持取消，重试会从头开始。同名文件分别保留。
- 图片、文档、视频、音频等分类汇总所有目录的文件，可按文件名搜索、排序，切换列表或网格。分类页和文本页拖入的文件存到“全部文件”根目录。点击支持预览的图片、音频、视频文件名即可打开，实际播放格式由浏览器决定。
- 用行末图标下载、重命名、删除。可勾选多项批量删除。**删除确认后立即移除，没有回收站。** 文件和文本不会因为记录数增加而自动淘汰。
- 打开“文本中转”，输入或粘贴后点击发送，或按 Ctrl / ⌘ + Enter。支持展开、复制、删除和搜索摘要。每条最多 1,000,000 个 UTF-16 代码单元。浏览器拒绝剪贴板访问时可手动复制。
- “记住密码”默认不勾选，登录仅在当前页面有效，刷新或关闭后需重新输入密码。勾选后，浏览器用 Cookie 保存随机会话标识，最多 24 小时内可自动登录。网盘不会将密码写入 Cookie。
- 两种登录方式的会话最长均为 24 小时。退出会撤销当前会话，重启服务会让所有会话失效。其他在线设备通过事件流更新，也可以点刷新。

## 存储和备份

默认在程序旁的 `storage/drive/` 保存加盐密码哈希 `password.json`、索引 `items.json`、以 GUID 命名的文件和文本原文，以及临时分块目录 `uploads/`。**数据内容以原文存储**，请仅授予服务器运行账户必要的读写权限。停止服务后备份整个 `storage` 目录。升级时保留数据目录，避免用新包覆盖它。

迁移时先等上传完成，再停止旧服务。将整个数据根目录复制到新服务器，保持其下的 `drive/` 层级，授权新服务账户读写。使用支持文件夹的同版或更新程序，首次启动前确认 `STORAGE_DIR` 指向包含 `drive` 的目录，默认是程序旁的 `storage`。文件夹层级保存在 `items.json` 中，单独复制文件内容会丢失名称和目录关系。开机任务、反向代理、域名和证书需在新服务器另行配置。确认登录、目录和下载正常后再清理旧机。

旧版多密钥空间不会自动合并。即便沿用原 `STORAGE_DIR`，新服务只读写其下的 `drive/` 子目录。旧版客户端及其密钥不能登录新服务。升级前请备份旧数据，并用旧服务导出需要保留的文件和文本，再通过新网页上传。

## 从源码运行

需要 .NET 8 SDK。以下命令从包含 `TransferAssistant.sln` 的目录执行。

```powershell
dotnet run --project TransferAssistant.Server -- --lan
```

仅本机使用时省略 `-- --lan`。重设密码用 `dotnet run --project TransferAssistant.Server -- --set-password`。源码运行时默认数据目录为 `TransferAssistant.Server/bin/Debug/net8.0/storage`，长期运行建议把 `STORAGE_DIR` 设为程序外的固定绝对路径。

### 可选环境变量

| 变量 | 默认值 | 含义 |
| --- | --- | --- |
| STORAGE_DIR | 程序旁的 storage | 数据根目录，实际数据在其下的 drive 目录 |
| DRIVE_PASSWORD | 无 | 无交互初始化或执行 --set-password 时使用。已有密码时正常启动忽略此值，设置完成后请移除该环境变量 |
| LISTEN_URL | http://127.0.0.1:5077 | 自定义监听地址，优先于 --lan。多个地址以分号分隔 |
| TLS_CERT_PATH | 无 | 指定服务器 PFX 后通过 HTTPS 监听所有网卡的 5077 端口，忽略 LISTEN_URL 和 --lan |
| TLS_CERT_PASSWORD | 无 | 加密 PFX 的密码 |
| MAX_FILE_BYTES | 2147483648 | 单个文件大小上限，默认 2 GiB |
| ROOM_QUOTA_BYTES | 10737418240 | 全部目录的文件与文本共享的容量，默认 10 GiB，网页显示 10 GB |
| MIN_FREE_BYTES | 1073741824 | 上传前预留的磁盘空间，默认 1 GiB |
| UPLOAD_TTL_SECONDS | 86400 | 分块会话过期时间，最小 5 秒 |
| CLEANUP_INTERVAL_SECONDS | 300 | 过期分块清理周期，最小 5 秒 |
| ENABLE_HTTP3 | 关闭 | 设为 1 / true / yes 且已配置证书时启用，需主机支持 QUIC |

## 构建与测试

```powershell
dotnet build TransferAssistant.sln -m:1
dotnet run --project TransferAssistant.IntegrationTests --no-build
node --check TransferAssistant.Server/wwwroot/app.js
dotnet publish TransferAssistant.Server -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o ../YunyuDrive-win-x64
```

服务端使用 ASP.NET Core 8 和原生 HTML、CSS、JavaScript。网页资源随构建复制，不需要 Node.js 才能运行。更多内容见 [架构说明](docs/ARCHITECTURE.md) 和 [安全说明](docs/SECURITY.md)。
