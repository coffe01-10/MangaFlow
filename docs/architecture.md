# MangaFlow AI 技术架构

流程编排工作台的批量编辑、分组投影、命令中心、模板入口与运行可视化见[流程编排效率升级](workflow-efficiency-upgrade.md)。分组只改变画布展示，执行器继续消费真实节点与连线；Token 汇总位于只读展示层。

## 1. 架构目标

MangaFlow AI 围绕“原作 → 资产 → 剧本 → 分页 → 单页抽卡 → 检查修复 → 导出”建设。结构化数据是事实来源，提示词和图片是可追溯派生物；浏览器不持有供应商凭据；任何付费 AI 创建操作都进入持久化任务。

## 2. 系统边界

```mermaid
flowchart LR
    U["创作者"] --> W["Next.js Web 工作台"]
    W -->|"REST / OpenAPI"| A["FastAPI API"]
    A --> D[("SQLite / PostgreSQL")]
    A --> F["本地文件 / S3 兼容存储"]
    A --> Q["队列路由 AUTO / LOCAL / REDIS"]
    Q --> L["本地后台执行器"]
    Q --> R["Redis / RQ Worker"]
    L --> M["模型适配层"]
    R --> M
    M --> P["目录声明的原生 / 兼容协议"]
    L --> D
    L --> F
    R --> D
    R --> F
```

本地默认使用 SQLite 和本地文件。任务元数据始终先写入数据库。`LOCAL` 直接使用受并发限制的本地后台执行器；`AUTO` 在开发环境无法连接 Redis 时自动使用本地执行器；`REDIS` 必须进入 RQ，Redis 不可用时任务保留为 `WAITING`。生产环境可替换为 PostgreSQL、对象存储和独立 RQ Worker。

Windows 原生客户端位于 `apps/desktop/native`，以 WPF 重绘工作台界面，直接消费
同一套 `/api/v1` 接口。首页沿用 Web 的纸面设计与 dashboard 指标合同；原生列表
分页限制同时创建的封面控件数量。后台生命周期通过 `shell-core` 的 `native-host`
复用既有握手及进程所有权机制。迁移范围与验收边界见
[Windows 原生客户端 ADR](adr/native-windows-client.md)，未迁移功能继续由现有 Web
工作台承接。本轮没有数据库 schema 或 API 合同变更。

原生页面导航由 `ProjectPages` / `ProjectNavigation` 集中定义，沿用 Web 九个项目一级入口。
各 `WorkspaceView` 缓存实例，以 `Activate/Deactivate/ConfirmLeaveAsync/PollTick` 管理上下文、
读取取消和草稿离开保护；`PageHeading` 与 `TilePanel` 负责自适应标题和卡片布局。
生成参考配置由 `GenerationReferences` 按分镜人物、服装与已发布角色包生成，并随候选请求提交。
`LocalEditWindow` 使用图像像素坐标的选区，通过现有导演提议/确认接口创建派生候选；预览与确认前
检查源图仍为当前采用候选。`UsageAttemptFeed` 固定一轮游标遍历的筛选快照并隔离迟到响应。
原生层未增加数据库 schema 或服务端状态机，迁移与验收边界见 [原生 UI 迁移清单](native-ui-migration.md)。

原生任务中心按 `JobRead` 的标量费用、币种和完整度展示估算；`JobDetailsWindow`
只读消费现有 `/usage/attempts`，固定项目/任务作用域，按 50 条游标分页加载派发记录。
列表读取以请求代次隔离历史切换，写操作以视图激活代次拒绝跨项目迟到 UI 更新；
客户端不重试写请求，不承担供应商计价、数据库事务或任务状态机所有权。

原生素材库由 `LibraryFeed` 分离当前页游标、下一页游标与历史；成功读取后才提交翻页，
筛选变化及刷新使用请求代次隔离旧响应。`BatchPanel` 按候选数量跨列，`ArtworkFrame`
维持网页 3:4 图片比例；未变化的响应保留已有图片控件。导出仍消费现有生产检查与导出 API，
下载通过 `ApiClient.SaveDownloadAsync` 流式写入独占临时文件，完整成功后才替换目标文件；
取消或中断清理本次临时文件。未改变服务端导出、事务或媒体文件的所有权。

## 3. 代码结构

