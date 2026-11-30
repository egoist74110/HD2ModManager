# W43 自动补物理

七份 Patch 已生成并通过回读与重复生成比对。金狮两个 Unit 的 LOD0 改写顶点中位新链权重为 0.9999，站姿粗辫沿背下垂。Blender 观感验收仍有未通过项，主要是金狮辫尾低于地面参考、婚纱层间夹入、Manuka 内褶聚集和部分短网格边的平滑性。

## 实现

- 自由段从固定边计算网格测地距离。过渡带宽取 `0.17 × 骨架尺度`，限制在部位测地长度的 20% 到 40%。固定点保留原始字节。离开过渡带后，所有旧骨的权重转给新链。四槽过渡带保留能容纳的较强旧影响，按原比例分配旧权重余额。新骨在 bind 姿态下复用链锚的蒙皮变换。写入和回读逐点核对编码总量精确相等，包含原始总量略偏离 1 的顶点。
- 单链相邻节使用 smoothstep。宽件按横向方向选择两链，在两列骨节间的三角形条带插值。三角形共边得到同一组贡献，最多三个新骨影响，第四槽可用同骨索引补细粒度量化残差。兼容缝顶点用同一权重目标，写回后比较各新骨汇总权重。
- Blender 的首轮结果暴露了两个识别问题。旧金狮候选主要覆盖细发束。婚纱的宽长发曾被识别成头纱，实际头纱没有入选。Patch 分析现在用后脑头骨带权的发根、背后悬垂轮廓和辅助骨重叠来识别混合骨权重的长发。离散延伸还须有实际接触。宽片另核对切掉冠部后的横向连通性。头皮附近用骨架尺度设定固定区。鞋尖方向按脚掌球骨、鞋尖的优先级判定。规则只使用当前模型的几何、骨骼与绑权。
- 悬垂链用受限二次曲线拟合。控制点最大横向偏差为弦长的三分之一，避免直接穿过有噪声的逐箱中心。目标段长取骨架尺度的 30% 与三倍中位边长中的较大值，上限同时核对 TransformInfo、各 LOD palette 与材质 remap。根节的锥角按 bind 切线与向下方向的夹角计算，余节分摊额外转角。圆锥限制转角，仍无法感知躯干表面。
- 保留部位覆盖检查、冲突整包跳过、胸部需显式选择、旧 rig 记录合并和普通 Patch 输出。Patch 仍由原有 writer 生成并核对类型表、资源和 64 字节 GPU 对齐。婚纱三份按重新分析得到的相应部位 ID 显式选择。样本名只出现在验收脚本中。

## v3 参数

四类采用 `tipMass = 500`，按 Lua 的 `0.01905` 换算为 9.525 m/s²。刚度与阻尼在 yaw 和 pitch 使用相同值。Along 仍用 100 / 0。W41 的作者值提供部位基线，v3 用近地表重力和略高于临界的阻尼，让低刚度提供弱回正。头纱沿用披风的来源，因为 W41 作者骨样本没有头纱标签。

| 部位 | W41 来源 | v3 K / D | 阻尼比 | 典型单节 0.15 m 的 g/(K·L) |
| --- | --- | ---: | ---: | ---: |
| 长发 | 6 包、80 骨 | 10 / 7 | 1.11 | 6.35 rad，364° |
| 头纱 | 披风来源 | 8 / 7 | 1.24 | 7.94 rad，455° |
| 裙摆 | 4 包、48 骨 | 16 / 9 | 1.13 | 3.97 rad，227° |
| 披风／飘带 | 5 包、38 骨 | 12 / 8 | 1.15 | 5.29 rad，303° |

该角度来自小角度公式，数值超过其近似区间，表示角度约束和大转角几何会主导求解。实际重力位移与相邻节夹角取 Lua 测量。披风／飘带本批无独立回读样本，表中只列公式值。

## 复验方法

- Lua 从真实 GPU 尾部容器读 rig，通过仓库 `select_rig`、`attach`、`step_tip`、`local_rotations` 计算。每个姿势从各自固定的锚位姿起步，只有重力，步长 1/120 s，共 60 s。记录最后一秒模拟尖端漂移、每节长度、相邻节夹角和写骨轴角。末端下垂为 `Σ L × (bind 方向 Z − 稳态方向 Z)`，表示用该姿势相对无物理状态向下移动的量。还沿用 W41 方式在站立稳态后驱动锚点三秒，检查有限响应。
- Blender 4.3.2 后台能启用本机 HD2 插件，参考脚本定位模块后，插件在创建对象时要求已持久启用的插件偏好，后台返回 `KeyError: io_scene_helldivers2_AQ`。使用任务目录内的 C# Unit 回读导出和 Blender Python 最小导入，数据包含 LOD0 三角形、真实骨与顶点权重、bind 矩阵。Blender 用线性骨架蒙皮施加合成身体姿态和仓库 Lua 的局部旋转。婚纱和 Manuka 本体加入同 Patch 的 Torso 槽网格作背景和测量参考。统一灰色材质，橙色标记有新链权重的面。 [插件回退日志](../../tmp/w43/blender-addon-retry.log)
- 深度采用头发或头纱顶点向背后与向前投射到参考躯干双面，取背面方向的命中距离，背向搜索上限 120 mm。原件与派生件都计算。开口甲片和互相覆盖的表面会影响命中，数值是定向夹入估计。接缝距离只比较 bind 中位置相同且原法线、骨权重相容的副本。边伸缩统计比较同一网格边在该姿势下的派生长度与原件长度。

## 权重与回读

独立回读按 LOD0、材质 remap 和真实骨号计算。P50 / P90 / 最大沿用 W42 探针口径，只看新链权重为正的顶点。下半段及发梢列取各进度箱的中位数。固定点保留原权重，最前面的进度箱也包含已进入过渡带的点。短边诊断统计 15 mm 内接边两端的新骨分布 L1 差值。0 表示同分布，2 约等于完全换骨。

