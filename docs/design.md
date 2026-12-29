# GitCacheCleaner 架构设计

P0-03 设计稿。P1 只提供离线分析与报告。P2、P3 分别引入 Git 维护和 LFS 回收，须先通过对应的[安全验收](safety.md)。当前没有实现或运行结论。

依据为[开发手册](../GitCacheCleaner｜项目开发手册与分步提示词.md) P0-03、[调研原稿](../GitCacheCleaner｜专业调研、开发计划与完整%20Codex%20提示词.md)第四、五节及[复用审计](reuse-audit.md)。以下类型名用于描述职责，具体签名留到实现阶段。

## 依赖与边界

首发面向 Windows 11 x64，采用 C# 14、.NET 10、WPF 和 MVVM。箭头表示编译依赖，虚线仅表示启动时装配。

```mermaid
flowchart LR
    A["App · WPF / ViewModel"] --> C["Core · 用例、策略、接口"]
    I["Infrastructure · 适配器"] --> C
    A -. 启动入口注册实现 .-> I
    I --> G["已安装的 Git / LFS / git-sizer"]
    I --> F["文件系统、用户设置、报告"]
```

| 项目 | 职责与限制 |
| --- | --- |
| GitCacheCleaner.App | 展示进度、风险与影响，接收选择、确认和取消。ViewModel 只调用用例，禁止拼接命令或自行放行写入。 |
| GitCacheCleaner.Core | 定义身份、测量、风险和状态转换。扫描用例依赖发现、仓库读取、计量接口。维护用例依赖互斥、快照、受限执行与核验接口。无 WPF、进程或具体文件系统依赖。 |
| GitCacheCleaner.Infrastructure | 实现目录枚举、卷与文件身份解析、工具探测、命令白名单、报告与本地存储。读取和维护使用不同接口，P1 不注册写执行器。 |
| UnitTests / IntegrationTests / tools/Benchmarks | 分别用替身验证策略、用隔离仓库验证 CLI 行为、用同源独立副本比较性能。生产程序不引用测试或夹具。 |

## 从发现到报告

```mermaid
flowchart TD
    R[用户选择根目录和排除项] --> D[枚举候选并检查路径边界]
    D --> T{可信且允许离线读取}
    T -->|否| X[记录跳过原因及未知字段]
    T -->|是| I[解析 common-dir、各工作树及存储身份]
    I --> M[按存储去重计量并逐工作树检查状态]
    M --> P[汇总完整性与风险]
    X --> P
    P --> U[增量展示与选中项预览]
    U --> E[本地 JSON / CSV 报告]
    U -->|已开放维护能力| A[操作状态机]
    A --> V[核验结果与前后差异]
    V --> E
```

每轮扫描分配 ScanId。发现器按排除项剪枝，识别普通仓库、gitfile、子模块和 bare，跳过对象库内部。受限并发读取，各库独立返回。暂停时停止派发，已开始的读取在安全点暂停或完成。刷新使旧轮次失效，UI 丢弃迟到结果。取消保留已采集项并标为部分，禁止将其直接用于维护。

## 契约与不变量