```text
.
├── apps/
│   ├── web/                         # Next.js、React、TypeScript
│   └── api/
│       ├── app/api/routes/          # REST 接口
│       ├── app/model_adapters/      # 原生与 OpenAI/Anthropic 兼容适配器
│       ├── app/services/            # 分段、分页、任务、提示词服务
│       ├── app/services/worker_handlers/  # 按任务类型拆分的 Worker 业务 handler
│       ├── app/worker_tasks.py      # RQ 任务执行外壳（claim/租约/取消/重试收敛与 dispatch）
│       └── migrations/              # Alembic
├── docs/
├── storage/
├── uploads/
├── tests/
├── docker-compose.yml
└── package.json
```

## 4. 业务模块

- `projects`：项目配置、上次使用模型、乐观锁和软删除。
- `sources`：粘贴/TXT/Markdown 导入、不可变修订、章节、无损片段和来源覆盖率。
- `characters`：主要姓名、绰号、冲突、参考图、服装和字段锁定；`character-packages`（V02-22B 已实现）在 Character 之上提供一对一版本化扩展（包行锁 + 乐观令牌 + `prompt_snapshot["character_packages"]` 排队冻结），`Character.id` 仍是一切既有引用的事实锚点。
- `scene-assets`：场景资产、参考图绑定、时空光变体、软删/恢复与场景绑定（`bind-asset`）；背景消费走 `resolve_scene_background`。
- `story/pages`：Scene、Beat、剧本、动态分页、右至左分镜和来源映射。
- `batches/candidates`：页面或资产批次、候选、收藏、采用、下一页和软删除。
- `jobs`：任务提交、DAG、幂等、取消、重试、超时、租约和并发限制。
- `usage-ledger`：HTTP/CLI 逐次派发计量、版本化成本估算、资产输出挂接与人工账单对账。
- `inspection/repair`：文字、说话人、角色、服装、道具和连续性检查及分级修复；文字识别是人工校对辅助项，不自动触发付费修图，采用时需显式人工确认。
- `library/exports`：批次素材库、PNG、PDF、项目 JSON 和素材清单；P0-3 创作留痕证明包（`services/export_provenance.py`）在导出时把逐页采用记录、人工校对确认（`select_candidate` 的 `manual_text_confirmed` 回读 `selected_candidate_ack_version`）、五类检查状态（缺检项如实标注 `NOT_RUN`/未完成而非缺省通过）、原作来源片段区间、prompt 校验和与模型身份聚合成脱敏 `provenance.json`——PNG ZIP 追加成员、PDF 写同名伴随文件、JSON 文档与 WEBTOON manifest 追加 `provenance` 键（schema 1.1）；`disclosure_platform` 按 KDP/Steam 官方口径或通用模板（无专条平台标注「无平台背书」）生成 AI 披露文本。留痕参数并入导出幂等 token，不新增表/迁移。
- `director`：自然语言导演命令 journal（V02-40）。模型只产出受 schema 约束的 envelope；服务端确定性校验、预览 diff、逐条接受/拒绝后，复用现有分镜/场景写入路径落库。命令与业务变更同事务；`command_id` 幂等。`regenerate_region` 在 mask/父候选缺失时 fail-closed，不发起付费调用。派生候选血缘由 `candidate_lineage` 承载（V02-42B 已实现，见 data-model.md）。

所有 AI 创建接口返回 `202 + job_id`；普通查询只读数据库和存储，不触发模型调用。

## 5. 任务队列

`GenerationJob` 使用 `JobDependency` 表达 DAG。依赖未完成的任务保持 `WAITING`；依赖完成后由当前实际执行器运行。任务支持幂等键、取消标记、最大尝试次数、超时、租约和每项目并发上限；API 启动时会恢复本地模式遗留的可执行等待任务。

```mermaid
flowchart LR
    A["原作解析"] --> B["剧本/分页"]
    B --> C["页面生成"]
    C --> D["人工校对并暂选"]
    D --> E["视觉质量检查"]
    E -->|"有问题"| F["局部或整页修复"]
    F --> E
    E -->|"通过"| G["单页生产通过"]
    G --> H["下一页连续性输入"]
    G --> I["全部页面通过"]
    I --> J["整章导出"]
```

修复自动尝试最多三次。失败任务互相隔离，重试创建新的调度尝试但保留原始审计记录。