| 样本及 Unit | LOD0 改写 | P50 / P90 / 最大 | 下半段各箱 P50 | 尾箱 P50 | 短边 P95 / 最大 | 最大静止位移 m |
| --- | ---: | --- | --- | ---: | --- | ---: |
| 金狮 FS-37SC 1438b7c93b07407d longHair | 21,044 | 0.9999 / 1.0001 / 1.0003 | 1.0000–1.0000 | 1.0000 | 0.191 / 0.284 | 3.626e-07 |
| 金狮 FS-37SC 488d2cb9f60413f2 longHair | 21,040 | 0.9999 / 1.0001 / 1.0003 | 1.0000–1.0000 | 1.0000 | 0.190 / 0.284 | 3.629e-07 |
| 婚纱仅长发 8a026ed4c1830deb longHair | 9,295 | 0.9999 / 1.0002 / 1.0002 | 1.0000–1.0001 | 1.0000 | 0.282 / 0.650 | 3.601e-07 |
| 婚纱仅头纱 8a026ed4c1830deb veil | 653 | 0.9998 / 1.0002 / 1.0002 | 1.0000–1.0000 | 1.0000 | 0.490 / 0.839 | 2.407e-07 |
| 婚纱双补 8a026ed4c1830deb longHair | 9,295 | 0.9999 / 1.0002 / 1.0002 | 1.0000–1.0001 | 1.0000 | 0.282 / 0.650 | 3.601e-07 |
| 婚纱双补 8a026ed4c1830deb veil | 653 | 0.9998 / 1.0002 / 1.0002 | 1.0000–1.0000 | 1.0000 | 0.490 / 0.839 | 2.407e-07 |
| Manuka 裙子 70e7fbb31e1d0b37 skirt | 4,304 | 0.6438 / 1.0000 / 1.0000 | 1.0000–1.0000 | 1.0000 | 0.122 / 0.493 | 1.819e-07 |
| Manuka 本体长发 518852b536a151ef longHair | 13,906 | 1.0000 / 1.0002 / 1.0002 | 1.0000–1.0000 | 1.0000 | 0.383 / 0.645 | 4.854e-07 |
| 2893963355 合并 3f79c563306f0006 accessory | 16 | 1.0000 / 1.0000 / 1.0000 | 1.0000–1.0000 | 1.0000 | 0.000 / 0.000 | 1.204e-07 |
| 2893963355 合并 3f79c563306f0006 accessory | 20 | 1.0000 / 1.0000 / 1.0000 | 1.0000–1.0000 | 1.0000 | 0.000 / 0.000 | 2.384e-07 |
| 保留样本 金狮 TG 03f604f060d6f93b longHair | 20,927 | 0.9999 / 1.0001 / 1.0003 | 1.0000–1.0000 | 1.0000 | 0.169 / 0.811 | 3.589e-07 |
| 保留样本 金狮 TG d65cf7c1fcbe0991 longHair | 20,935 | 0.9999 / 1.0001 / 1.0003 | 1.0000–1.0000 | 1.0000 | 0.169 / 0.811 | 3.592e-07 |
| 保留样本 Airi Body 7892817e6d8181e1 longHair | 3,120 | 1.0000 / 1.0000 / 1.0000 | 1.0000–1.0000 | 1.0000 | 0.220 / 0.298 | 1.274e-07 |
| 保留样本 Airi Body 7892817e6d8181e1 longHair | 3,120 | 1.0000 / 1.0000 / 1.0000 | 1.0000–1.0000 | 1.0000 | 0.220 / 0.298 | 1.264e-07 |
| 保留样本 芙洛伦翠雀媚 8a026ed4c1830deb longHair | 5,890 | 1.0000 / 1.0000 / 1.0002 | 1.0000–1.0000 | 1.0000 | 0.328 / 0.621 | 2.407e-07 |

[分箱权重曲线 PNG](../../tmp/w43/weight-curves.png) · [完整权重统计](../../tmp/w43/weight-stats.json)

## Lua 静止与驱动探针

每行对应一条新链。负下垂表示相对该姿势的 bind 末端略升。最后一列是站姿 70 / 50 mm 双轴锚点驱动的峰值，扣除锚位移。求解坐标逐步检查有限性。

