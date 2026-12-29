# 一、产品决策

**建议立项 GitCacheCleaner（Git 缓存清理器），先做只读分析版，再加安全清理。** 独立 Windows 桌面应用，.NET 10 LTS + WPF，源码拟 MIT，计划在 GitHub 开源。项目名称已确认，GitHub 仓库名建议 git-cache-cleaner；初步公开搜索未发现完全同名项目，发布前仍需核实 GitHub/NuGet/产品名，不能视为商标或注册名已获确认。

开发价值不在重写 Git GC，而是跨仓库诊断、解释可回收空间、可控的一键压缩与安全验证。阿里云 Codeup 的立即清理是服务端 GC，不能将其响应速度直接当作本地基准。普通 GC、LFS缓存回收和历史重写是三件完全不同的事。

# 二、量化依据：实测而非理论回收率

测试日期：2026-12-28。所有仓库都是隔离的模拟数据；使用 Linux 云端测试环境、Git 2.56.1、Git LFS 3.6.1。没有读取或操作 GPrim 的真实仓库。下列值是 Git 目录文件逻辑体积（MiB）；不能等同 NTFS 实际磁盘分配大小，也不能外推实际 Windows 项目耗时。

## 2.1 首轮功能与边界实测

| 场景 | 前 MiB | 后 MiB | 回收率 | 耗时/说明 |
| - | -: | -: | -: | - |
| 相似的12个二进制历史版本，GC | 24.039 | 2.057 | 91.44% | 0.330 s |
| 独立随机大文件仍在可达历史中，GC | 48.042 | 48.045 | −0.006% | 3.376 s |
| 废弃分支仍在 reflog 保护内，GC | 48.042 | 48.045 | −0.006% | 1.702 s |
| 同上，直接 prune=now 仍保留 reflog | 48.045 | 48.045 | 0.00% | 0.309 s |
| 模拟环境放弃无引用 reflog 记录后立即回收 | 48.044 | 0.029 | 99.94% | 0.039 s，另有过期操作 |
| LFS 远端验证完成，回收不再需要的本地缓存 | 36.000 | 12.000 | 66.67% | 0.231 s（本地模拟远端） |

原普通 GC 与测试后的 Git 引用、HEAD、工作区状态一致，Git 完整性检查通过。第五项刻意放弃恢复记录，属于危险操作示例，不是产品默认行为。LFS 老版本的本地对象删除后可能需要网络复取；测试的本地模拟远端仍保有 36 MiB，不是互联网性能数据。

## 2.2 重复基准：普通 GC 与 aggressive GC

固定种子生成样本：每个样本 8 个 8 MiB 的二进制版本，分别模拟仅少量字节变化以及每版完全独立随机数据。Git 2.56.1，pack.threads=2（环境可见 9 个逻辑 CPU），每种操作在独立同样的副本上重复 3 次，共 12 次。包含正常 GC 与 aggressive GC 两种模式；只统计原生命令运行时间，不计创建测试副本与后置检查。

| 样本 / 方法 | 前 MiB | 后 MiB | 回收率 | 中位数 秒 | 耗时范围 秒 |
| - | -: | -: | -: | -: | -: |
| 相似对象 / 普通 GC | 64.050 | 8.082 | 87.38% | 0.989 | 0.906–1.111 |
| 相似对象 / aggressive GC | 64.050 | 8.082 | 87.38% | 0.891 | 0.796–1.009 |
| 独立随机历史 / 普通 GC | 64.050 | 64.053 | −0.005% | 8.378 | 8.343–9.386 |
| 独立随机历史 / aggressive GC | 64.050 | 64.053 | −0.005% | 7.320 | 6.610–8.245 |

12次结果均检查了引用、HEAD、提交数量和工作区状态一致，git fsck --full 通过。两个模式在相同样本上最终逻辑体积相同；深度压缩在本小样本里没有额外空间收益。时间差不足以说明哪个模式普遍更快，不能将这些数据当作大型真实仓库的性能保证。测试未测峰值磁盘或内存；正式 Windows 基准应补测。默认用压缩保留策略的候选命令也需在阶段 P0 单独验证。

**结论：** 同一种清理引擎可能释放超过 87% 的空间，也可能几乎无收益。历史中仍然可达的大文件、恢复记录、独立 LFS 存储需要不同的判断。必须先分类诊断，不能承诺统一的回收率。未来产品性能用同一夹具对照原生 CLI，不跟不同大小的库或服务端 GC 比速度。