**租约回收宽限（#130 双花围栏）**：租约过期只证明「一个租约周期内没有续租」，不证明执行器已死（付费调用可合法运行远超租约时长）。janitor（`recover_pending_jobs`）只在过期冷过宽限窗 `max(2×心跳间隔, 租约/3)`（默认 60s；`job_lease_reclaim_grace_seconds` 可覆盖，0 禁用）后收回；心跳续租按 ownership 围栏（过期但未收回的租约仍可复活续期），完成/进度 CAS 一律以 `lease_owner` 仲裁。CLI 通道的取消探针（`job_service.cli_cancel_probe_should_stop`）遵守同一契约：只在显式取消、owner 易主、或过期冷过整个宽限窗（墙钟超时路径）时终止付费子进程，不得在租约刚过期时击杀本可跑完并赢得完成 CAS 的调用。

RQ 并发名额等待在当前 Worker 的原队列与连接上创建延迟任务，使用不含冒号的独立调度 ID，数据库任务 ID 保持不变，等待不增加实际尝试次数。重新调度按剩余尝试次数保留重试策略；投递失败交给 RQ 错误处理，不在短生命周期的任务子进程内偷偷切换到本地线程。LOCAL 执行器继续使用自身的退避循环，不额外投递 Redis。

Worker 启动统一经过 `apps/api/run_worker.py` / `app.worker`，与 API 共用 `.env` 配置，自动启用调度器，并在 Windows 使用 `SpawnWorker`。

### 工作流草稿保存与版本发布

前端草稿按编辑代次串行保存，在途请求完成后补交新修改；保存失败保留待保存状态，后续手动或自动保存可重新发起请求。发布与校验必须等待最新草稿保存成功。

发布在事务内重新读取并校验同一份草稿，PostgreSQL 先锁定工作流行并刷新 Session 缓存，再分配 revision。唯一约束冲突或 SQLite BUSY/LOCKED 会回滚整个失败事务并有限重试；耗尽返回 409，不更改已发布指针。非锁类 OperationalError 不会伪装成发布冲突。此处没有 schema 变更；真实 PostgreSQL 并发验收仍待独立环境验证。

启动运行时，SQLite 在读取项目存活状态、工作流发布版本和运行范围前取得事务写锁；PostgreSQL 按项目、工作流的顺序取得行锁。存活状态校验、同范围活动运行检查与新运行及任务创建共用事务，锁保持到提交。SQLite 写锁争用返回可重新发起完整操作的 409，避免等待期间的归档漏检或重复启动。

## 6. 动态分页与逐页生成

原作先拆为带字符区间和哈希的 `SourceSegment`，再映射到 Scene、Beat、剧本和 `MangaPage`。容量估算使用每页 3–8 格（`PageLayoutUpdate.panel_count` 上限，见分镜布局契约 §14）、最多 8 个气泡，中文对白/旁白软上限 120 字、硬上限 180 字；溢出时继续拆页，不压缩或删除情节。格内人物用 `VISIBLE/OFFSCREEN/MENTIONED` 表示，道具独立保存；没有实际出镜人物的场景页是合法页面。任何来源片段未映射、已有实际出镜人物却缺参考、场景服装缺失或正式风格未确认时，统一 readiness 服务拒绝候选请求。

页面规划可以一次完成，但图片只允许逐页生成。`GenerationBatch` 是同一页的一轮抽卡会话，`PageCandidate` 是一次模型调用的候选。收藏和暂选互相独立；暂选只表达人工选择，不代表成品。只有候选图存在、分镜版本已确认、视觉检查通过三项同时成立，页面才进入生产通过状态并成为下一页的连续性输入。默认 DAG 终点是单页成品；整章导出使用独立 DAG，并要求章节内所有页面生产通过。

场景背景由 `resolve_scene_background` 统一解析：`SceneAsset.structured`（生效变体 `structured_overrides` 覆盖后）编译 → 资产 `description` → 历史 `Scene.location` 兜底；软删/缺失资产与未绑定场景行为一致。未显式绑定变体时采用资产默认 `is_canonical` 变体。编译文本写入 `Panel.background` 快照（分镜构建时），候选排队时把场景资产版本/变体/覆盖与引用图 ID 冻结进 `prompt_snapshot`，生成提示词按冻结快照编译，`Panel.background` 保持不可变。绑定/解绑资产、编辑/安装规范变体、归档/恢复后，`mark_pages_for_review` 以 `scene_asset` 引用类型把相关页面标记 `NEEDS_REVIEW`。`GenerationRecord.input_versions` 记录同一份冻结快照；场景参考图（资产级 + 生效变体级）在排队时进入 `JobAssetReference` 租约，执行期按排队时的引用集加载，排队/执行期间删除任一参考图返回 409。

