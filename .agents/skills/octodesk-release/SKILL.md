---
name: octodesk-release
description: 发布 OctoDesk 新版本，递增版本、提交当前全部变更、推送标签并触发 macOS 安装包构建。用户要求发布或调用此技能时使用。
---

# OctoDesk 发布

用户调用此技能或要求执行发布，即授权本次将当前全部变更提交并推送、创建版本标签及 GitHub Release。默认将 `src/OctoDesk.App/OctoDesk.App.csproj` 中的三段版本号递增补丁号。用户明确指定版本时使用该版本。

1. 检查 `git status`、当前分支和远程地址，确认工作区中的全部变更均属于用户要求发布的内容。检查是否存在秘密或意外生成文件，发现时先处理，不能提交秘密。不要清理或覆盖用户文件。
2. 执行 `git fetch origin --tags`，确认分支可正常推送、目标标签和 Release 均不存在。若正在合并且没有未解决冲突，提交时保留合并状态。存在冲突、远程不接受非强制推送或标签冲突时停止并报告，不强推、不覆盖标签。
3. 递增项目文件中的 `<Version>`，检查版本与预定标签一致。按仓库要求执行构建、测试与差异检查。
4. `git add -A`，提交全部变更，提交信息使用 `release: vX.Y.Z`；创建带注释的 `vX.Y.Z` 标签。
5. 使用普通 `git push origin HEAD` 推送当前分支，再推送标签 `git push origin vX.Y.Z`。标签推送触发 `.github/workflows/release.yml` 构建并创建 GitHub Release。Release 的显示名称必须使用版本标签 `vX.Y.Z`，与项目版本及 Git 标签一致，不能使用默认标题或提交说明。不要等待 Actions 完成，汇报提交、标签、工作流链接和任何失败。

工作流需要仓库 Actions secret `OCTODESK_APP_SIGNING_KEY`，值为稳定的 P-256 PEM 私钥。macOS 系统签名与公证凭据另行配置前，生成的安装包未签名和公证。标签推送成功后不得重复创建 Release。若推送失败，保留本地提交和标签供用户处理。