| 样本及 Unit · 链号 | 节数 | 链长 mm | 站姿下垂 mm | 七姿势下垂范围 mm | 站姿节间角 ° | 七姿势最大节间角 ° | 最后一秒最大漂移 mm | 驱动峰值 mm |
| --- | ---: | ---: | ---: | --- | --- | ---: | ---: | ---: |
| 金狮 FS-37SC 488d2cb9f60413f2 · longhair/0 | 16 | 1984 | 170.5 | -51.3–847.3 | 4.8 / 2.2 / 0.7 / 1.9 / 2.5 / 2.6 / 2.6 / 2.6 / 2.6 / 2.6 / 2.5 / 2.5 / 2.5 / 2.3 / 0.2 | 5.7 | 0.142 | 95.6 |
| 金狮 FS-37SC 1438b7c93b07407d · longhair/0 | 16 | 1984 | 170.6 | -51.2–847.4 | 4.8 / 2.2 / 0.7 / 1.9 / 2.5 / 2.6 / 2.6 / 2.6 / 2.6 / 2.6 / 2.5 / 2.5 / 2.5 / 2.3 / 0.2 | 5.7 | 0.141 | 95.6 |
| 婚纱仅长发 8a026ed4c1830deb · longhair/0 | 4 | 514 | 34.0 | 18.7–103.4 | 0.2 / 0.7 / 3.6 | 6.0 | 0.153 | 73.6 |
| 婚纱仅长发 8a026ed4c1830deb · longhair/1 | 6 | 684 | 85.6 | 16.6–269.7 | 10.0 / 4.6 / 0.9 / 1.5 / 2.0 | 12.7 | 0.465 | 79.9 |
| 婚纱仅长发 8a026ed4c1830deb · longhair/2 | 4 | 518 | 38.7 | 21.9–112.9 | 2.9 / 1.8 / 3.4 | 6.6 | 0.117 | 80.7 |
| 婚纱仅头纱 8a026ed4c1830deb · veil/0 | 5 | 520 | 111.9 | 32.4–236.5 | 8.5 / 8.6 / 7.6 / 5.9 | 10.3 | 1.959 | 84.8 |
| 婚纱仅头纱 8a026ed4c1830deb · veil/1 | 5 | 524 | 121.7 | 37.2–249.5 | 8.4 / 8.5 / 7.4 / 6.0 | 10.5 | 0.076 | 86.3 |
| 婚纱双补 8a026ed4c1830deb · longhair/0 | 4 | 514 | 34.0 | 18.7–103.4 | 0.2 / 0.7 / 3.6 | 6.0 | 0.153 | 73.6 |
| 婚纱双补 8a026ed4c1830deb · longhair/1 | 6 | 684 | 85.6 | 16.6–269.7 | 10.0 / 4.6 / 0.9 / 1.5 / 2.0 | 12.7 | 0.465 | 79.9 |
| 婚纱双补 8a026ed4c1830deb · longhair/2 | 4 | 518 | 38.7 | 21.9–112.9 | 2.9 / 1.8 / 3.4 | 6.6 | 0.117 | 80.7 |
| 婚纱双补 8a026ed4c1830deb · veil/0 | 5 | 520 | 111.9 | 32.4–236.5 | 8.5 / 8.6 / 7.6 / 5.9 | 10.3 | 1.959 | 84.8 |
| 婚纱双补 8a026ed4c1830deb · veil/1 | 5 | 524 | 121.7 | 37.2–249.5 | 8.4 / 8.5 / 7.4 / 6.0 | 10.5 | 0.076 | 86.3 |
| Manuka 裙子 70e7fbb31e1d0b37 · skirt/0 | 2 | 202 | 94.0 | 94.0–94.0 | 19.9 | 19.9 | 0.026 | 68.0 |
| Manuka 裙子 70e7fbb31e1d0b37 · skirt/1 | 2 | 184 | 101.4 | 101.4–101.4 | 21.4 | 21.4 | 1.405 | 56.4 |
| Manuka 裙子 70e7fbb31e1d0b37 · skirt/2 | 3 | 273 | 65.1 | 65.1–65.1 | 11.8 / 12.0 | 12.0 | 0.131 | 60.5 |
| Manuka 裙子 70e7fbb31e1d0b37 · skirt/3 | 3 | 258 | 42.2 | 42.2–42.2 | 13.0 / 10.9 | 13.0 | 0.078 | 60.1 |
| Manuka 裙子 70e7fbb31e1d0b37 · skirt/4 | 3 | 274 | 64.6 | 64.6–64.6 | 11.8 / 12.2 | 12.2 | 0.185 | 63.4 |
| Manuka 裙子 70e7fbb31e1d0b37 · skirt/5 | 3 | 290 | 90.5 | 90.5–90.5 | 10.2 / 13.7 | 13.7 | 0.137 | 55.7 |
| Manuka 本体长发 518852b536a151ef · longhair/0 | 6 | 706 | 28.5 | 22.9–154.4 | 5.5 / 4.1 / 3.4 / 3.1 / 6.0 | 11.1 | 0.195 | 82.8 |
| Manuka 本体长发 518852b536a151ef · longhair/1 | 6 | 693 | 38.9 | 17.5–166.3 | 4.1 / 3.7 / 3.6 / 3.3 / 6.0 | 11.1 | 0.094 | 79.3 |
| 2893963355 合并 3f79c563306f0006 · accessory/0 | 2 | 96 | 27.7 | 19.6–27.7 | 16.0 | 16.0 | 0.015 | 43.2 |
| 2893963355 合并 3f79c563306f0006 · accessory/0 | 2 | 95 | 28.3 | 20.1–28.3 | 16.3 | 16.3 | 0.175 | 43.6 |
| 保留样本 金狮 TG d65cf7c1fcbe0991 · longhair/0 | 5 | 1631 | 150.8 | 37.9–446.6 | 5.9 / 7.1 / 7.1 / 6.0 | 8.8 | 0.165 | 123.4 |
| 保留样本 金狮 TG d65cf7c1fcbe0991 · longhair/1 | 6 | 1967 | 215.7 | 23.0–605.9 | 1.8 / 1.4 / 1.0 / 0.5 / 2.0 | 6.0 | 0.185 | 104.9 |
| 保留样本 金狮 TG d65cf7c1fcbe0991 · longhair/2 | 6 | 1914 | 195.6 | 21.3–568.5 | 1.2 / 0.8 / 0.4 / 0.9 / 2.2 | 6.0 | 0.504 | 104.9 |
| 保留样本 金狮 TG 03f604f060d6f93b · longhair/0 | 5 | 1632 | 154.0 | 35.9–445.9 | 5.1 / 6.0 / 6.0 / 6.0 | 7.4 | 0.115 | 122.5 |
| 保留样本 金狮 TG 03f604f060d6f93b · longhair/1 | 6 | 1967 | 215.7 | 23.0–606.0 | 1.8 / 1.4 / 1.0 / 0.5 / 2.0 | 6.0 | 0.184 | 104.9 |
| 保留样本 金狮 TG 03f604f060d6f93b · longhair/2 | 6 | 1915 | 195.7 | 21.3–568.7 | 1.2 / 0.8 / 0.4 / 0.9 / 2.2 | 6.0 | 0.491 | 104.8 |
| 保留样本 Airi Body 7892817e6d8181e1 · longhair/0 | 5 | 626 | 64.6 | 21.8–157.4 | 11.7 / 6.2 / 3.8 / 5.8 | 17.8 | 1.164 | 87.4 |
| 保留样本 Airi Body 7892817e6d8181e1 · longhair/0 | 5 | 626 | 64.6 | 21.8–157.4 | 11.7 / 6.2 / 3.8 / 5.8 | 17.8 | 1.164 | 89.1 |
| 保留样本 芙洛伦翠雀媚 8a026ed4c1830deb · longhair/0 | 6 | 634 | 82.5 | 25.5–245.1 | 7.9 / 5.1 / 3.2 / 2.7 / 6.0 | 8.7 | 0.187 | 94.9 |
| 保留样本 芙洛伦翠雀媚 8a026ed4c1830deb · longhair/1 | 4 | 483 | 48.6 | 33.8–127.7 | 11.1 / 10.0 / 8.4 | 21.8 | 0.190 | 89.5 |