角色模型包版本锁定遵循同一模式（V02-22B 已实现）：逐出镜角色按"请求显式 `package_version_id`（可为 ARCHIVED 版本，跨角色/跨项目 409）> ACTIVE 包发布指针版本（READY/IN_PRODUCTION）> legacy 校验"解析，`create_page_candidate` 与工作流 GENERATE 审批共用该解析；命中包版本的字符在排队时把包 ID、版本号、规格全文冻结副本、`spec_fingerprint`、实际参考图/服装 Asset ID 与风格事实冻结进 `prompt_snapshot["character_packages"]`，首个引用版本在同一事务内条件置入 `IN_PRODUCTION`（后续默认继承候选对已是 `IN_PRODUCTION` 的发布版本幂等接受），Worker 只消费排队快照（不重读"最新版本"、不重校验版本绑定）并在 `GenerationRecord.input_versions["character_packages"]` 记录紧凑镜像；未命中的字符与无包角色的校验和提示词逐字段不变（grandfather）。发布/归档/恢复/切换指针均不触发页面复核，发布新版本不改变历史候选、重试或重放；`MISSING_OUTFIT_ASSIGNMENT` 在解析上下文中的版本存在带有效参考图的默认服装时改用默认服装满足（`start_batch` 用默认继承上下文、`create_page_candidate` 用完整解析上下文，两处不产生判定分叉）。参考图/服装与 Asset、Outfit 的删除保护：资产软删清除 DRAFT 关系行、保留 READY+ 冻结事实；绑定与草稿清理共享资产行锁；`bind_reference` 跨角色换绑与 `delete_outfit` 被版本引用时前置 409。

视觉检查按 `candidate_id + storyboard_version` 隔离，五类各自最新结果必须全部通过。局部复检只补齐同一分镜版本的类别，不能借用旧分镜结果；检查期间分镜变化时只保存旧版本审计记录，不把新分镜标记通过。同一类别、同一时间戳的冲突结果按失败优先处理，不能用随机 UUID 排序推断检查先后；时间上更新的通过结果仍可解除旧失败。

整章生产检查、手机预览和章节导出共用批量读取。先读取页面及本页采用候选、素材，再由数据库按候选与分镜版本筛出每个类别的最新结果。单页与整章共用生产通过判定，历史缺少 `PRESENCE` 结果的候选继续按原有五类检查处理。首页的汇总计数由数据库执行，避免把分镜和候选提示词 JSON 载入应用进程。

## 7. 多供应商模型适配

`ProviderProfile → ProviderConnection → ProviderKey / AIModel` 构成供应商目录。连接定义协议、Base URL、端点模板、非敏感请求头、余额规则和唯一健康状态；协议能力声明模型发现与支持的模型类型，凭据来源声明为连接 Key、服务端环境账号或第三方管理的 CLI 会话。模型定义文字/图片类型、模态、操作、能力置信度与探测指标。区域编辑能力位（`accepts_explicit_mask` 等，见 `services/model_capabilities.py`）按模型逐位声明且 fail-closed，路由层与 Worker 在付费调用前按位门禁，缺能力一律确定性拒绝，不自动换模型或整页降级。能力声明已细化为结构化维度（P0-1）：`edit_modes`（mask/instruction_region/whole_image_reference/in_image_text_edit）、`resolution_tiers`、预留 `media`（video/audio）槽位与统一 `capability_sources` 来源图；读口对缺省维度一律 UNSPECIFIED/不支持，写路径经 `validate_model_capabilities_payload` 校验，路由按任务所需编辑模式（`PAGE_REGION_REGENERATE` → mask）门禁，发现合并只比较探测键指纹而不把管理端声明误判为能力漂移。模型生命周期（P0-2）为三态：`AIModel.lifecycle` ∈ `ACTIVE`/`DEPRECATED`/`EOL`（`sunset_at` 记官方退役日期）——EOL 的权威来源是人工维护的 `services/model_sunsets.py` sunset 表（随版本发布更新，不落库）；DEPRECATED/EOL 行历史可读、AUTO 路由永远排除、显式路径对新产物任务 409 拒绝并携带迁移提示（sunset 表 `successor_hint` 或同连接同操作的 ACTIVE+VERIFIED 行），仅 `PAGE_REPAIR`/`PAGE_UPSCALE`/`PAGE_REGION_REGENERATE` 派生维护类任务以 WARN 放行——退役拦的是"开新页"不是"修旧页"；`MODEL_SMOKE` 探测对 EOL 行跳过且健康状态不与故障混淆。所有协议使用相同的连接健康、目录、验证和任务绑定契约；适配器内部保留真实传输差异，但不形成 UI 排名、默认模型或自动路由加分。详细规则见 [`provider-platform.md`](provider-platform.md)。

