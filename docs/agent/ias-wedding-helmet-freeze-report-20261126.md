# W50 婚纱 IAS 换头盔卡死

**现场最后停在婚纱头盔等资源、尚未记录 `COPY_STAGED` 的区间。同 DLL 的 20 次离线 Core 回放均未卡死，现有证据不足以归因，已交付四组 O-3 实机对照包。**

## 卡死点调用链

现场采用 IAS 1.6.4。路径均相对于只读安装目录下的 `ias/components/1.6.4/expanded/Generator/runtime/`，下文省略此公共前缀。

- `armor/exchange/panel.log` 确认 startup 头盔 `671205a2e583e35e` 于 00:29:58 已 staged 和 published。婚纱身体 `f7e6f127` 于 00:30:03 等待，00:30:04 staged（6 Units、378 native links）、published、ACK。00:30:07 点击事件 21 后，婚纱头盔最后一行为 `COPY_RESOURCE_PENDING helmet …copy_stage.lua:345: copy dependencies pending package 8d06ea5a`。`appearance-response.txt:2` 有该选择准备成功的记录，映射到 `9a20734f021edbd6`。此记录属于外观路由层，资源是否就绪由下一阶段单独判定。
- `armor/exchange/host.log` 于 00:30:08.7847955 报 `CANCEL Lua heartbeat expired`。期间缺少该头盔的 `COPY_STAGED`、`COPY_PUBLISHED` 和 `COPY_FRAME_WAIT`，也没有资源就绪回执。可定位到最后一次资源等待返回之后、stage 成功日志之前这一观测区间。下一次 `prepare` 是否已返回、是否进入 `begin` 或更下游，现场日志无法区分。
- 卸载快照 `ias/backup/173873fe0b4e400b91ef5ce4f39874a2/external-*/11.original:26` 与当前 `armor/physics-nodes.txt` 的集合差恰为婚纱头盔一行，槽位连续为 114–143，共 30。现场原生桥和 W48/W49 重放 DLL 的 SHA-256 均为 `7b8f8fe00df3dbb4162d4df9de66b214ce5740dfd1c16f4317e1efe9b039bc71`。现场 scene service 的 SHA-256 为 `20e47e773d3bc3c93dea82af56198fd247e757c44ed25e5f9e873361512ae56b`。