预期链均挂载。 合并样本逐载体核对旧骨参数、骨名、父名和顺序，记录数 [26]。 [Lua 各姿势和骨轴角](../../tmp/w43/steady-results.json)

## 确定性和实测副本

每份以相同源和确定的部位选择重复生成，逐文件 SHA-256 和部位结果相同。生成前后源目录清单摘要相同。实测副本的文件名和字节与派生件相同，合并样本从 Overwrite/ 取载体。 [派生件](../../tmp/w43/out/) · [仅 Patch 实测副本](../../tmp/w43/test/) · [摘要明细](../../tmp/w43/repro-results.json)

| 样本 | 派生件文件数 | 清单 SHA-256 |
| --- | ---: | --- |
| Manuka 裙子 | 5 | a34005b612068193eded869ddfdad10f4c6f1f648e462caa07454c5afdc52c72 |
| 婚纱仅长发 | 4 | 229f4f6edf57fb997d4cd97740e4fcde697f19f82523872c1c6e5c0ec9d84f8c |
| 婚纱仅头纱 | 4 | f1d972fbbf8480f22de3a654759b2b9191fefcd2ca9a21b23d0aa428f5fd7993 |
| 婚纱双补 | 4 | e677d84f49360884abd6a3fe93315c05d68699e0a53d879022e098cfff4109b8 |
| 金狮 FS-37SC | 5 | da7b158c90c2de46acdac34424ed2fb8010d9175cae2e458e3205cc1966f1b6e |
| Manuka 本体长发 | 4 | 9e5c83cb0e5a1f5f1b742cbe23159225938daad5c9c2ac5bc03cccdeedd47aaa |
| 2893963355 合并 | 21 | 924b4006423774e11d5f865ca8532b115093e7c6290fbb70c0cb7875b1e6ac50 |

## 构建与回归

- Debug 整个 solution 沿用 W34 串行目标，退出 0。原文「已成功生成。」「0 个警告」「0 个错误」。 [构建日志](../../tmp/w43/build.log)
- 所有 .NET 调用使用 -nodeReuse:false -m:8 -p:NuGetAudit=false。定向自动补物理夹具通过 29、失败 0。 夹具包含四槽自由段接管、过渡曲线、次正规数残差、宽件权重连续性、静止等效、容量和确定性。 [定向日志](../../tmp/w43/test-auto-physics.log)
- Lua 命令行缺 Lua 5.1，使用机器已有的 Lupa LuaJIT 运行同一个仓库 harness。 原文「合计 PASS=486 FAIL=0；红=0」，两个缺外部夹具用例跳过。新增安装数为 0。 [Lua 日志](../../tmp/w43/lua-regressions.log)

| 程序集 | 全量输出原文 |
| --- | --- |
| Decryptor.Tests | 已通过! - 失败:     0，通过:     5，已跳过:     0，总计:     5，持续时间: 13 ms - Decryptor.Tests.dll (net8.0) |
| HD2ModAdaptation.Tests | 已通过! - 失败:     0，通过:   212，已跳过:     0，总计:   212，持续时间: 144 ms - HD2ModAdaptation.Tests.dll (net8.0) |
| HD2ModCli.Tests | 已通过! - 失败:     0，通过:   213，已跳过:     0，总计:   213，持续时间: 6 s - HD2ModCli.Tests.dll (net10.0) |
| HD2ModCore.Tests | 已通过! - 失败:     0，通过:  1869，已跳过:     0，总计:  1869，持续时间: 34 s - HD2ModCore.Tests.dll (net10.0) |
| HD2SourceMigration.Tests | 失败!  - 失败:     1，通过:   624，已跳过:     1，总计:   626，持续时间: 5 s - HD2SourceMigration.Tests.dll (net8.0) |
| HD2SourceModel.Tests | 已通过! - 失败:     0，通过:    72，已跳过:     0，总计:    72，持续时间: 36 ms - HD2SourceModel.Tests.dll (net8.0) |

全量合计通过 **2,995**、失败 **1**、跳过 **1**、总计 **2,997**。材质模板测试 Hd2MaterialTemplateTests.EmbeddedTemplatesAreUsedWhenNoSdkDirectoryExists 在工作树内 TEMP 找到仓库 SDK，本测试期望 embedded。 [迁移测试原文](../../tmp/w43/test-HD2SourceMigration.Tests.log)

## Blender 逐姿势目检

每张图左侧为原 Mod，右侧为派生件。橙色为实际改权区域。跑步为合成身体姿势下的重力稳态，检查范围为一帧。

### 金狮 FS-37SC 粗辫

