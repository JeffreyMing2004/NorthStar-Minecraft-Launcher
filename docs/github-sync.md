# GitHub 与 CNB 双仓库推送

本仓库是 NorthStar Minecraft Launcher 的主仓库，仍在持续维护；WinUI3 迁移后的框架代码会提交到本仓库。旧版 Rust 源码与构建配置已移至归档仓库，本仓库保留 CNB 到 GitHub 的后备同步流水线与贡献者名单更新流水线。

## CNB 后备同步

`.cnb.yml` 保留 CNB 到 GitHub 的同步任务：普通 push 同步当前分支，tag push 同步标签，页面手动入口用于补推分支和标签。目标地址为 `https://github.com/JeffreyMing2004/NorthStar-Minecraft-Launcher.git`，`force: false`，遇到分叉会失败并保留 GitHub 历史。

流水线凭据从 CNB 密钥仓库文件导入：`https://cnb.cool/JeffreyMing/ci-github/-/blob/main/github.yml`。模板见 [docs/ci/github.yml](ci/github.yml)，`GITHUB_USERNAME` 为 GitHub 账号 `JeffreyMing2004`，`GITHUB_TOKEN` 由仓库维护者保存在密钥仓库；本项目只保留占位模板。

密钥文件中的 `allow_slugs` 使用 CNB 路径 `JeffreyMing/NorthStar-Minecraft-Launcher`，并允许 `push,tag_push,web_trigger_sync` 事件及 `tencentcom/git-sync` 镜像。若更换密钥文件地址，需同步修改 `.cnb.yml` 中三处 `CNB_SECRETS_IMPORTS`。

## 同步失败排查

- **仓库地址或凭据错误**：核对 `.cnb.yml` 的 `GITHUB_SYNC_URL` 与 `CNB_SECRETS_IMPORTS`，并按[密钥模板](ci/github.yml)检查变量名、允许的仓库、分支、事件及镜像。
- **CNB 流水线缺少凭据或引用被拒**：确认密钥仓库文件存在且变量完整；GitHub 账号填 `JeffreyMing2004`，CNB 的 `allow_slugs` 使用 `JeffreyMing/NorthStar-Minecraft-Launcher`。
- **远程历史分叉**：保留 `force: false`，不要强制推送覆盖另一仓库的提交，确认差异后再处理。

不要为排错把真实 token 写入项目文件、提交记录或分享的日志。

## 贡献者名单自动更新

README 的「贡献者」区块与 `CONTRIBUTORS.md` 由 `scripts/update-contributors.sh` 从 git 历史生成，两个托管平台的名单保持一致。

- **定时刷新**：`.cnb.yml` 的 `crontab: 0 4 * * *` 每天 4 点（`Asia/Shanghai`）在 `master` 上重跑脚本，名单有变化才提交，随后由 `push` 流水线同步到 GitHub。
- **手动刷新**：`master` 分支详情页「运行流水线」里的「更新贡献者」按钮，对应 `web_trigger_contributors`。
- **校验**：`bash scripts/update-contributors.sh --check` 只比对不写文件，名单过期时退出码为 1。

邮箱与显示名、CNB 账号的对应关系写在脚本顶部的 `aliases` 表里。新人提交后若显示成邮箱前缀，在表里补一行再手动触发一次即可。

::: tip 定时任务与负责人
CNB 的定时任务以最后修改 `crontab` 配置并推送的用户身份执行，且 `.cnb.yml` 变更才会自动同步定时任务列表。若定时任务列表里看不到 `update-contributors`，到「云原生构建 → 定时任务」选择 `master` 点「同步」。
:::
