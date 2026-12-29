# GitCacheCleaner 复用与许可审计

P0-02 的建议是使用本机 Git for Windows，按需调用 Git LFS 和 git-sizer。其余工具仅供参考或排除。首版不捆绑这些工具，不移植上游代码。本次只做静态核查，项目自身的 MIT 许可仍为提议，尚未完成发行合规审查。

依据为[项目开发手册](../GitCacheCleaner｜项目开发手册与分步提示词.md) P0-02 和[调研原稿](../GitCacheCleaner｜专业调研、开发计划与完整%20Codex%20提示词.md)第三、五节。按 P0-01 的环境记录选择 Windows Git 和 LFS 基线。git-sizer 当时未检出，其余参考版本仅用于定位证据。下列版本不代表最低支持版本或最新版。

## 固定版本与证据

表中链接指向同一行指定版本的原始文件。测试链接用于复查上游用例，本次没有运行这些测试。

| 项目 | 版本或提交 | 许可文件 | 源码入口 | 测试入口 |
| --- | --- | --- | --- | --- |
| [Git](https://github.com/git/git) | `v2.56.1` | [GPL v2 限定版本](https://github.com/git/git/blob/v2.56.1/COPYING) | [gc.c](https://github.com/git/git/blob/v2.56.1/builtin/gc.c) | [t6500-gc.sh](https://github.com/git/git/blob/v2.56.1/t/t6500-gc.sh) |
| [Git for Windows](https://github.com/git-for-windows/git) | `v2.56.1.windows.2` | [Git 核心 GPL v2 限定版本](https://github.com/git-for-windows/git/blob/v2.56.1.windows.2/COPYING) | [mingw.c](https://github.com/git-for-windows/git/blob/v2.56.1.windows.2/compat/mingw.c) | [t6500-gc.sh](https://github.com/git-for-windows/git/blob/v2.56.1.windows.2/t/t6500-gc.sh) |
| [Git LFS](https://github.com/git-lfs/git-lfs) | `v3.8.1` | [MIT](https://github.com/git-lfs/git-lfs/blob/v3.8.1/LICENSE.md) | [command_prune.go](https://github.com/git-lfs/git-lfs/blob/v3.8.1/commands/command_prune.go) | [t-prune.sh](https://github.com/git-lfs/git-lfs/blob/v3.8.1/t/t-prune.sh) |
| [git-sizer](https://github.com/github/git-sizer) | `v1.5.0` | [MIT](https://github.com/github/git-sizer/blob/v1.5.0/LICENSE.md) | [git-sizer.go](https://github.com/github/git-sizer/blob/v1.5.0/git-sizer.go) | [git_sizer_test.go](https://github.com/github/git-sizer/blob/v1.5.0/git_sizer_test.go) |
| [git-reclaim](https://github.com/michael-borck/git-reclaim) | `e7f5a175f69d0d3f75ff0afb6b936dff4aba7da8` | [MIT](https://github.com/michael-borck/git-reclaim/blob/e7f5a175f69d0d3f75ff0afb6b936dff4aba7da8/LICENSE) | [cli.py](https://github.com/michael-borck/git-reclaim/blob/e7f5a175f69d0d3f75ff0afb6b936dff4aba7da8/src/git_reclaim/cli.py) | [test_cli.py](https://github.com/michael-borck/git-reclaim/blob/e7f5a175f69d0d3f75ff0afb6b936dff4aba7da8/tests/test_cli.py) |
| [Git Extensions](https://github.com/gitextensions/gitextensions) | `v7.2.1` | [GPL v3 文本](https://github.com/gitextensions/gitextensions/blob/v7.2.1/LICENSE.md) | [GitModule.cs](https://github.com/gitextensions/gitextensions/blob/v7.2.1/src/app/GitCommands/Git/GitModule.cs) | [GitModuleTests.cs](https://github.com/gitextensions/gitextensions/blob/v7.2.1/tests/app/UnitTests/GitCommands.Tests/GitModuleTests.cs) |

## 复用决策

| 项目 | 首版用途 | 排除项与再分发复核 |
| --- | --- | --- |
| Git | 外部 CLI。用 rev-parse、worktree list 定位，count-objects、for-each-ref 和 fsck 诊断。gc 仅作 P0-04 验证候选。 | 不复制实现、不直接改对象、不立即清理。若分发二进制，核查对应源码提供方式、许可文本、修改声明和文件例外。 |
| Git for Windows | 使用已安装的 git.exe，参考 Windows 兼容层。按路径与版本探测，单独验证中文长路径、锁和进程退出。 | 不嵌入安装程序或便携包。GC 测试为通用脚本，无法证明 Windows 兼容性。整包还需逐项核查附带程序、DLL 和运行库。 |
| Git LFS | 可选外部 CLI。用 env 识别媒体目录，离线条件满足后才预览。远端验证与回收留至 P3。 | 不手删媒体、不强制执行、不默认信任 origin。若分发需保留版权及许可声明，并核查编译依赖和附带组件。 |
| git-sizer | 可选只读 CLI。解析 JSON 的历史对象、树及提交统计，区分格式版本。缺失或格式不支持时保留基础分析。 | 不以历史对象大小推算释放量，不自动安装。若分发需保留版权与许可声明，另查 Go 依赖。 |
| git-reclaim | 只借鉴扫描、默认预览、跳过原因、分仓库报告。测试涉及受跟踪目录、链接、未推送提交和标签，可用于设计独立用例。 | 不调用、不移植 purge 或整库删除判断。构建缓存仅统计。若将来引入非破坏性代码，先复核固定提交、保留版权与许可并审查依赖。 |
| Git Extensions | 仅参考仓库状态展示、命令分层及测试组织，WPF 界面独立实现。 | 不复制代码、测试、资源或组件，不 Fork 客户端。引入前另核各文件授权范围、版本选择及对应源码义务，不按 MIT 覆盖。 |

## 其他工具的边界

| 来源 | 允许参考 | 排除项 |
| --- | --- | --- |
| [SmartGit 的 GC 操作说明](https://docs.smartgit.dev/latest/manual/gui/repository/garbage-collection) | 仅研究确认、风险提示和选项组织 | 不复制专有实现、文案、截图或资源，不集成或分发。在线手册版本未固定。 |
| [git-filter-repo](https://github.com/newren/git-filter-repo) | 仅标记为历史重写工具 | 首版无调用、代码复用或分发。未来另行审查版本、许可及历史破坏风险。 |
| [BFG Repo-Cleaner](https://github.com/rtyley/bfg-repo-cleaner) | 仅标记为历史重写工具 | 不提供清理入口，不调用或打包 JAR。未来引入前另查版本、许可及依赖。 |

## 后续验证与待核实项

1. **P0-03 / P0-04** 将工具版本、可执行文件身份和已验证能力分开记录。Git 与 Windows 分支分别留证。用隔离夹具核对 GC 前后 refs、HEAD、stash、reflog、worktree、索引、文件及旧孤立对象。未通过的配置禁止开启写入。
2. **P1** 检查只读命令的配置、外部进程、懒加载及网络副作用。git-sizer 缺失时显示能力不可用，不能把缺失值写成零。
3. **P3** 按 [Git LFS 3.8.1 的 prune 手册](https://github.com/git-lfs/git-lfs/blob/v3.8.1/docs/man/git-lfs-prune.adoc)，prune 不考虑 reflog。单独保护仅在恢复记录中出现的对象，排除共享媒体目录。核对 `lfs.pruneremotetocheck` 与实际端点。验证 `--verify-remote`、`--verify-unreachable`、`--when-unverified=halt` 的组合。只在模拟远端证明候选一致且验证失败时零删除后，才允许启用回收。手册描述不能证明操作具有原子性。
4. **P4** 按实际包清单核对版权人、项目授权、NuGet 依赖、.NET 自包含运行时及第三方声明。若新增第三方代码或二进制，记录来源、版本、校验和、修改内容、依赖、许可证和相应源码交付方式。上述项目及最终包内容均待发行前复核。