辫身由新链接管，侧看上半段比原件更靠近背部。发根保有贴头轮廓。辫尾是否近地受限见待决。 [七姿势三视角合图](../../tmp/w43/blender/gold-lion/contact.png)

| 姿势 | 侧面 | 背面 | 45° | 最深夹入估计 原 → 派生 mm |
| --- | --- | --- | --- | ---: |
| 站立 | 比较辫身与背的间隙 [图](../../tmp/w43/blender/gold-lion/stand-side.png) | 检查辫节与辫尾轮廓 [图](../../tmp/w43/blender/gold-lion/stand-back.png) | 看发根和上身交界 [图](../../tmp/w43/blender/gold-lion/stand-oblique.png) | 0.0 → 119.9 |
| 低头 30° | 低头拉开上段与领口的间隔 [图](../../tmp/w43/blender/gold-lion/head-down-side.png) | 看辫身是否沿中线下垂 [图](../../tmp/w43/blender/gold-lion/head-down-back.png) | 比辫跟颈肩的相对位置 [图](../../tmp/w43/blender/gold-lion/head-down-oblique.png) | 0.0 → 0.0 |
| 抬头 20° | 抬头缩小颈后空间 [图](../../tmp/w43/blender/gold-lion/head-up-side.png) | 查辫尾的横向形状 [图](../../tmp/w43/blender/gold-lion/head-up-back.png) | 看发根贴合与辫尾 [图](../../tmp/w43/blender/gold-lion/head-up-oblique.png) | 0.0 → 119.6 |
| 左转 45° | 左转时粗辫偏到一侧 [图](../../tmp/w43/blender/gold-lion/turn-left-side.png) | 看辫节是否仍连成一串 [图](../../tmp/w43/blender/gold-lion/turn-left-back.png) | 对照肩边遮挡 [图](../../tmp/w43/blender/gold-lion/turn-left-oblique.png) | 0.0 → 8.7 |
| 右转 45° | 右转时粗辫反向偏移 [图](../../tmp/w43/blender/gold-lion/turn-right-side.png) | 检查相反一侧发根 [图](../../tmp/w43/blender/gold-lion/turn-right-back.png) | 对照辫身和肩的重叠 [图](../../tmp/w43/blender/gold-lion/turn-right-oblique.png) | 0.0 → 15.1 |
| 上身前倾 30° | 前倾时比背部与辫身交界 [图](../../tmp/w43/blender/gold-lion/lean-side.png) | 看下半段是否仍向下 [图](../../tmp/w43/blender/gold-lion/lean-back.png) | 检查颈后到下背 [图](../../tmp/w43/blender/gold-lion/lean-oblique.png) | 0.0 → 22.9 |
| 跑步合成帧 | 合成跑姿下检查辫身垂度 [图](../../tmp/w43/blender/gold-lion/run-side.png) | 看颈肩偏移后辫节连贯性 [图](../../tmp/w43/blender/gold-lion/run-back.png) | 看辫尾与身体的相对偏移 [图](../../tmp/w43/blender/gold-lion/run-oblique.png) | 0.0 → 30.1 |

站姿边长比 P05 / P50 / P95 为 0.93 / 1.00 / 1.19。七姿势相容接缝最大距离为 0.01 mm。 [数值明细](../../tmp/w43/blender/gold-lion/metrics.json)

### 婚纱仅长发

长发主体向背部收拢，发根保留头部轮廓。长发与背部有夹入，部分原静态发饰与发束离开，结论未达标。 [七姿势三视角合图](../../tmp/w43/blender/wedding-hair/contact.png)

| 姿势 | 侧面 | 背面 | 45° | 最深夹入估计 原 → 派生 mm |
| --- | --- | --- | --- | ---: |
| 站立 | 长发比原件更近背 [图](../../tmp/w43/blender/wedding-hair/stand-side.png) | 两侧发束间露出甲片 [图](../../tmp/w43/blender/wedding-hair/stand-back.png) | 可见残留发饰与发束分离 [图](../../tmp/w43/blender/wedding-hair/stand-oblique.png) | 0.0 → 55.9 |
| 低头 30° | 发尾比原件更向下 [图](../../tmp/w43/blender/wedding-hair/head-down-side.png) | 背中发束收拢 [图](../../tmp/w43/blender/wedding-hair/head-down-back.png) | 肩下发片仍有层叠 [图](../../tmp/w43/blender/wedding-hair/head-down-oblique.png) | 0.0 → 0.0 |
| 抬头 20° | 侧面发尾接近甲片 [图](../../tmp/w43/blender/wedding-hair/head-up-side.png) | 看两侧发饰偏移 [图](../../tmp/w43/blender/wedding-hair/head-up-back.png) | 可见发束与原有薄片错开 [图](../../tmp/w43/blender/wedding-hair/head-up-oblique.png) | 0.0 → 91.4 |
| 左转 45° | 侧边细发卷向肩部 [图](../../tmp/w43/blender/wedding-hair/turn-left-side.png) | 背后左右发束间距改变 [图](../../tmp/w43/blender/wedding-hair/turn-left-back.png) | 看较近一侧的发束错层 [图](../../tmp/w43/blender/wedding-hair/turn-left-oblique.png) | 0.0 → 117.7 |
| 右转 45° | 下背发束向转头侧靠近 [图](../../tmp/w43/blender/wedding-hair/turn-right-side.png) | 背中可见甲片遮挡 [图](../../tmp/w43/blender/wedding-hair/turn-right-back.png) | 观察发束与短发饰分离 [图](../../tmp/w43/blender/wedding-hair/turn-right-oblique.png) | 0.0 → 115.5 |
| 上身前倾 30° | 原件发尾向后平伸，派生发尾转为下垂 [图](../../tmp/w43/blender/wedding-hair/lean-side.png) | 观察后领附近夹入 [图](../../tmp/w43/blender/wedding-hair/lean-back.png) | 可见原静态碎片仍留在后侧 [图](../../tmp/w43/blender/wedding-hair/lean-oblique.png) | 0.0 → 69.9 |
| 跑步合成帧 | 侧看头发重心下移 [图](../../tmp/w43/blender/wedding-hair/run-side.png) | 看离散发饰位置 [图](../../tmp/w43/blender/wedding-hair/run-back.png) | 检查肩下重叠 [图](../../tmp/w43/blender/wedding-hair/run-oblique.png) | 0.0 → 82.3 |

