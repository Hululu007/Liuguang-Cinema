# 验证与发布

## 本地检查

使用 [开发指南](development.md) 的常规 Release 输出。完整发行需使用带对应运行时的安装目录核对捆绑组件。

```powershell
git diff --check
pwsh -File scripts/check-docs.ps1
pwsh -File scripts/run-release-regressions.ps1 -AppDirectory $app
pwsh -File scripts/Test-PageNavigationSmoke.ps1 -AppDirectory $app
```

播放变更另跑 `scripts/run-playback-stress.ps1`，使用可控样片。完整主窗口自动测试另以 `-p:WinUIPlaybackQA=true` 构建，使用独立、未登录且有标识的测试目录。用完重新构建常规 Release。不要打包测试入口。适配器变更核对 Java、仓库、网络边界和真实媒体样本。

## GitHub 预发行

Windows 流水线运行适配包校验时，保持该步骤的 `PYTHONIOENCODING=utf-8`。重定向输出时按系统代码页编码可能导致中文报告写入失败。Java SQLite 回归须用独立进程读回中文路径下的原数据库。

1. 对照上一个公开版本整理 `docs/releases/release-<版本>.md`，同步 Directory.Build.props。核对远端提交、标签与发行状态。确认无敏感内容，检查主文档和经验。
2. 先创建同名、无附件的 Release 草稿，标明预发行。beta 采用完整更新，说明含 `[FORCE-FULL-UPDATE]`。推送目标提交和版本标签，检查 [发布工作流](../.github/workflows/release.yml)。
3. 检查构建、安装、升级、回归及附件上传。用 `scripts/archive-release.ps1 -Tag <标签>` 归档到本机 `artifacts/installers`。逐项验证安装包、便携包、适用的增量包和 SHA-256。完整更新不得混入增量包。
4. 只有验证通过才公开，核对远端提交、标签、预发行标志与下载文件。失败保留草稿和日志，避免改写公开标签或覆盖其他版本。撤回后明确基线，验证保留版本仍可下载。

更多细节见 [构建与归档](项目经验/专题/development.md) 和 [签名与系统提示](项目经验/专题/smart-app-control.md)。

安装器的共用逻辑位于 `installer/Common.iss`。完整和增量脚本共享关闭进程、文件锁及安装边界检查。发布流水线检查六份主文档和链接、七份内置适配包、Java 目录兼容、中继生成物、升级与安装后回归。外部参考包未配置时只执行不需要该资源的 Java 组，不能计作完整的外部协议实测。详见 [旧版恢复与升级](项目经验/旧版恢复与升级.md)。
