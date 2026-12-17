# AGENTS.md

本仓库已按用户要求改为仅服务端的个人网盘。网页是唯一用户界面。使用说明和配置见 README.md、docs/ARCHITECTURE.md 与 docs/SECURITY.md。

## 实现与验证

- .NET 8，服务端使用 ASP.NET Core Minimal API、nullable、implicit usings、C# 12。服务端和控制台集成测试使用 top-level statements。不要引入不必要的框架。
- 服务端网页源码在 TransferAssistant.Server/wwwroot/。随构建复制到输出目录，修改网页后先重新构建。用户可见文案使用中文。
- 从仓库根目录运行 `dotnet build TransferAssistant.sln -m:1`、`dotnet run --project TransferAssistant.IntegrationTests --no-build` 和 `node --check TransferAssistant.Server/wwwroot/app.js`。集成测试为控制台程序，使用独立临时目录、随机回环端口和相同构建配置的服务端。禁止连接生产环境做测试。
- 网页修改要验证电脑和手机布局、密码登录、文件上传下载和删除、文本展开复制、其他设备更新、退出登录。浏览器剪贴板权限或安全上下文受限时保留手动复制路径。上传队列进行中可取消，失败可重试。
- 长任务避免高频轮询日志或 JSON。按阶段或长间隔验证。持续数小时的任务可以提供用户接管方式。

## 约束

- 保持单一私人空间和服务端本地设密。不得重新开放旧的任意密钥登录、局域网直连或匿名业务接口。新增 API 加入受保护的 api 路由组。不要在日志或示例中泄露密码、Cookie、证书密码和私钥。
- 密码和文本保持大小写与首尾空白，文本原样保留 LF、CRLF、制表符、中文和字面 HTML。文本上限 1,000,000 个 UTF-16 代码单元。事件流只推送变化信号。
- 文件和文本保留到主动删除。提交索引时用临时文件替换，保持 GUID 与实体文件一致。不要在启动时合并旧密钥空间。回归测试应包含重启、删除、损坏校验、容量限制和超过 200 条的持久化。
- 保留流式 /api/files、Range 下载和 /api/v2/uploads 分块协议。保持文件大小检查、4 MiB 分块、gzip、SHA-256 校验、配额、去重、TTL 清理和 Sender 字段。修改协议或进度行为时同步更新测试和文档。
- 生产环境使用 HTTPS，可信局域网 HTTP 没有加密。默认仅监听回环。注意 TLS_CERT_PATH 优先于 LISTEN_URL 和 --lan。
- 不要改动 deploy/、旧 release/、存储数据和证书，不要手动编辑或提交 bin/、obj/、storage/、临时备份和构建产物。未经明确授权不得连接生产服务器、运行部署脚本、发布新证书或修改防火墙。