站姿边长比 P05 / P50 / P95 为 0.80 / 1.01 / 1.45。七姿势相容接缝最大距离为 0.00 mm。 [数值明细](../../tmp/w43/blender/wedding-hair/metrics.json)

### 婚纱仅头纱

固定冠部轮廓稳定，纱边向下收拢。纱面进入原长发层，部分角度下折面仍显眼。 [七姿势三视角合图](../../tmp/w43/blender/wedding-veil/contact.png)

| 姿势 | 侧面 | 背面 | 45° | 最深夹入估计 原 → 派生 mm |
| --- | --- | --- | --- | ---: |
| 站立 | 纱边靠近肩后 [图](../../tmp/w43/blender/wedding-veil/stand-side.png) | 中部纱面被长发遮挡 [图](../../tmp/w43/blender/wedding-veil/stand-back.png) | 外沿局部内折 [图](../../tmp/w43/blender/wedding-veil/stand-oblique.png) | 0.0 → 5.7 |
| 低头 30° | 纱垂向肩胛方向 [图](../../tmp/w43/blender/wedding-veil/head-down-side.png) | 后方仍可见展开的纱边 [图](../../tmp/w43/blender/wedding-veil/head-down-back.png) | 比照低头时纱边的厚轮廓 [图](../../tmp/w43/blender/wedding-veil/head-down-oblique.png) | 0.0 → 0.0 |
| 抬头 20° | 纱面与发束相交 [图](../../tmp/w43/blender/wedding-veil/head-up-side.png) | 长发遮住下缘中央 [图](../../tmp/w43/blender/wedding-veil/head-up-back.png) | 右侧下沿缩入长发 [图](../../tmp/w43/blender/wedding-veil/head-up-oblique.png) | 0.0 → 25.4 |
| 左转 45° | 纱面随头转再向下 [图](../../tmp/w43/blender/wedding-veil/turn-left-side.png) | 左右腰线附近的遮挡不同 [图](../../tmp/w43/blender/wedding-veil/turn-left-back.png) | 胸肩侧边可见纱片 [图](../../tmp/w43/blender/wedding-veil/turn-left-oblique.png) | 0.0 → 0.0 |
| 右转 45° | 远侧纱边被长发挡住 [图](../../tmp/w43/blender/wedding-veil/turn-right-side.png) | 背部中央剩余少量可见纱片 [图](../../tmp/w43/blender/wedding-veil/turn-right-back.png) | 观察纱与发层交错 [图](../../tmp/w43/blender/wedding-veil/turn-right-oblique.png) | 0.0 → 107.6 |
| 上身前倾 30° | 原纱向后伸，派生纱下落至长发层 [图](../../tmp/w43/blender/wedding-veil/lean-side.png) | 背中纱面被发束分割 [图](../../tmp/w43/blender/wedding-veil/lean-back.png) | 检查肩后处的层间关系 [图](../../tmp/w43/blender/wedding-veil/lean-oblique.png) | 0.0 → 66.1 |
| 跑步合成帧 | 下沿从向后伸改为向下 [图](../../tmp/w43/blender/wedding-veil/run-side.png) | 中央纱层仍局部遮挡 [图](../../tmp/w43/blender/wedding-veil/run-back.png) | 外侧纱边比原件更靠肩 [图](../../tmp/w43/blender/wedding-veil/run-oblique.png) | 0.0 → 74.0 |

站姿边长比 P05 / P50 / P95 为 0.79 / 1.01 / 1.57。七姿势相容接缝最大距离为 0.00 mm。 [数值明细](../../tmp/w43/blender/wedding-veil/metrics.json)

### 婚纱长发与头纱双补

两层都受重力，发根仍可跟随头部。下沿重叠与原静态发饰脱离仍可见，结论未达标。 [七姿势三视角合图](../../tmp/w43/blender/wedding-hair-veil/contact.png)

