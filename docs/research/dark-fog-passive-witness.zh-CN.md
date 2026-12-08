# 黑雾 Passive 模式证据

[English](dark-fog-passive-witness.md)

本次离线提取从 Spherewright `d3fb2d12f8ce2c8ee513a21da3fbbc8d6f88659d` 开始，新增两个 Core 源文件、一个 Plugin tracker partial 和两个合成测试文件。现有 SDK 项目约定会将它们纳入构建。会话跟踪、写阻断、租约、原生保存和动作路径继续使用上游行为。生产路径尚未调用该见证器。[约束性架构决策](https://github.com/ka0n/spherewright-dsp-chatgpt/blob/75b22067861763e3ed87e68ac5d6302822babd41/docs/adr/0001-dark-fog-passive-owned-world.md)

## 原生证据边界

适配器面向 DSP `0.10.35.29151`，核对 `Assembly-CSharp` 后备文件的模块 ID 和 SHA-256。离线核对确认现有安装程序集和构建引用与已审查标识一致。首次采样和刷新都要求 Unity 线程、当前已初始化的 `GameData` 及其自身的 history、正在运行的非演示世界且无加载器或加载错误，以及原会话、修订号和世界对象。刷新还核对原生名称、描述符指纹和沙盒标志。绑定未变时，当前游戏 tick 可以前进。持久化证据仍使用确切的历史保存 tick。

原生攻击性取值为 Dummy `-1`、Passive `0`、Torpid `0.5`、Normal `1`、Sharp `2` 和 Rampage `3`。配置值来自 `GameDesc.combatSettings`，实际值来自 `GameHistoryData.combatSettings`，两者都必须为原生数值零，包括带符号的零。黑雾须启用，两份记录的密度均须有限且严格大于零，以排除全零初始化的设置。描述符的原生 Peaceful 标志用于确认黑雾启用。原生 `isEnemyPassive` 和 `isEnemyHostile` 会汇总多个模式，因此使用两份设置记录判定模式。

`PassiveSaveReader.Read` 借用生成 `OwnedSavePrefixEvidence` 时持有的同一个可 seek 只读流，恢复原位置，并返回携带该 prefix 的不可变证据。上游 prefix 提供 `VFSAVE` v7 / GameData v13 / patch 23 / GameDesc v10 外层结构、内嵌身份匹配和保存 tick。读取器将描述符标志和正文 tick 与 prefix 核对，再顺序遍历配置 CombatSettings v0、成就 v0、偏好 v21 和历史 v20，直至实际 CombatSettings v0。29151 的成就分派允许 ID 73 和 116 及各自的负载布局。遍历校验所访问记录的规范布尔值、受限且规范的长度与 UTF-8 编码。绝对遍历终点限制为 32 MiB，记录总数限制为 65,536，每个计数区段最多 1,000,000 项，字符串最多 4,096 字节。描述符指纹覆盖稳定的创建字段，可与现场采样对照。所有权来自受保护的谱系。见证器读至实际设置记录为止，存档其余部分和原生可加载性仍需单独验证。

本次沿用已审查的见证器、修正提交和最终混合原型。静态证据包含原生写入和读取顺序、按类型核对的写入宽度及安装成就资源的运行时分派。合成夹具和反例已改为直接覆盖借用既有流的边界。[初版见证器](https://github.com/ka0n/Spherewright/commit/d07b16b30dcaa7bfadd08bfa105a437b289d4e07) · [修正](https://github.com/ka0n/Spherewright/commit/e5baac5b22a3f74e64decf7909ea649ea865cfcf) · [冻结原型](https://github.com/ka0n/Spherewright/commit/16d0ff11532c7e09d1b874968503d4669697b7d1)

## 持有租约时的集成

未来组合分支只需在 `LargeSaveVerificationWorker.Verify` 已有 prefix 校验之后、发布之前，按显式选择调用有界读取器，传入同一个已持有文件、prefix 和请求预算检查。以同一个单次消费结果发布不可变的类型化证据与同一个具体的 `OwnedSaveRecoveryLease`。消费时可一起核验原意图和两类证据。沿用哈希、槽位保护、稳定性检查、时限、取消、资源计费和清理。通用系列可以保持与模式无关。[冻结验证器与创建栅栏](https://github.com/ka0n/Spherewright/blob/757bea5e861cf925459743e575edf630b7bb2b1c/docs/large-save-verification.md)

| 路径 | 证据和授权 |
| --- | --- |
| 验证已有可信指纹的存档 | 要求受保护的预期指纹、内嵌身份和票据的确切 tick。Passive 调用方还应要求来自同一租约的有界模式证据。保留现有指纹算法。 |
| 建立新 checkpoint 的初始证据 | 现有创建标记与 `CompletedCheckpointSave` 回执在确认原生完成后绑定确切目标槽位和 tick。worker 的首次证据 prefix 门目前要求 Peaceful，组合分支应为显式选用的路径提供模式检查。保留默认行为，并在原生出发前重新检查现场模式、出发条件和资金。 |
| 建立托管副本证据 | 使用独立、耐久的导入意图和完成回执。持有同一租约，建立初始指纹并持久化谱系、Journal 和票据。目标处出现文件本身无法证明原生完成或建立可信的初始指纹。 |
| 授权现场玩法 | 决策时在 Unity 线程重新观察确切现场世界，结合现场模式、受保护的持久化证据、已认领谱系、有效本地授权和动作自身的原生条件。读取器成功不会授予所有权、导入、原生加载、出发或玩法权限。 |

## 上游策略与下一阶段

| 范围 | 源码与实现边界 |
| --- | --- |
| 来源证明与现场模式 | `GameSessionTracker` 将所有权绑定到确切观察到的对象以及受保护的身份和接管；`OwnedWorldProvenancePolicy` 检查受保护名称。`GameplayModePolicy` 和 `GameSessionTracker.WriteBlockers` 负责现场 Peaceful 准入。保留所有权检查和原生 Peaceful 遥测值。[Tracker](../../src/Spherewright.Plugin/Game/GameSessionTracker.cs) · [来源证明](../../src/Spherewright.Bridge.Core/Safety/OwnedWorldProvenancePolicy.cs) · [模式策略](../../src/Spherewright.Bridge.Core/Safety/GameplayModePolicy.cs) · [阻断项](../../src/Spherewright.Plugin/Game/GameSessionTracker.WriteBlockers.cs) |
| 普通动作与双用途动作 | 移动、采集、手搓、科研、工厂、物流和戴森球操作按实际效果判定。即使材料或科技也有军事用途，一般手搓和科研仍可属于非战斗。`ConfigureBuilding` 和 `Transfer` 含有多种不同效果，须按确切子模式、目标和负载判定。vSync 是进程范围设置，需要独立授权范围和恢复规则。[动作与子模式](../../src/Spherewright.Contracts/Actions/NormalActionContracts.cs) · [准备、执行与更新](../../src/Spherewright.Plugin/Game/NormalGameActionCoordinator.cs) · [vSync](../../src/Spherewright.Plugin/Game/NormalGameActionCoordinator.SessionVSync.cs) |
| 组合动作、原生成本和不支持的效果 | 检查每个蓝图对象和配置，并在每个组合阶段的效果明确时核对。保留原生库存、科技、地形、碰撞、施工及无人机限制、电力、航行燃料和翘曲器、时间以及具备预算的安全停止或返回。默认拒绝战斗瞄准、攻击、武器启用、沙盒写入、不支持的效果和未知动作族。[蓝图白名单](../../src/Spherewright.Bridge.Core/Factory/BoundedBlueprintReader.cs) · [蓝图执行](../../src/Spherewright.Plugin/Game/NormalGameActionCoordinator.BlueprintBuild.cs) · [出发](../../src/Spherewright.Plugin/Game/NormalGameActionCoordinator.FlightStart.cs) · [Voyager](../../src/Spherewright.Plugin/Game/NormalGameActionCoordinator.Voyager.cs) |
| 保存、旅行与恢复 | 普通保存和返回主菜单有自己的保护路径。受保护的打开、checkpoint 出发与重载以及自动任务继续，各自有授权与健康门槛。打开已保存 primary 或确切 LastExit，与 Home-primary 丢弃后恢复、固定 AutoSave0、过期或版本变更再授权、Voyager 远端或仅返程恢复分别处理。持久化模式由各路径策略和租约交接检查。保留受保护票据、确切来源和所需的配对文件、Journal 连续性、加载和接管证明、隔离及一次性消费。核验 Passive 谱系可达的路径，包括方向性版本迁移和物流观察迁移。[保存](../../src/Spherewright.Plugin/Game/GameSessionTracker.OwnedSave.cs) · [Checkpoint 重载](../../src/Spherewright.Plugin/Game/FlightCheckpointReloadCoordinator.cs) · [打开存档租约交接](../../src/Spherewright.Plugin/Game/SavedWorldOpenLeaseHandoff.cs) · [恢复](../../src/Spherewright.Plugin/Game/OwnedWorldResumeCoordinator.cs) |

首个策略切片沿用上游 Peaceful 决策路径。使用现有玩法策略和普通动作协调器，为明确支持的效果增加一个内部准入检查。在计划准入和通用提交处检查准备好的动作类型、确切子模式与目标，在排队分派和活动中的原生阶段前再次检查。撤销授权时保留已获预算的安全停止和返回。可撤销的可信本地授权应绑定谱系、能力和策略世代。导入或打开时的披露和新确认独立于该授权。先覆盖一次有成本的手搓、普通保存和确切已保存 primary 的重新打开。通过验证后再扩展能力和恢复路径。[提交阻断项](../../src/Spherewright.Plugin/Game/NormalGameActionCoordinator.CommitAccess.cs)

先以独立、与模式无关的补丁实现耐久导入栅栏。复用准备和披露、确切来源对象及会话和修订检查、幂等以及 Journal 和票据机制。Checkpoint 栅栏提供原生变更前预留、受保护的待定意图、正向回执、持有证据和核销的实现参考。单靠不存在检查和 checkpoint 回执，无法建立导入目标独占性和来源至副本的谱系。原生变更前，在受保护的待定状态中绑定原动作和幂等键、原身份和新身份、确切独占目标、来源对象及会话和修订、保存边界 tick。在持有副本期间证明身份转换、原生完成、确切保存 tick 和初始指纹。开放普通写入前提交 Journal 基线并确认受保护票据就绪。保留原档，歧义效果使用同一事务跨重启隔离。历史从接管开始。当前上游先检查目标不存在，校验头后接管，再尽力武装票据；失败处理取决于原生保存是否已返回 true。[导入协调器](../../src/Spherewright.Plugin/Game/UserSaveImportCoordinator.cs) · [导入和接管](../../src/Spherewright.Plugin/Game/GameSessionTracker.cs)

## 移植与验证

Spherewright 发布新版本时，核验上游标签和提交，分别重放两个系列并比较补丁，再在新分支组合。复查 tracker 与线程、prefix、worker 与租约以及动作和恢复边界。执行锁定还原、见证器专项与全量 Windows Core 测试、使用原生程序集的 Release 构建，以及适用的发布包和 MCP 合约检查。本次提取未改动已有生产源文件，已有追踪文件只更新了双语文档索引。

DSP 新版本需要重新只读核对程序集身份、原生字段、写入和读取遍历及成就资源分派，并更新合成夹具和畸形输入测试。当前确切版本仍须在隔离安装和合成存档与 Journal 根目录中验证原生行为，包括 Unity 采样和原生导出加载往返、副本独占和共享槽位的副作用、崩溃重启隔离与撤销授权、有成本的动作、保存和冷重开，以及原生 checkpoint 的共享行为与有预算的飞行和恢复。生产使用前须获得独立授权并完成这些验证。