| 阶段 | 调用及循环边界 |
|---|---|
| 回调、待选外观和前任 | `companion/runtime_lifecycle.lua:28,65` 加载并通过 `HD2IASBeforeUpdate`、`HD2IASAfterUpdate` 包裹回调。 `companion/runtime_entry.lua:156–194` 进入该作用域，检查 host、轮询装备并更新关联。 `companion/copy_driver.lua:325–345` 遍历域，选择已有发布实例的 successor，克隆路由，把 replacement 映射至资源，direct-model 模式按 replacement 建 Unit 依赖，再经 `binder.visit_actor` 调用 `copies.stage(..., previous.stage)`。actor scope 传递见 `companion/equipment_binding.lua:233` 和 `companion/actor_snapshot.lua:141–147`。 |
| 校验与等资源 | `companion/copy_stage.lua:329–361` 校验关联、predecessor 同域同 scope 且已发布，最多各 64 个 original/replacement。 `companion/native_scene.lua:16–24` 枚举资源并发送 `prepare`（helmet domain=1、`library=mod`、appearance、network、resources），返回 `ready=false` 走 :345 的等待；随后枚举至多 4096 个依赖，逐个 `IdString64.from_hex` + `Application.can_get`，检查 resource、profile 可用性和节点数 2–256。 `companion/copy_driver.lua:347–356` 记录首次或变化的等待原因，后续符合门控的更新重试，当前 stage 内没有 busy loop，也未在此分支设置超时。一般错误返回后在 :539–545 记录 `COPY_FRAME_WAIT` 并推迟 0.25 秒重试。 |
| census 与开原生场景 | `companion/copy_stage.lua:43–87,362–378` 用 `World.units` 取完整 census（最多 50,000），循环识别实例并校验 `Unit.alive/name_hash/num_scene_graph_items` 和原件，检查生命周期，分配 stage（会话最多 256 个 copy），调用 `NativeScene.begin`。 `companion/native_scene.lua:31–54` 发送 `begin`，沿用同一 network id，并传上一头盔的 native token、domain 和 Mod appearance。 |
| 每个 replacement 的 Unit 与 schema | `companion/copy_stage.lua:379–414` 调 `World.spawn_unit`，验证新实例与资源归属，登记 ownership，调用 `Unit.set_unit_visibility`。至多 256 个 mesh 经 `Unit.num_meshes/mesh`、`Mesh.visibility`、`Unit.set_mesh_visibility` 逐个隐藏并回读。随后 `Unit.num_scene_graph_items` 核对布局。direct model 用 `NativeScene.schema(token,resource)` 核对原生 Unit schema（`companion/native_scene.lua:26–30`）。 |
| 读取游戏场景 | `companion/copy_stage.lua:280–296,414–418` 用 `Unit.num_actors` 确认没有引擎物理 actor，旧接口走 `Unit.disable_physics`，再 `Scene.capture_detached`。 `companion/scene_capture.lua:15–56,57–127,138` 检查动画状态、归属、节点数、命名锚和起始索引偏移；遍历最多 256 targets、128 锚，读 `Unit.has_node/node/world/local_position/world/local_rotation/scene_graph_parent`，验证有限位姿。外部祖先最多查 count 次，递归访问 parent 带环检测。 |
| 物理节点与 native follow | `companion/copy_stage.lua:419–445` 遍历 `profile.physics_nodes` 和 targets，把物理槽位映射为现场 node，设置 `has_physics`；peer 分支额外挑选非物理节点。 `companion/native_follow.lua:11–43` 遍历 targets 预检 0x400 标志节点，以 `Unit.has_node/node/local_scale` 和 ownership 核对，再逐条 `World.link_unit`、`Unit.scene_graph_parent` 验证脱离原父节点，最后 `World.update_unit`。有链接时重新 capture。一条 link 的引擎调用可阻塞整个回调。 |
| 图与绑定、finish | `companion/copy_stage.lua:447–473` 调 `SharedGraph.describe`、`BoundCapture.new`，再两轮遍历 records 排除只有一个成员的 graph。 `companion/shared_graph.lua:22–49` 遍历 targets 和现场节点，读 scene graph、local pose/scale，循父链带 visited 检查。 `companion/bound_capture.lua:5–36` 读取 `Unit.scene_graph_parent` 建索引及 parent bridge，两个 while 都校验边界和环。随后 `NativeScene.finish(token)` 校验回执的 Unit 数（`companion/native_scene.lua:56–59`），遍历 records 设 linked pose/gait 入口并计数，返回 staged。driver 先登记 candidate/active，再写 `COPY_STAGED`（`companion/copy_driver.lua:338–345`）。 |
| 同步桥与错误清理 | `companion/runtime_entry.lua:52–54` 将上述 scene 命令交给 `stingray.HD2IASNative.scene`。 `native_bridge/pipe_transport.lua:84–98,104–135` 通过 `HD2IASPipeStart/Pump/Stop` 建立传输，`scene` 同步写入、flush、pump、读 4 字节回执头和定长数据，Lua 无调用超时；`pcall` 只能捕获已返回的错误。若 stage 已分配后报错，`companion/copy_stage.lua:475–482,211–276` 调 `release → retirement(false) → World.unlink_unit → retirement(true) → World.destroy_unit`，重新 census、复查 fence 再 `dispose`，未清完的 stage 转隔离；此路径也在 staged 日志之前。 |