| 姿势 | 侧面 | 背面 | 45° | 最深夹入估计 原 → 派生 mm |
| --- | --- | --- | --- | ---: |
| 站立 | 对照两层同时向下后的侧面间隔 [图](../../tmp/w43/blender/wedding-hair-veil/stand-side.png) | 看两层中央的遮挡 [图](../../tmp/w43/blender/wedding-hair-veil/stand-back.png) | 检查后领和发饰 [图](../../tmp/w43/blender/wedding-hair-veil/stand-oblique.png) | 0.0 → 55.9 |
| 低头 30° | 观察低头后纱边对发束的覆盖 [图](../../tmp/w43/blender/wedding-hair-veil/head-down-side.png) | 看背中纱面和发束交叉 [图](../../tmp/w43/blender/wedding-hair-veil/head-down-back.png) | 比较下方轮廓 [图](../../tmp/w43/blender/wedding-hair-veil/head-down-oblique.png) | 0.0 → 0.0 |
| 抬头 20° | 观察抬头时近背距离 [图](../../tmp/w43/blender/wedding-hair-veil/head-up-side.png) | 看发尾的成束状态 [图](../../tmp/w43/blender/wedding-hair-veil/head-up-back.png) | 检查纱与头饰接合 [图](../../tmp/w43/blender/wedding-hair-veil/head-up-oblique.png) | 0.0 → 91.4 |
| 左转 45° | 比两层随左转的偏移 [图](../../tmp/w43/blender/wedding-hair-veil/turn-left-side.png) | 看发束之间露出的纱面 [图](../../tmp/w43/blender/wedding-hair-veil/turn-left-back.png) | 观察肩侧遮挡 [图](../../tmp/w43/blender/wedding-hair-veil/turn-left-oblique.png) | 0.0 → 117.7 |
| 右转 45° | 比两层随右转的偏移 [图](../../tmp/w43/blender/wedding-hair-veil/turn-right-side.png) | 查远侧纱边 [图](../../tmp/w43/blender/wedding-hair-veil/turn-right-back.png) | 对照发尾与发饰位置 [图](../../tmp/w43/blender/wedding-hair-veil/turn-right-oblique.png) | 0.0 → 115.5 |
| 上身前倾 30° | 前倾时两层下垂，肩后仍有交错 [图](../../tmp/w43/blender/wedding-hair-veil/lean-side.png) | 看背中层间遮挡 [图](../../tmp/w43/blender/wedding-hair-veil/lean-back.png) | 检查接近躯干的薄层 [图](../../tmp/w43/blender/wedding-hair-veil/lean-oblique.png) | 0.0 → 69.9 |
| 跑步合成帧 | 看合成跑姿下的纱边 [图](../../tmp/w43/blender/wedding-hair-veil/run-side.png) | 看双层下沿高度 [图](../../tmp/w43/blender/wedding-hair-veil/run-back.png) | 检查轮廓中残留的静态发饰 [图](../../tmp/w43/blender/wedding-hair-veil/run-oblique.png) | 0.0 → 82.3 |

站姿边长比 P05 / P50 / P95 为 0.80 / 1.01 / 1.47。七姿势相容接缝最大距离为 0.00 mm。 [数值明细](../../tmp/w43/blender/wedding-hair-veil/metrics.json)

### Manuka 裙子

腰边轮廓稳定，主要变化出现在裙边和内层褶饰。下缘局部仍有聚折，主体外裙未达到自由软垂的验收观感。 [七姿势三视角合图](../../tmp/w43/blender/manuka-skirt/contact.png)

| 姿势 | 侧面 | 背面 | 45° | 最深夹入估计 原 → 派生 mm |
| --- | --- | --- | --- | ---: |
| 站立 | 下缘向内垂落 [图](../../tmp/w43/blender/manuka-skirt/stand-side.png) | 外裙轮廓基本保持 [图](../../tmp/w43/blender/manuka-skirt/stand-back.png) | 下层褶饰有局部聚折 [图](../../tmp/w43/blender/manuka-skirt/stand-oblique.png) | — |
| 低头 30° | 头部动作不改变裙腰 [图](../../tmp/w43/blender/manuka-skirt/head-down-side.png) | 后缘与站姿接近 [图](../../tmp/w43/blender/manuka-skirt/head-down-back.png) | 看内外层接触 [图](../../tmp/w43/blender/manuka-skirt/head-down-oblique.png) | — |
| 抬头 20° | 裙腰维持原姿势 [图](../../tmp/w43/blender/manuka-skirt/head-up-side.png) | 后方下缘稍有聚拢 [图](../../tmp/w43/blender/manuka-skirt/head-up-back.png) | 看挂饰旁的裙边 [图](../../tmp/w43/blender/manuka-skirt/head-up-oblique.png) | — |
| 左转 45° | 头向左不驱动骨盆锚 [图](../../tmp/w43/blender/manuka-skirt/turn-left-side.png) | 背侧下裙保持向下 [图](../../tmp/w43/blender/manuka-skirt/turn-left-back.png) | 观察裙边叠层 [图](../../tmp/w43/blender/manuka-skirt/turn-left-oblique.png) | — |
| 右转 45° | 头向右不驱动骨盆锚 [图](../../tmp/w43/blender/manuka-skirt/turn-right-side.png) | 看中央下缘 [图](../../tmp/w43/blender/manuka-skirt/turn-right-back.png) | 右后角仍有内褶 [图](../../tmp/w43/blender/manuka-skirt/turn-right-oblique.png) | — |
| 上身前倾 30° | 上身前倾，腰线仍由骨盆锚承担 [图](../../tmp/w43/blender/manuka-skirt/lean-side.png) | 观察裙边高度 [图](../../tmp/w43/blender/manuka-skirt/lean-back.png) | 看内裙向内收拢 [图](../../tmp/w43/blender/manuka-skirt/lean-oblique.png) | — |
| 跑步合成帧 | 跑步帧观察两侧裙边 [图](../../tmp/w43/blender/manuka-skirt/run-side.png) | 左右下缘局部聚折 [图](../../tmp/w43/blender/manuka-skirt/run-back.png) | 看外裙主体与内层褶饰的距离 [图](../../tmp/w43/blender/manuka-skirt/run-oblique.png) | — |

站姿边长比 P05 / P50 / P95 为 0.65 / 0.99 / 1.19。七姿势相容接缝最大距离为 0.00 mm。 [数值明细](../../tmp/w43/blender/manuka-skirt/metrics.json)

### Manuka 本体长发

侧视主体更靠近背曲线，头顶固定轮廓稳定。胸背相交与局部层叠仍明显。 [七姿势三视角合图](../../tmp/w43/blender/manuka-body/contact.png)