# 三、开源项目复用矩阵

| 项目 | 许可证与角色 | 实际采用 | 不采用 |
| - | - | - | - |
| [Git](https://github.com/git/git) / [Git for Windows](https://github.com/git-for-windows/git) | GPLv2；核心引擎 | 外部已安装 git.exe、GC、对象统计、路径定位、fsck | 重写算法、直接删除对象、不经授权捆绑发行 |
| [Git LFS](https://github.com/git-lfs/git-lfs) | MIT；另有依赖许可 | LFS目录检测、dry-run、指定远端验证和 prune | 默认 force、直接删缓存、远端删除 |
| [git-sizer](https://github.com/github/git-sizer) | MIT；4.1k stars，521 commits（12-28公开快照） | JSON健康度统计、最大对象与结构诊断，可选外部进程 | 把逻辑历史大小当实际可回收字节 |
| [git-reclaim](https://github.com/michael-borck/git-reclaim) | MIT；0 stars，9 commits（12-28公开快照） | 参考根目录扫描、默认预览、按仓库统计、JSON；经审计可选择复用 | 未经审查直接运行删除逻辑，或自动删仓库 |
| [Git Extensions](https://github.com/gitextensions/gitextensions) | [GPLv3](https://github.com/gitextensions/gitextensions/blob/master/LICENSE.md)；8.7k stars，约17.5k commits | Windows/C#界面和交互作为参考 | 把整个应用Fork或复制GPL代码到MIT项目 |
| [SmartGit](https://docs.smartgit.dev/latest/manual/gui/repository/garbage-collection) | 商业工具；功能对标 | GC 对话框、查看可回收提交、LFS 清理的交互模式 | 复制专有实现 |
| [git-filter-repo](https://github.com/newren/git-filter-repo)、[BFG](https://github.com/rtyley/bfg-repo-cleaner) | 独立历史重写工具 | 未来高级诊断或历史治理方案参考 | 首版自动重写历史 |

星数与提交数只是当日公开可见的项目规模线索，不等于质量、风险或运行效果。复用前必须固定版本、审查源码和测试并记录许可。独立 CLI 方式更利于维护和合规：新界面采用 MIT，自身不捆绑 Git 二进制；实际再分发前需审查所有许可。

# 四、技术与开发计划

采用 .NET 10 LTS（Microsoft 官方支持到 2028-11-14）、C# 14、WPF、MVVM、独立 Core/Infrastructure/App/Test。首发 Windows 11 x64，兼容范围以受支持系统实测为准。默认本地，无登录、网络服务、后台监控和遥测，Git 依赖检测，采用可信路径的官方 CLI。原生 Git、LFS 执行删除或压缩；GitCacheCleaner 负责用户体验、数据解释、安全政策和结果验证。参考 [Microsoft .NET 支持周期](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) 与 [Desktop SDK](https://learn.microsoft.com/en-us/dotnet/core/project-sdk/msbuild-props-desktop)。

| 阶段 | 内容 | 验收门槛 | 初估人日 |
| - | - | - | -: |
| P0 调研设计 | 源码/许可审计、接口契约、原生命令安全夹具 | 确认复用版本、命令与边界 | 1–2 |
| P1 只读 MVP | 多仓库发现、大小与风险分类、WPF、JSON/CSV | 扫描不改仓库、不主动联网；正确去重和未知状态 | 3–5 |
| P2 安全压缩 | 确认、队列、互斥、磁盘预检、默认压缩/常规过期回收 | 真实引用及工作区不变，模拟测试通过 | 3–5 |
| P3 LFS | 候选预览、指定权威远端校验、失败拦截 | 无法确认对象不删；共享缓存排除 | 2–4 |
| P4 验收与发行 | Windows 实测、性能报告、便携包、开源文档/CI | 实机启动、测试通过、许可齐全 | 2–4 |

合计 11–20 人日是单开发人员从调研到首版候选的规划估算，不是历史数据或 AI 的交付承诺。严格按 P1 验收后决定 P2/P3；不以频繁增加功能取代可验证的数据安全。实际执行和发布前仍由用户授权。

## 4.1 验收数据与风险边界

- 数据指标：Git对象、Git元数据、LFS独立存储、工作区与其中构建缓存的逻辑字节；可测的磁盘分配字节；估计回收量或未知、实际回收字节和比例、耗时、退出码、峰值临时盘使用、CPU/内存、扫描完整性。

- 唯一仓库按真实 common-dir 去重，不以 .git 名称或文件夹名字猜测；同一数据库的多个 worktree 不重复计数或并行清理。仅识别/不处理共享对象池或不可确认的 LFS 缓存。

- 默认压缩保留 reflog、stash、worktree 和不可达对象。可选正常过期回收独立确认；不做立即深度清除恢复记录。LFS 选择权威远端、验证候选，可能影响离线旧版，默认不做。

- 数据安全验收：测试期间全部已存在的业务数据零未经授权变更；模拟仓库引用、提交、工作文件和恢复记录按策略前后核查。异常失败和不可核实状态不计为成功。安全优先于任何磁盘百分比。

- 性能目标（不是实测）：Win11/SSD，按100仓库、10万级文件、0.1/1/5 GiB对象库分级；UI不阻塞，清理指令编排额外耗时目标不超过 max(1秒, 原生CLI基准10%)，分析和验证分别计时。不能保证大型或不可压缩仓库几秒完成。

# 五、完整 Codex 开发提示词

下方是自包含的提示词，可以复制到新 Codex/Work 会话。它指示开发新项目并限制真实仓库和远端操作，不代表已经启动开发。

```text
你是资深 C#/.NET 10 Windows 桌面软件工程师、Git 仓库维护与测试工程师。请按以下规格在独立新目录开发 GitCacheCleaner（Git 缓存清理器）。这是计划中的 GitHub 开源项目，仅在新建工作目录内进行开发、构建和模拟仓库测试；不得修改现有 GPrim、任何真实业务仓库、用户全局 Git 配置或远程仓库。没有单独授权时不要公开仓库、推送、发布 Release、安装系统组件或者清理实际业务数据。先检查工作环境与项目是否已有内容，输出分阶段计划，按可逆步骤完成；有关键风险或无法验证的操作必须停在相应阶段，如实说明。

1. 产品定位
- GitCacheCleaner，中文名 Git 缓存清理器，GitHub 仓库名 git-cache-cleaner（发布前核实可用性），初始版本 v0.1.0，面向 Windows 开发者的本地、多仓库、可视化 Git 磁盘占用诊断与安全优化工具。界面追求 Codeup 超简洁清理体验，不做完整 Git 客户端。
- 核心体验：选择仓库或扫描指定根目录→显示 Git 对象、LFS、工作区、构建缓存等类别→给出原因与建议→预览和用户确认→调用官方工具→报告前后真实大小、耗时、错误及完整性验证。
- 首版不支持历史重写、自动清除恢复记录或 stash、删除分支、删除整个仓库、删除工作文件、远端修改、自动后台清理、云登录、AI上传代码。构建缓存首版只分析；如要增加清理，待独立规格和授权。

2. 技术架构
- C# 14 / .NET 10 LTS。WPF, TargetFramework=net10.0-windows, UseWPF=true, MVVM，异步 I/O，窗口高 DPI、虚拟化列表、浅深色、中文与英文资源，首发 Windows 11 x64；其他系统经验证后标记，不需管理员权限。
- 解决方案 GitCacheCleaner.slnx（实际 SDK 支持时）。src/GitCacheCleaner.Core：领域、策略、接口；src/GitCacheCleaner.Infrastructure：CLI、LFS、扫描、报告、持久化；src/GitCacheCleaner.App：WPF；tests/GitCacheCleaner.UnitTests 和 IntegrationTests；tools/Benchmarks：可重复生成测试仓库和 CSV/JSON。Core 不依赖 WPF。使用小而必要的 NuGet 依赖，固定实际 SDK/包版本并采用受支持补丁。INI/JSON 设置及日志放当前用户应用数据目录，原子写入；不写业务目录，不上云、不需要数据库。
- 使用已安装的 Git for Windows 和可选 Git LFS/git-sizer；自动检测可靠工具路径及实际版本，允许手动选择，不自动下载或升级；版本与能力不足则禁用相应功能。仅通过官方命令行进程调用执行写操作，不自行修改 pack、索引、对象、引用。ProcessStartInfo.ArgumentList、UseShellExecute=false、严格命令白名单、参数分离、不执行任意 Shell 文本；捕获 stdout/stderr、退出码和耗时、脱敏凭据、输出大小上限和取消机制。对不可信目录不得自动执行 Git，遵守 Git safe.directory，不绕过安全检查；预览不调用可执行任意命令的脚本。

3. 开源项目复用规格
- git/git 和 git-for-windows/git：作为已安装的独立 Git CLI，复用 count-objects、rev-parse、fsck、gc、worktree list、for-each-ref 等官方实现。Git 为 GPLv2，不复制源码。
- git-lfs/git-lfs（MIT 及依赖许可）：调用 lfs env、lfs prune --dry-run、--verify-remote、--verify-unreachable 等功能，先验证实装版本支持，并通过模拟远端验证实际功能。
- github/git-sizer（MIT）：可选只读适配器，调用 --json 输出，展示健康度、历史最大对象、树/提交统计；找不到 git-sizer 时基础分析仍可用。
- michael-borck/git-reclaim（MIT）：借鉴根目录扫描、默认预览、每仓库回收统计、JSON 报告和跳过策略。该项目比较小，先固定 commit，审核源码、测试和许可，选择性移植经过验证的非破坏性模块；不直接移植删除逻辑，禁止把有远端误当作安全可删仓库。
- gitextensions/gitextensions（GPLv3）：仅参考 Windows/C# UI 结构、仓库状态及进程编排思路，不 Fork 整套客户端、不复制 GPL 代码到 MIT 项目。SmartGit 仅作竞品，不能复制其专有实现。git-filter-repo/BFG 仅供未来独立历史治理研究，首版不执行。
- 首阶段编写 docs/reuse-audit.md，逐项记录原项目链接、具体版本/commit、许可证、实际采用功能和不采用功能；不得抄袭或凭空引用。源码拟 MIT，提供 LICENSE、THIRD-PARTY-NOTICES.md，保留所使用代码的版权与许可。首版不捆绑 Git。若以后提供包含第三方二进制的发行包，应单独验证版本、校验和、所有许可和再分发义务。准备 GitHub Actions 最小权限 CI、README 与 Releases 构建脚本，实际公开/push 另行确认。

4. 仓库识别、扫描、数据
- 用户指定根目录或拖入文件夹，不默认扫全盘、网络盘；默认不跟随符号链接、NTFS junction/reparse point。识别普通 .git 目录、.git 文件、linked worktree/submodule、bare，使用 rev-parse --path-format=absolute --git-common-dir、--absolute-git-dir、--git-path objects、--show-toplevel（适用时）获取真实路径。对 common-dir、alternates、共享媒体目录按实际身份去重；无法确认共享关系时只读并标明未知。未初始化或无 HEAD、shallow、partial clone 识别后分类，避免触发 lazy fetch；不能保证离线时禁用相应进阶分析。权限不足、盘断开、长路径和中文文件名不得误报为0字节或导致崩溃。
- 数据模型：仓库唯一标识（实际 common-dir 及共享卷标识）、根路径/实际存储、Git/LFS 版本与功能、loose/pack/其他对象字节；Git 元数据、LFS cache 的真实位置与大小、工作区大小、构建缓存候选大小（工作区子集，不重复相加）、合计、该卷可用空间、状态风险、采集时间、数据完整性、诊断/错误。区分逻辑文件大小与磁盘已分配字节；NTFS压缩/稀疏和硬链接情况下不能确定实际空间则注明逻辑大小，卷自由空间差易受其他进程影响。
- count-objects -v：count、size、in-pack、packs、size-pack、prune-packable、garbage、size-garbage；注意 KiB 转字节，避免把压缩前 blob 体积与磁盘 pack 体积混用。git-sizer --json 用于高级分析。可使用 git fsck --unreachable 等只读诊断潜在无引用对象，考虑 index/refs/reflog；可达性和压缩比例不等于实际可回收字节。默认离线，不主动 fetch/pull、不开启 secret 流转；查询远端 URL 等只作为用户本地显示，导出须隐去凭据，不能完整读取或输出令牌。
- 状态风险：未提交、未跟踪、stash、未推送（本地跟踪 refs 可能过时）、merge/rebase/cherry-pick、锁、损坏、共享存储、剩余空间。多 worktree 逐个检查。如果不能安全判断仓库身份、是否有操作在进行或空间风险，不执行写操作。

5. 清理功能与安全规则
- 默认只读。三种操作明确区分：安全压缩（不主动回收无引用历史恢复数据）、常规过期回收（仅删除符合保留期条件的无引用对象）、LFS缓存清理（可能使离线旧版本不可用）。一键默认仅安全压缩。
- 安全压缩候选命令：git -c gc.reflogExpire=never -c gc.reflogExpireUnreachable=never -c gc.worktreePruneExpire=never gc --prune=never；用已装版本官方文档与人工夹具验证，原生 Git负责打包整理。常规回收需独立确认，使用默认元对象保留期或更保守值，仍保留 reflog、stash 和 worktree；显示删除符合条件的不可达数据将失去恢复能力。禁止默认 --aggressive（深度压缩可选且明确可能更慢）；禁止 --force、--prune=now、主动 expire reflog、git prune 直接删、git clean、git reset --hard、强推，禁止自行删除 .git/objects 或包文件。
- Git LFS：解析 git lfs env 确认真正 LocalMediaDir 和配置，先 dry-run，无默认自动清理。选择权威远端由用户指定，origin 不能盲信，尤其 Codeup、GitHub 两远端不能把镜像当完整备份。仅在明确审批联网并有能力确认所有候选对象存在于指定远端时，执行 Git LFS 支持的完整远端校验（--verify-remote 与 --verify-unreachable）；校验失败则中止，不使用 --force 或 --recent。共享存储、只存在于工作区/index/reflog的候选、未提交或无法确认风险的仓库默认禁止清理；保留 stash、当前 checkout、仅本地未推送对象；明确 LFS prune 默认不考虑 reflog、离线旧版可能需要重新下载，不误称绝对安全。
- 清理前重新确认扫描结果对应的仓库、引用/状态及清理策略：检测常见锁和未完成 Git 活动，不绕过 safe.directory，不删除锁。程序内部对真实 common-dir 串行互斥，告知用户关闭其他 Git 写入活动，不能保证识别任意外部操作，发现忙碌/不明确就跳过。磁盘临时空间估算保守且可配置（初始建议对象总量1.5倍+512MiB预留，按实际基准调优；不能保证精确）。确认用户明确选中的仓库和动作；禁止无条件批量执行。
- 清理期间显示阶段/仓库/耗时/不定进度，取消停止队列，让正在进行的关键写入阶段由 Git 安全完成，不强杀。错误单独记录，不能将错误当成成功或自动反复清理。清理后重新统计、核对 refs、HEAD、stash、reflog、工作区及索引状态，提供可选完整性验证（严重问题当即停止），保留日志，不声称可以撤销不可恢复删除。没有释放空间允许为0，体积增加记录真实负收益。

6. UI和报告
- 主窗：顶部 Git/LFS 工具探测和总容量；左侧根目录/仓库组，中央可排序搜索列表（仓库/路径/Git对象/LFS/工作区/总大小/已知可回收估计或未知/风险/上次扫描），右侧选中仓库诊断及建议，颜色之外用文字标识风险。长列表虚拟化；支持单选/多选，选择仓库、拖入、扫描暂停、刷新。
- 默认操作“安全压缩”，二级菜单“常规回收”“LFS预览/回收”“详细分析”。危险操作确认必须写清仓库和数据受影响范围、是否联网。显示每个仓库的成功/跳过/失败，以及清理前后存储分类、实际释放字节和百分比、执行耗时、退出状态、扫描完整性、局限/错误。CSV 与 JSON 可本地导出，日志可复制。
- 设置：用户指定工具路径、扫描根、排除路径、保留策略、语言/主题、安全阈值、可选分析。仅用户本地保存；无遥测，不上传源文件、路径、令牌或仓库清单。

7. 开发阶段与交付件
P0 技术准备：审查上述开源仓库和许可证，记录具体版本/commit，在模拟仓库验证原生命令的语义和数据安全；写 architecture/design、reuse-audit、safety 和风险表。
P1 只读 MVP：架构/CLI抽象、扫描与真实存储识别/去重、对象和 LFS 分项、状态分析、可选 git-sizer JSON、WPF列表与详情、报告及测试。只读阶段对业务文件、ref、索引、恢复记录及远程无主动修改，未验证信息标为未知。
P2 安全优化：授权预览/确认、策略层、互斥、预检、默认保留恢复记录的压缩、可选正常保留期回收、结果与完整性核查，模拟仓库单元/集成测试。
P3 LFS：dry-run、权威远端选择、远端完整校验、共享缓存排除、离线退回只读和日志，模拟 LFS 本地远端测试。
P4 发布准备：Windows 11 x64 真实启动、UI 检查、自动化测试、可重复基准、README 和许可；dotnet build/test/publish，优先可靠的 Win-x64 self-contained ZIP，单文件若可行并实测启动再提供，不自动捆绑 Git；GitHub CI 最小权限、公开仓库与发布另行确认。
开发计划建议 P0、P1 先交付，经过只读和模拟测试验收才能开始清理模式；未通过的阶段不可标为完成。交付 README.md、README.zh-CN.md、LICENSE、THIRD-PARTY-NOTICES.md、docs/design.md、reuse-audit.md、safety.md、benchmark.md、构建/发布脚本、fixtures、源码和测试结果。

8. 专业验收及基准
- 测试脚本以固定随机种子生成专用临时仓库，用完全独立副本分别跑原生 CLI 与应用，记录 OS、硬件/CPU、Git/LFS 版本、Git 配置、样本体积、文件和提交数、实际前后逻辑/分配空间、峰值临时磁盘、内存和耗时、退出码、错误；每场景至少 3 次记录中位数和范围，Windows 后续代表性基准建议至少5次，报告样本量，样本不足不虚构 p95。回收率=(清理前-清理后)/清理前，可为0/负。不能从未压缩 blob 字节推算精确释放量。
- 场景：相似可压缩和独立不可压缩历史、废弃分支受 reflog 保护、旧的无引用对象、未提交/未跟踪/stash/本地未推送、当前/过期/未上传 LFS 文件、远端不可达、双远端、共享 LFS、相同 common-dir 多 worktree、bare/浅克隆/部分克隆/alternates/submodule、无 HEAD、中文长路径、符号链接、盘断开、权限失败、空间不足、运行中的 Git、异常取消和损坏仓库。
- 核心验收：安全压缩前后 refs/HEAD/stash/reflog、工作区及索引内容与状态应一致（抽样历史文件 hash），完整性检查通过，受 partial clone 等限制时如实标注未验证。LFS 当前或未推送/未核实的内容不可删除、共享存储不可误删；预览不能删除/提交/联网；权限、锁、空间不足必须拦截并说明；重复扫描不重复统计，不出现未经授权的真实文件/远端操作。
- 性能目标而非实测：参考 Win11 x64、SSD，100个测试仓库逐行显示、10万级文件、0.1/1/5 GiB对象库分级。UI 不被同步IO阻塞，原生清理指令编排额外耗时目标不超过 max(1秒, CLI基准10%)（排除可选分析和校验，分别记录），真实回收效果和同条件原生 Git 对照不应有无故差异。没有固定速度/回收率承诺，临时磁盘需求按数据实测。
- 每阶段报告实际执行的命令、测试退出码和测试数、数据结果、已知风险、未通过/无法验证项；禁止编造 Windows 实机启动、测量、性能或发布成功的结论。没有要求时不运行真实仓库上的清理或公开发布。
```

# 六、主要技术参考

- [Codeup 容量与清理](https://help.aliyun.com/zh/yunxiao/user-guide/capacity-and-cleanup-instructions/)

- [Git gc](https://git-scm.com/docs/git-gc)、[Git maintenance](https://git-scm.com/docs/git-maintenance)、[Git count-objects](https://git-scm.com/docs/git-count-objects)、[Git fsck](https://git-scm.com/docs/git-fsck)、[Git rev-parse](https://git-scm.com/docs/git-rev-parse)、[Git worktree](https://git-scm.com/docs/git-worktree)

- [Git LFS prune](https://github.com/git-lfs/git-lfs/blob/main/docs/man/git-lfs-prune.adoc)、[Git LFS LICENSE](https://github.com/git-lfs/git-lfs/blob/main/LICENSE.md)

- [git-sizer](https://github.com/github/git-sizer)、[git-reclaim](https://github.com/michael-borck/git-reclaim)、[Git Extensions](https://github.com/gitextensions/gitextensions)、[SmartGit GC](https://docs.smartgit.dev/latest/manual/gui/repository/garbage-collection)、[Anchorpoint LFS 缓存](https://docs.anchorpoint.app/git/settings-and-commands/)

- [Microsoft .NET 生命周期](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)、[WPF SDK 配置](https://learn.microsoft.com/en-us/dotnet/core/project-sdk/msbuild-props-desktop)、[.NET 单文件部署](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/)