| 协议 | 凭据来源 | 模型发现 | 目录模型类型 |
| --- | --- | --- | --- |
| `OPENAI` | 连接 API Key | 支持 | 文字、图片 |
| `ANTHROPIC` | 连接 API Key | 不支持 | 文字 |
| `GOOGLE_NATIVE` | 连接 API Key | 支持 | 文字、图片 |
| `VERTEX_NATIVE` | 服务端环境账号 | 不支持 | 文字、图片 |
| `CLI_CODEX` | 外部 CLI 会话 | 不支持 | 图片 |
| `CLI_ANTIGRAVITY` | 外部 CLI 会话 | 不支持 | 图片 |
| `CLI_GROK_BUILD` | 外部 CLI 会话 | 不支持 | 图片 |

旧逻辑别名仍可用，但只作为历史解析入口；新任务记录目录模型 ID。新项目和工作流不预选任何供应商模型：文字任务使用 `auto`，图片任务要求显式选择目录模型。连接凭据验证不生成内容，模型冒烟结果写入统一连接健康与 `ModelProbe`。模型发现只在协议能力声明允许时出现，不支持发现的连接使用预设或手动目录。自动路由只使用已完成能力测试的模型。模型错误统一归类为认证、权限、配额、限流、模型不可用、能力不支持、内容安全、超时、无效输出或上游错误。

旧 `ProviderHealth` 仅为 `/settings/vertex/*` 单版本兼容端点保留并由统一连接健康桥接；产品前端不读取它。删除兼容端点时可连同该表及桥接服务一并迁移移除，当前阶段不提前破坏旧客户端。

可选 CLI 图像通道走独立外部进程边界，不伪装成 HTTP API。公共 controller 按 run 建立受控目录、结构化请求/结果和输出清单，并关联 `ModelCallAttempt`；Windows runner 在子进程执行前将其加入 kill-on-close Job Object，取消和超时终止整棵进程树。三个 CLI 通道的 run workspace 都会放置私有 `.git` 边界，阻断 CLI 从 cwd 向上发现 MangaFlow 仓库级开发指令。数据库唯一槽位限制每连接并发，恢复仅在 controller 与 Job Object 均确认停止后释放；公共层不会静默切换到 HTTP 通道。Codex 适配器只执行原生 `codex.exe`，把用户 prompt 留在校验和保护的 request 文件而非 argv，以 `workspace-write`、无审批、临时会话及忽略用户配置的 `codex exec` 调用 `$imagegen`。Antigravity 适配器只执行原生 `agy.exe`，使用 sandbox、禁用 slash 扩展、限时 JSON print 模式和 run-owned 私有 HOME；官方 JSON envelope 由适配器归一化为公共 `result.json`，只从该私有 HOME 的 artifact 树采用唯一且通过链接、路径、数量、格式、像素和大小校验的图片。Grok Build 适配器只执行原生 `grok.exe`，并在每次图片调用前读取 `inspect --json`；发现任何外部 hook 或无法确认安全状态时，在付费工具调用前拒绝执行。通过预检后只开放与操作匹配的 `image_gen` 或 `image_edit`，采用当前 run 的唯一 typed session 图片并清理该会话目录。三个通道的设置页都只做只读登录、版本和参数能力探测，付费图片验证必须复用真实任务和审计链。

### 用量账本与对账

付费模型调用在真实派发前以独立事务创建 `ModelCallAttempt`，上游返回后以条件单行 UPDATE 写入终态和结构化 usage。重试、换 Key 与 CLI 派发均保留独立行，缺失计量是 unknown，不是 0；未决 attempt 不进入成本估算。输出资产在其自身事务提交后再幂等挂接到 attempt，不使用尚未持久化的资产 ID。