| 姿势 | 侧面 | 背面 | 45° | 最深夹入估计 原 → 派生 mm |
| --- | --- | --- | --- | ---: |
| 站立 | 发片比原件更贴近背部 [图](../../tmp/w43/blender/manuka-body/stand-side.png) | 观察背中发束层叠 [图](../../tmp/w43/blender/manuka-body/stand-back.png) | 肩背接触仍可见 [图](../../tmp/w43/blender/manuka-body/stand-oblique.png) | 0.0 → 52.4 |
| 低头 30° | 低头时发尾向臀部上方下垂 [图](../../tmp/w43/blender/manuka-body/head-down-side.png) | 看发束中央折叠 [图](../../tmp/w43/blender/manuka-body/head-down-back.png) | 观察发束对肩部的覆盖 [图](../../tmp/w43/blender/manuka-body/head-down-oblique.png) | 84.0 → 119.8 |
| 抬头 20° | 抬头时长发更贴背 [图](../../tmp/w43/blender/manuka-body/head-up-side.png) | 后发层仍有折片 [图](../../tmp/w43/blender/manuka-body/head-up-back.png) | 侧边细片接近胸肩 [图](../../tmp/w43/blender/manuka-body/head-up-oblique.png) | 35.7 → 74.9 |
| 左转 45° | 左转时可见长发和肩错开 [图](../../tmp/w43/blender/manuka-body/turn-left-side.png) | 查看背后较近的一侧 [图](../../tmp/w43/blender/manuka-body/turn-left-back.png) | 检查前侧发片 [图](../../tmp/w43/blender/manuka-body/turn-left-oblique.png) | 76.3 → 119.6 |
| 右转 45° | 右转时检查相反一侧夹入 [图](../../tmp/w43/blender/manuka-body/turn-right-side.png) | 背中发束偏移 [图](../../tmp/w43/blender/manuka-body/turn-right-back.png) | 看靠肩区域 [图](../../tmp/w43/blender/manuka-body/turn-right-oblique.png) | 79.2 → 100.5 |
| 上身前倾 30° | 前倾时后发与躯干层叠 [图](../../tmp/w43/blender/manuka-body/lean-side.png) | 比发尾与背甲轮廓 [图](../../tmp/w43/blender/manuka-body/lean-back.png) | 检查发束交错位置 [图](../../tmp/w43/blender/manuka-body/lean-oblique.png) | 119.9 → 74.2 |
| 跑步合成帧 | 跑姿发尾仍向下 [图](../../tmp/w43/blender/manuka-body/run-side.png) | 观察多束下缘 [图](../../tmp/w43/blender/manuka-body/run-back.png) | 比较背部接近情况 [图](../../tmp/w43/blender/manuka-body/run-oblique.png) | 118.0 → 89.9 |

站姿边长比 P05 / P50 / P95 为 0.78 / 1.00 / 1.17。七姿势相容接缝最大距离为 0.06 mm。 [数值明细](../../tmp/w43/blender/manuka-body/metrics.json)

## 验收结论与待决

- **自由段接管通过权重验收。** 七份原样本的有效下半段进度箱中位数均约为 1。每个改写顶点的编码权重总量在回读后与原顶点精确相等。兼容接缝的 Blender 最大距离不超过 0.06 mm。短边的局部换骨仍有高值，最高为婚纱头纱的 0.839。“无相邻顶点突变”尚未通过。 [权重明细](../../tmp/w43/weight-stats.json)
- **金狮站姿改善，整套姿态未通过目检。** 最后一轮给窄长辫身使用单条 16 节链，移除了多条链争夺同一辫尾造成的明显挤折。站姿 Lua 末端下垂约 171 mm，节间角约 0° 到 5°，发根轮廓稳定。被改写几何的最低 Z 从约 57 mm 变为 −122 mm。前倾时背向测得的最大夹入约 23 mm，头后过渡处仍有局部皱褶。固定锥可限制总转角，无法针对移动背面或地面处理接触。是否允许加入接触约束待决。 [金狮站姿侧视](../../tmp/w43/blender/gold-lion/stand-side.png) · [金狮前倾 45°](../../tmp/w43/blender/gold-lion/lean-oblique.png)
- **其余造型仍有局部不合格。** 婚纱长发、仅头纱和 Manuka 本体前倾的最大夹入估计依次约为 70、66、74 mm。婚纱头纱和静态发饰与发束错开。Manuka 裙腰稳定，内层裙边站姿边长比 P05 为 0.65，局部聚褶与外层覆盖不足仍可见。Lua 各链有限，部分链在最后一秒仍有小幅残余漂移，逐条数值见表。 [Blender 全部对照](../../tmp/w43/blender/)
- **未用于调参的三份都完成过 apply、权重统计和稳态探针。** Airi Body 和芙洛伦翠雀媚以最终代码复跑。金狮 TG 的同名源目录在上一轮成功生成后从只读库中消失。表中的 TG 是上一轮 v3 保存的产物，最后一轮只复读该产物，最终单链规则的重新 apply 缺原始输入。TG 与 FS 金狮同模型，独立几何覆盖主要由另两份提供。 [保留样本产物](../../tmp/w43/holdout/) · [回读日志](../../tmp/w43/export.log)
- **导入与回归范围。** 七个实测副本均被 `hd2mod import plan` 识别为按目录名命名的一项独立 Mod。金狮和婚纱双补的派生件复分析时，部分覆盖被判为冲突，自动候选均为零，因此当前规则会整件跳过。局部覆盖与同一部位固定边的区分仍待派活方决定。回归期间有一次被运行中的游戏拦截，退出后重跑，以构建与回归表为准。 [导入计划](../../tmp/w43/import-plans/)

Blender 共输出 126 张原件与派生件 PNG，另有 6 张七姿势合图。最小导入的单骨 bind 反算与混合位置偏差最大约 0.49 μm。生产 Lua、游戏目录和 Mod 库均按原路径只读使用。本次交付为工作树改动和离线产物，Git 历史未提交。

工作树内重复生成目录的清理操作被自动审批以 `blocked by policy` 拒绝，`tmp/w43/repeat/` 和诊断中间数据仍在工作树中。