| 契约 | 必备信息与使用规则 |
| --- | --- |
| ToolCapability | 工具类型、可信绝对路径、文件身份、版本、已验证能力、验证依据。版本匹配本身不能开启写入，文件或配置变化后重新评估。 |
| RepositoryIdentity | 以真实 common-dir 的卷身份与目录文件 ID 为仓库键，同时保留规范路径。分别记录 git-dir、对象库、alternates、LFS 媒体目录的路径和实体身份。身份不明时仅展示候选，不凭路径猜测合并或写入。 |
| Worktree | 仓库键、独立 git-dir、工作根、HEAD、索引及工作状态。linked worktree 各自保留，bare 的工作区值为不适用。子模块按自身身份归属。无 HEAD、浅克隆、部分克隆单独标记。 |
| Measurement | 类别、存储身份、逻辑字节、已分配字节、来源、采集时间、完整性与原因。两种口径分别标记完整、部分、未知或不适用。完整的零值才表示确认为空。 |
| Risk | 稳定原因码、对象范围、证据、受影响动作、提示或阻断、用户建议。展示文字可本地化，策略只判断结构化字段。 |
| OperationPlan | 不可变计划 ID、选中仓库和工作树、动作、工具身份、策略与配置摘要、快照标识、有效期、临时空间预算、影响说明。LFS 另附媒体身份、候选 OID 集合、权威端点及授权范围。确认一次有效，任何绑定项变化均作废。 |
| Snapshot | 记录采集范围与完整性、存储身份、refs、各 HEAD、stash、reflog、提交数、工作树登记、索引条目、工作文件内容与状态、受保护对象、分项大小。LFS 增加媒体 OID 清单和保护集合。区分未检与已检为空。 |
| OperationResult | 按计划和仓库记录终态、原因、是否已启动写入、取消请求、退出码、分段耗时、前后测量、核验差异与未检项。未启动时退出码为空，批量报告保留每项结果。 |

### 统计口径

- Git 对象分 loose、pack 和其他对象。元数据排除已归属的对象、LFS 和子仓库存储。工作区排除 Git 管理目录及已独立统计的嵌套工作区。构建缓存是工作区子集，不再加一次。
- 同一存储在选中项合计中只计一次。两个工作树共享 100 MiB 对象，工作区分别为 20 和 30 MiB，其中含 5 MiB 构建缓存，这三项合计 150 MiB。共享关系不明时列出未计范围，不给完整总数。
- 文件计量与 Git 统计互相校对。count-objects -v 的大小字段按 KiB × 1024 转换，数量字段不转换。硬链接、压缩、稀疏文件无法可靠计量时保留可证实口径。卷可用空间变化独立展示。
- 同范围、同口径且完整时，释放量为前值减后值，比例为释放量除以前值。前值为零则比例不适用，负收益照实展示。可回收估计缺乏证据时为未知。

## 操作状态机

以下按单仓库执行。普通扫描到报告即可结束。LFS 的联网验证和删除确认分开处理。

```mermaid
stateDiagram-v2
    [*] --> Preview
    Preview --> Confirm: Git 维护
    Preview --> RemoteCheck: LFS 单独授权联网
    RemoteCheck --> Confirm: 全部候选已验证
    RemoteCheck --> Blocked: 无法确认
    Confirm --> Queued: 明确确认动作及范围
    Queued --> Preflight: 取得互斥
    Queued --> Skipped: 资源忙
    Preflight --> Skipped: 计划失效或预检不通过
    Preflight --> Writing: 重验通过并消费确认
    Writing --> Verify: 进程结束或状态异常
    Verify --> Success: 退出正常且必检通过
    Verify --> Failed: 命令失败或违规差异
    Verify --> Unverified: 无已知失败但证据不足
    Preview --> Cancelled
    RemoteCheck --> Cancelled
    Confirm --> Cancelled
    Queued --> Cancelled
    Preflight --> Cancelled
    Writing --> Writing: 取消仅停止后续派发
    Success --> [*]
    Failed --> [*]
    Unverified --> [*]
    Blocked --> [*]
    Skipped --> [*]
    Cancelled --> [*]
```

预检至核验结束持有同一互斥。写入启动与取消请求按同一同步边界裁决。启动前取消不得调用写命令，启动后取消或关闭窗口仅停止队列，等待写入和核验完成。核验中不丢弃结果。若进程失联，保持阻断直至确认结束并人工复核。已取消的排队项不继承旧授权。

## 输出与本地存储

报告带 schema 版本、扫描范围、时间、完整性、分项、风险与操作结果。默认仅内存展示，用户主动导出时在业务库外写入新文件。JSON 保留结构化状态，CSV 处理公式前缀、引号和换行。设置与脱敏日志限当前用户应用数据目录，设置原子替换。禁止保存凭据、一次性授权和原始敏感输出，无遥测或自动上传。
