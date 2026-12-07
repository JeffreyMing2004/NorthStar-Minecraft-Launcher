# 1Panel .NET 联机服务部署

当前中继使用 ASP.NET Core 10，提供 `/v1/frpc/health`、节点清单、创建房间、房间公开信息、房主心跳与关闭房间。协议与现有公开 frpc 客户端兼容，最多同时租用 28 条互斥隧道。

在仓库根目录运行 `./scripts/Package-Relay.ps1`，输出公开模板包到 `target/relay-packages`。部署包包含 C# 源码、Dockerfile、Compose、反向代理片段和示例节点池。使用 `-IncludePrivateCatalog` 会包含私有节点凭据，仅用于自己的服务器，不应公开上传。

解压部署包，将真实映射池放在 `relay-data/frpc-nodes.json`，在 1Panel Compose 中使用包内 `docker-compose.yml`。构建使用 `mcr.microsoft.com/dotnet/sdk:10.0`，运行时使用 `mcr.microsoft.com/dotnet/aspnet:10.0`，不需要 Rust、Cargo 或系统 OpenSSL 开发包。

容器使用主机网络，服务绑定 `127.0.0.1:17630`。通过同一主机的 OpenResty/1Panel 提供 HTTPS，两个主备域名应反向代理同一个中继实例，不能分别使用不共享状态的节点池。

中继的公开节点响应不返回 FRP 用户凭据。创建房间返回一次性的房主管理令牌；只有持有该令牌的客户端可以心跳和关闭房间。90 秒未心跳释放租约。加入游戏仍遵循 Minecraft 本身的账号验证和服务器权限。

本地回归运行 `./scripts/Test-Relay.ps1`，验证服务就绪、28 个独占租约、上限、公开字段、越权关闭、心跳和释放。Docker 镜像与公网隧道仍需在部署环境验证。

ASP.NET Core 入口也兼容旧版 HTTP 长轮询中继、成员管理文件与连接票据。使用 `--access /data/members.json` 启用旧协议，可与 `--catalog` 同时使用。成员管理命令、WinUI 连接入口与验证范围见 [迁移说明](../../winui-migration.md)。