读端通过 `/api/v1/usage/attempts` 的 keyset 分页和 `/api/v1/usage/summary` 的日/provider/model/channel 聚合消费同一账本。Estimated 金额只使用 attempt 时刻生效的价格版本；运营者录入的 billed 对账记录永不与 estimated 相加。SQLite 以事务内区间查询拒绝重叠账期，PostgreSQL 使用 advisory transaction lock 和 `btree_gist` exclusion constraint 封住并发窗口。Vertex 的单次审计记录以 `usage.dispatch_count` 记录凭据管理器的实际派发次数，该字段不作为计费单位。

## 8. 安全与可观测性

- 服务账号 JSON 和 AES-256-GCM 加密的供应商 API Key 仅由 API/Worker 读取。
- 自定义供应商执行 HTTPS、DNS/IP、私网、保护请求头和禁止重定向检查。
- `.env`、服务账号 JSON、数据库、上传素材和生成输出均被 Git 忽略。
- API 只返回配置状态与脱敏错误，不返回凭据路径、邮箱、令牌或认证头。
- 上传执行扩展名、MIME、大小、文件头、哈希去重和路径穿越检查。
- 上传表单由异步依赖限量解析并确保关闭文件；同步路由在 FastAPI 线程池中执行图片处理、正文导入和数据库操作，不占用事件循环执行耗时同步业务。
- 每次模型调用记录任务/探测、模型、HTTP/CLI 通道、计量来源、时间、输出资产、重试次数和脱敏错误；不写入 prompt、凭据或参考图内容。

## 9. 部署与验证

开发模式可直接用 `npm run dev` 启动 Web 和 API；默认 `AUTO` 会在无 Redis 时使用本地执行器。需要验证独立 RQ 时使用 `npm run dev:full`；Docker Compose 提供 PostgreSQL 与 Redis。数据库迁移由 Alembic 管理，生产启动只检查版本，不自动升级。

自动检查入口为 `npm run check`，包括 Ruff、ESLint、Pytest 和 Next.js 生产构建；迁移另做 SQLite 升级/回滚验证。真实供应商和任何可能计费的模型调用不属于默认测试，避免意外费用。

浏览器与性能门禁分别位于 `tests/e2e/platform-v2.spec.ts`、`apps/web/scripts/lighthouse-gate.mjs` 和 `apps/web/scripts/workflow-fps-gate.mjs`。后两者要求本地 Web/API 已启动；工作流 FPS 脚本会创建临时 100 节点项目，完成 10 秒拖动/缩放采样后立即删除临时工作流和项目。


## 10. 序号分配与事务所有权（P1-5）

项目归档、新建工作流运行、任务重试和 GENERATE 审批统一先取得项目行锁，再检查归档状态；运行行锁始终在项目行锁之后获取。归档按运行、任务顺序取消，并在同一事务内提交归档标记；调用方可通过 `cancel_run(auto_commit=False)` 保留事务所有权。

章节、原文修订、生成批次和页面/素材候选的序号使用既有唯一约束，分配逻辑集中在服务层。PostgreSQL 按项目、章节或页面、批次的顺序获取相关行锁；不使用进程内互斥锁冒充跨 Worker 并发控制。

SQLite 的 legacy 事务模式不会为 SELECT/SAVEPOINT 自动开启物理外层事务。序号尝试显式确保 BEGIN，在保存点内通过不修改任何数据行的 UPDATE 取得数据库写锁，再读取 MAX 与校验状态；RELEASE 保存点不会提前提交整个操作。每次失败仅回滚自身保存点，并刷新 ORM 缓存，调用方已 flush 的修改不会被辅助函数悄悄丢弃。默认最多尝试 5 次，退避有上限；已有旧读快照无法升级时返回受控 409，调用方须回滚并重新发起完整操作。

候选与 GenerationJob、工作流审批运行/节点状态在同一外层事务提交，成功后才入队；create_job 的 auto_commit=False 用于这些调用。模型解析和页面就绪校验显式禁止预设初始化内部提交，独立查询与启动初始化保留原有提交行为。最终提交发生数据库锁/唯一约束冲突时回滚整个操作并返回 409，不在丢掉调用方工作后盲目继续局部重试。

此修复无数据库结构或迁移变更。验收覆盖隔离 SQLite 的独立 Session 并发、唯一键碰撞、失败回滚、最终提交失败及恢复；真实 PostgreSQL/Redis、浏览器和供应商调用不属于本轮已完成的验证。