`companion/library_catalog.py:31–85` 建库时从各链提取可写物理 node。ROOT_SWING 决定是否包含根 node。Lua stage 使用这一映射及 rig profile 的现场节点布局，未见对 STRIP 表、胶囊端点或二者配对过滤的解析分支。SDK 编译器按 Unit 拆 `chain_links` 并将链、碰撞体、palette 一起传给 HD2PHY1 writer，见 `aqsdk-86b7252/hd2_system/physics_compiler.py:225–234,284–305` 和 [package_model.py](../../HD2SourceMigration/IasPackaging/Scripts/package_model.py#L33)。`begin/schema/finish` 内部的物理配置绑定时点在已交付二进制中，Lua 没有回传该粒度的阶段。常规 `NativeScene.step` 在 stage 日志以后，由 `companion/copy_driver.lua:365–399` 驱动，实际调用见 `companion/copy_stage.lua:542,609`。因此求解拒绝计数不能作为这一段卡死的证据。

## 离线复现结果

`tmp/w50/fixture/rig/` 包含逐项核对 SHA-256 的 47 个现场 Runtime rig 目录文件，以及 W49 头盔 rigbin、身体 rigbin 和原始 hd2phys。原生 DLL 取现场副本。子进程使用同一 Core context 和 60 Hz 单调时间。S1 用 W49 回放的六个身体 Unit 与 startup 头盔预热 60 帧，第 61 帧换成新实例；S2 仅婚纱头盔；S3 同帧绑定婚纱身体和头盔，沿用 W49 绑定方式；S1-overlap 在换装开始的 3 帧保留两顶头盔。各跑 180 个新头盔帧，循环覆盖 W49 构造的七类姿势并施加轻微头颈位移。现场日志只给身体 Unit 数，六个具体 ID 来自 W49 `exact-bind.json`。

每格为一个独立进程，由 Python 父进程用 60 秒看门狗监管。日志逐次落盘记录原生入口和返回，若卡死可看最后停留的导出函数和 frame 序号。以下每格为「是否超时 / 原生拒绝数」。所有 Unit 回执成功且输出矩阵有限，所有进程正常调用 `hd2ias_companion_close_v1` 返回 1。拒绝对应 Core 的 `partial_fallbacks`。

| 序列 | V0 W49 原样 | V1 去链接 | V2 V1 再去腿胶囊 | V3 V0 去全部胶囊 | V4 V0 关 root_swing |
|---|---|---|---|---|---|
| S1，240 帧 | 否 / 26 | 否 / 26 | 否 / 26 | 否 / 0 | 否 / 26 |
| S2，180 帧 | 否 / 26 | 否 / 26 | 否 / 26 | 否 / 0 | 否 / 26 |
| S3，180 帧 | 否 / 26 | 否 / 26 | 否 / 26 | 否 / 0 | 否 / 26 |
| S1-overlap，240 帧 | 否 / 26 | 否 / 26 | 否 / 26 | 否 / 0 | 否 / 26 |

V0–V4 的 capabilities 依次为 1864、1600、1600、1352、1800。V2 和 V3 仅从 collider 表移除选定记录，余下过滤掩码字节原样保留。V4 的 Lua 节点索引缩到 24，V0–V3 都为 30，且用同一 rigbin。因此 B/C/D 对 Lua stage 的节点筛选和链接候选没有引入新的输入。每次通过 HD2PHY1 parser 的长度、CRC、capability 重推导及 rig 槽位匹配校验，另调用与现场文件 SHA-256 一致的 `library_catalog.physical_nodes` 核对索引。可用下列命令重跑。[逐次 JSON](../../tmp/w50/results.json) · [原生调用日志](../../tmp/w50/logs/) · [变体生成记录](../../tmp/w50/prepare.log)

```powershell
python -B tmp/w50/replay.py
python -B tmp/w50/verify.py
```

**可复现范围。** W48 的 `tmp/w48/native_simulation.py:14–20` 导入 `companion/core.py`，其 :59–120 直接调用 `hd2ias_companion_open/catalog/source/profile_v1`，:128–184 用 `policy/status/frame` 提交合成 actor 矩阵和 Unit 列表。离线换装能覆盖 solver context 内的新旧实例替换及共存。游戏内还有包驻留、真实 `World/Unit`、palette 绑定、predecessor lease、pipe pump、实时 actor 和 scene service 帧作用域。检查 PE 导出，桥没有单独的 `prepare/begin/schema/finish` C 接口，scene service 仅导出 `HD2IASBeforeUpdate`、`HD2IASAfterUpdate`、`HD2IASNativeScene`。已知调用边界依赖游戏内 Lua ABI、有效 callback、package provider 和引擎对象。单独用 ctypes 按导出顺序调用无法提供等价输入。能补齐的路线是获得实机该调用链的分段回执或线程栈，或由 IAS 提供带引擎 mock 及同版 scene service 调用契约的离线宿主。

## 根因与剩余候选

| 假设 | 现有证据与界限 |
|---|---|
| H1 链间 STRIP | Runtime 现存 10 份 hd2phys 的 `chain_links` 都为零。婚纱四条均为 STRIP，coupling=1，max_correction=0.25，无 link collisions。V0 和 V1 离线表现一致，V3 保留四条 STRIP 也完整执行。由此排除本轮合成输入下「有 STRIP 就使 Core 卡死」的解释。scene service 对 STRIP 带来的加载差异仍待 B 实机隔离。 |
| H2 增量换装 | 现场旧头盔已经发布，`begin` 会拿其 lease。Core S1 和 overlap 都经过启动旧物理后换绑并成功初始化新实例。合成 Core 层的替换与共存可完成，现场 predecessor lease、资源复用、原件可见性与真实 actor 骨架仍待对照。 |
| H3 头盔的腿部胶囊 | V0 两个腿端点对为 `7→8`（右）、`12→13`（左），两端及躯干端点在 rigbin 均有 0x421 标志、有效 source 索引。10 份 Runtime 中可见 BODY 腿部胶囊，现存逐头盔配置的双端胶囊无腿部附着。V1 与 V2 均 26 次拒绝，V3 全去胶囊降为 0，说明这批离线拒绝在保留躯干胶囊时已经存在。游戏中 `schema/attach/finish` 的实际端点位姿及是否退化未观测，待 B/C 与 D 实机比较。 |
| H4 物理以外的头盔资产或场景 | A 与 W49 保持 O-3、Unit ID 和源 Mod 一致，但 A 的头盔主包 ToC 与 GPU 载荷恢复为无自动物理版本，rigbin 由 144 槽/93 targets 回到 114 槽/63 targets。A 的表现只能定位到「是否需要自动物理生成的整体产物」；结合主包完全相同的 B/C/D 才能进一步区分。 |

ROOT_SWING 已有 startup 头盔 15 条链的可运行先例，对原婚纱 V0 关闭该标志的 V4 离线仍有 26 次拒绝、无超时。婚纱根关节的 radius、stiffness_scale 均为 0，碰撞体组位为 `1<<20` 至 `1<<23`，链组位为 `1<<29`。以上只作为待核对输入。[原生与归档回读](../../tmp/w50/verify.log)

## 修复内容

本轮产出隔离用变体和回放工具。生产生成器、SDK、公共 Lua 和 W49 交付目录未动。通用开关、单元测试以及婚纱和芙洛伦的去链接七姿势与摆动外形回归，等实机差异确认根因后进入修复验证。芙洛伦头盔 `fe0a724363cf098a` 回读有两条 STRIP，继续暂停交测。

## 实机对照包与判定表

均为 O-3 身体 `f9ced2d898787705`、头盔 `a2999407862595df`。每轮先卸载旧组，再装新组的两个 ZIP，保留相同 startup 头盔、同样的身体→头盔顺序和物理策略。每组目录内含一行差异说明。

| 组 | 实际差异 | ZIP |
|---|---|---|
| A | 同一源 Mod 新打包，省略 `--auto-ias-physics`。配套无 hd2phys。 | [主包](../../tmp/w50/test/A-auto-physics-off/IAS_MainMod.zip) · [配套](../../tmp/w50/test/A-auto-physics-off/IAS_Companion.hd2irpack.zip) |
| B | V1。仅去 4 条 STRIP，保留所有胶囊、ROOT_SWING 和 W49 的主包与 rigbin。 | [主包](../../tmp/w50/test/B-no-chain-links/IAS_MainMod.zip) · [配套](../../tmp/w50/test/B-no-chain-links/IAS_Companion.hd2irpack.zip) |
| C | V2。在 B 上只去左右腿胶囊。 | [主包](../../tmp/w50/test/C-no-links-no-leg-capsules/IAS_MainMod.zip) · [配套](../../tmp/w50/test/C-no-links-no-leg-capsules/IAS_Companion.hd2irpack.zip) |
| D | V3。从 V0 去全部四个胶囊，保留原有 STRIP。 | [主包](../../tmp/w50/test/D-no-colliders/IAS_MainMod.zip) · [配套](../../tmp/w50/test/D-no-colliders/IAS_Companion.hd2irpack.zip) |

B/C/D 的 ZIP 回读与 V0 逐成员比较，仅头盔 `.hd2phys` 和 `mod_group.json` 成员哈希有差异，没有需更新的 rigbin 或 shared 引用。SDK `runtime_group.read_member` 对四组成员回读通过，主包用 IAS Archive reader 验证目录与 Unit ID。A 的运行载荷逐项等于 W48 关闭自动物理的归档。各 ZIP 完整 SHA-256 在 [verify.log](../../tmp/w50/verify.log)。

| 同一路径的实机结果（以 W49 已报告卡死为基准） | 能支持的判断 |
|---|---|
| A 也卡在 staged 前 | 复现无需自动物理、144 槽或新增链。优先查共同 Patch 资产、资源就绪和场景注册，以及已发布旧头盔的交接。 |
| A 正常，B 正常，D 卡 | 保留腿胶囊的 B 可用、保留 STRIP 的 D 仍卡，支持链间连接或其 capability 为触发条件。B 对 W49 是直接单改对照。 |
| A 正常，B 正常，D 也正常 | 去 links 或去碰撞体都能避开现场故障。支持二者组合触发或各自改变了初始化条件，仍需稳定复测才能判定单独 STRIP 的责任。 |
| A 正常，B 卡，C 正常 | 在去链接后的相同头盔上，移除腿胶囊足以避开卡点。D 若也正常，进一步支持腿部端点路径。D 若仍卡，保留 STRIP 时另有触发因素。 |
| A 正常，B/C 卡，D 正常 | 移除全部胶囊可绕开卡点，单去腿胶囊未绕开。优先验证躯干胶囊及碰撞加载，或追加 V0 仅去腿胶囊的对照，区分与 STRIP 的交互。 |
| A 正常，B/C/D 都卡 | 剩余共同变量包括扩展 rig/权重、自动物理节点、ROOT_SWING 和含物理的原生注册路径。下一轮可拿 V4 替换已完成的一组，或者在相同组做冷绑定与 startup→婚纱的顺序对照。 |
| 同一组冷绑定通过、旧头盔→婚纱卡 | 支持 H2；记录两次 `COPY_STAGED` 前后的日志，区分新 lease 注册和后续 publish/retirement。 |

## 构建与测试原文

- 新建 A 的 CLI 原文为 `"errors": []`、`"isSuccess": true`、`"autoPhysics": null`，组包回读成功。[封包 JSON](../../tmp/w50/baseline.json)
- 原生重放与 ZIP 校验原文 `Native runs 20 ok timeouts 0 errors 0 range 0.696 0.761`。[校验日志](../../tmp/w50/verify.log)
- 在任务沙盒中用 W46 已有的 Lupa LuaJIT 包装器运行仓库原 Lua harness。原文 `合计 PASS=494 FAIL=0；红=0`。缺外部夹具跳过 `conform-stub-test.lua`、`lift-probe-test.lua`，这套用例覆盖仓库 PhysBoneCompat。[Lua 回归](../../tmp/w50/lua-regressions.log)
- 生产代码无变动，本轮未运行 .NET Debug 构建及全量测试。`Hd2MaterialTemplateTests.EmbeddedTemplatesAreUsedWhenNoSdkDirectoryExists` 是 W49 记录的已知失败，本轮未复测。复用了现有 Python/NumPy、Lupa、CLI 和现有 SDK，未安装工具。

## 待决

1. 由实机回填 A/B/C/D 哪组卡、最后一条 pipeline 日志以及是否出现 `COPY_STAGED`。如果同组能够稳定复现，优先区分 `prepare` 是否返回以及 `begin/schema/finish`、spawn、native link 中的最后进入和最后返回位置。当前没有实机线程栈或这些细粒度回执。
2. 实机数据支持某个变量后，再选生成器的通用规则及其适用域，补单元测试和所需外形、产物哈希回归。芙洛伦维持暂停交测。
