# .NET 部署镜像

当前 Dockerfile 默认使用 `mcr.microsoft.com/dotnet/sdk:10.0` 与 `mcr.microsoft.com/dotnet/aspnet:10.0`。Compose 可通过 `NSCL_DOTNET_SDK_IMAGE` 和 `NSCL_RUNTIME_IMAGE` 指定可访问的同版本镜像源。

此构建不使用 Cargo 镜像或 Rust 工具链。原 `.cargo/config.toml` 位于 `legacy/rust/.cargo`，仅影响迁移前参考项目。

腾讯云 Docker 镜像加速配置示例仍可参考包内 `docker-daemon.tencent.example.json`。MCR 镜像应使用能够访问其上游或维护同版本镜像副本的镜像仓库；切换镜像时保留 .NET 主版本 10，不将 Linux 中继运行时替换为 Windows 镜像。