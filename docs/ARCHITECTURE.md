# 枫屿网盘架构

一个 ASP.NET Core 8 进程提供网页和同源 API，一个存储目录对应一个私人空间。浏览器直接连接服务端。服务端不做设备发现或点对点传输，不依赖云端账户。

## 组件

| 文件 | 职责 |
| --- | --- |
| TransferAssistant.Server/Program.cs | Kestrel、监听地址、请求大小、登录限流、API 路由以及过期分块清理 |
| Access.cs | 本地密码初始化、重设、校验、会话和退出 |
| DriveStore.cs | 目录关系、列表快照、读取、重命名、移动、删除、索引替换、事件推送 |
| UploadManager.cs 和 UploadProtocol.cs | 流式写入、容量预留、分块会话、校验和去重 |
| wwwroot/ | 登录、列表、分类搜索、上传队列、文本中转、预览与手机布局 |
| TransferAssistant.IntegrationTests/ | 启动真实服务进程，在随机回环端口上进行端到端 HTTP 测试 |

## 请求流程

静态资源采用公开白名单。探针为 `GET /healthz` 和 `GET /readyz`。所有业务接口属于 `/api` 路由组，默认要求服务器会话。只有登录可匿名访问。所有写请求（包括登录）需要 `X-Drive: 1`，JSON 请求需指定 `Content-Type: application/json`。

| 方法及路径 | 用途 |
| --- | --- |
| POST /api/login | 提交 password 和可选布尔值 remember。默认返回 JSON 字段 token，后续请求使用 Authorization: Bearer。仅当 remember 为 true 时返回 204 并下发 24 小时会话 Cookie |
| POST /api/logout | 撤销当前会话，关闭其订阅 |
| GET /api/items | 返回 items、usedBytes、quotaBytes、maxFileBytes |
| GET /api/events | SSE 就绪与变化信号。网页合并短时间连续通知后刷新列表 |
| POST /api/folders | 提交 name 和可选的 parentId 创建文件夹，返回新条目 |
| PATCH /api/folders/{id} | 提交 name 修改文件夹名，保持 ID 和子项关系 |
| POST /api/items/move | 提交 ids 数组和目标 parentId，移回根目录时显式传 null。整批校验后一次提交 |
| POST /api/files?name=...&parentId=... | 接收原始文件字节，需要 Content-Length，文件名使用 URL 编码，parentId 可省略 |
| GET /api/files/{id} | 附件下载，支持 Range |
| GET /api/files/{id}/preview | 限定为白名单图像、音频和视频格式 |
| POST /api/files/{id}/ticket | 已登录时获取仅可用于该文件下载的临时 url，指定 preview=true 则仅可预览。支持 Range，闲置 5 分钟或会话结束即失效 |
| PATCH /api/files/{id} | 提交 name 字段，仅更改显示名称 |
| POST /api/text | 提交 text 字段，原文以 UTF-8 保存 |
| GET /api/text/{id} | 读取完整纯文本 |
| DELETE /api/items/{id} | 删除文本、文件或空文件夹，非空文件夹返回 409 |
| GET /api/v2/capabilities | 分块能力与限制 |
| POST /api/v2/uploads | 按目标目录 parentId、文件名、大小、整文件 SHA-256 创建或复用上传会话 |
| GET 或 DELETE /api/v2/uploads/{id} | 查询或取消上传会话 |
| PUT /api/v2/uploads/{id}/chunks/{index} | 写入 4 MiB 分块，可选 gzip 和 X-Chunk-Sha256 |
| POST /api/v2/uploads/{id}/complete | 合并、校验整文件，成功后提交索引 |

网页默认只在当前页面内存中持有会话，使用 fetch 读取事件流。浏览器原生下载和媒体预览无法自定义认证头，此时由页面按需申请限于单个 GET 路径的票据，URL 不包含会话标识。勾选“记住密码”时，浏览器直接使用 Cookie 访问资源。

网页通过 XMLHttpRequest 直接发送 File 对象，最多并行两个任务。排队中与传输中均可取消，失败可重试，已完成的任务可移除。网页重试重新上传整个文件。分块会话的恢复、去重和压缩由单独的 v2 API 提供，与网页使用同一套认证。

文件和文件夹使用可空的 parentId 指定上级，省略或 null 表示根目录，旧索引和旧分块会话兼容此规则。网页入队时固定目标，分类视图跨目录浏览，上传回到根目录。分块会话持久化并返回 parentId，只在同一目录内复用相同内容。流式与分块上传都在提交索引时再次检查目标，已删除的目标返回 404。

## 存储约束

- 进程持有 `drive/.lock` 独占文件句柄。一个目录仅由一个服务实例写入。索引损坏时停止启动，避免空索引覆盖原数据。
- kind 为 folder 的条目只存于索引，fileName 为目录名，size 为零。目录名去掉首尾空白，同一父级下忽略大小写判重。移动只更新父级引用，禁止移入自身或后代。文本中转保持独立。
- 仅使用服务端生成的 GUID 构造内容路径。文件和文本都计入容量，空文件合法。列表中最多包含每条文本开头的 240 个 UTF-16 代码单元，遇到代理对缩短一个单元。展开和复制时按需加载完整正文。
- 列表按新到旧保存。写操作在锁内构造新列表，写入临时索引并替换后再发布事件。删除先替换索引再删除实体，删除出错时尝试恢复旧索引。索引操作与文件系统操作之间若发生断电可能留下未引用的内容文件。
- 当前单次返回完整元数据列表，筛选和排序在浏览器中完成。适用于个人中转，数据量较大时可再引入分页和增量索引。
