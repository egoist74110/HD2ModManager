# W40 · 自动补物理阶段 1 修正

对照 453 个库节点、23 个独立 VPK。库节点「可补」从 10 增至 27，「冲突跳过」从 96 降至 27。把握大部位从 1,036 个降至 112 个。

基线为 feat/ias-module 的 d424562 加 W39 未提交改动。变更限于离线自动物理分析、physics analyze 的选项骨表取证和合成测试。

## 实施

- 在同变体、同 LOD 内按类别和锚分组。自由段相邻的连通块可以跨网格合并，保留每个网格的顶点索引。先合并，再判定 LOD 对应、覆盖和冲突。内部接缝按同一部位处理。裙摆多层可以同属一个部位。
- 阈值集中在 AutoPhysicsPolicy。长发/头纱合并相邻范围是头颈长的 0.85 倍，其余是骨盆到膝尺度的 0.13 倍，纵向空隙至多为骨盆到膝尺度的 0.065 倍。头纱宽至少是头颈长的 2.2 倍，深至多为宽的 70%。宽薄片仍需人工确认。
- 长发和头纱各自保留顶点索引，按变体及 LOD 给出最小顶点间距和投影层叠标记。独立索引的表面可以相贴或穿插，直接共享顶点才构成这一对部位的冲突。表面三角形内部的真实间距可能比顶点间距更小。其他类别间同时核对相容的接缝副本，与已有链之间继续检查正权重、动态祖先及接缝。
- 只有几何结论为「认不准」的部位只提示。它与已有链的部分交叠会记录在覆盖明细，可确认或可自动补的部位发生交叠时整件跳过。原生 SM、rig 等来源自身的范围冲突仍由整件跳过保护。胸部始终排除在自动补范围之外。
- rig 记录按原始字节的 SHA-256 去重，按整个 Mod 和关联选项的节点哈希查骨归属。其他选项提供骨归属证据，各选项独立分析实际覆盖。不同 rig 的驱动范围相交、骨映射多解、父链不一致或缺少归属时仍保留冲突。
- 原生 SM 使用 Unit 头 0x20 引用，按同一归档的资源类型与 ID 定位。格式依据 SDK state_machine.py 的 RagdollItem 和 2026-11-12 回读结果。SM 骨下标先查 0x08 引用的 bones 名称表，再按哈希定位 Unit 节点，节点及后代的正权重用于覆盖分析。空 jiggle 表被记录为已读零个驱动节点。资源缺失或映射失败时继续整件跳过。

## 全库只读对照

两个 JSON 的库目录和 VPK 路径集合逐项相同。每个路径独立执行 hd2mod physics analyze <路径> --json。以下只统计顶层输入的直接 Unit，同时保留宿主选项结果供回查。

[W39 数据](../../tmp/w39/survey.json) · [W40 数据](../../tmp/w40/survey.json)

| 整体结论 | 库 W39 | 库 W40 | VPK W39 | VPK W40 |
| --- | --- | --- | --- | --- |
| 可补 | 10 | 27 | 0 | 0 |
| 还有 N 个部位可补 | 1 | 0 | 0 | 0 |
| 全部已有物理 | 1 | 11 | 3 | 3 |
| 没有可补 | 343 | 386 | 12 | 12 |
| 冲突跳过 | 96 | 27 | 8 | 8 |
| 不支持 | 2 | 2 | 0 | 0 |
| 命令失败 | 0 | 0 | 0 | 0 |
| 可自动补部位 | 116 | 48 | 0 | 0 |

| 类别 | 置信度 | 库 W39 | 库 W40 | VPK W39 | VPK W40 |
| --- | --- | --- | --- | --- | --- |
| 长发 | 把握大 | 539 | 75 | 472 | 21 |
| 长发 | 需确认 | 144 | 10 | 17 | 4 |
| 长发 | 认不准 | 4065 | 0 | 0 | 0 |
| 裙摆 | 把握大 | 14 | 10 | 11 | 6 |
| 裙摆 | 需确认 | 0 | 35 | 0 | 5 |
| 裙摆 | 认不准 | 34 | 12 | 0 | 0 |
| 披风/飘带 | 把握大 | 0 | 0 | 0 | 0 |
| 披风/飘带 | 需确认 | 0 | 0 | 0 | 0 |
| 披风/飘带 | 认不准 | 0 | 0 | 0 | 0 |
| 披风/飘带·头纱 | 把握大 | 0 | 0 | 0 | 0 |
| 披风/飘带·头纱 | 需确认 | 0 | 10 | 0 | 0 |
| 披风/飘带·头纱 | 认不准 | 0 | 2 | 0 | 0 |
| 尾巴 | 把握大 | 0 | 0 | 0 | 0 |
| 尾巴 | 需确认 | 0 | 0 | 2 | 2 |
| 尾巴 | 认不准 | 0 | 0 | 0 | 0 |
| 挂件 | 把握大 | 0 | 0 | 0 | 0 |
| 挂件 | 需确认 | 632 | 387 | 177 | 58 |
| 挂件 | 认不准 | 1966 | 46 | 0 | 0 |
| 胸部 | 把握大 | 0 | 0 | 0 | 0 |
| 胸部 | 需确认 | 0 | 0 | 4 | 4 |
| 胸部 | 认不准 | 0 | 0 | 0 | 0 |

### 单 Unit 的部位数分布

| 部位数 | 库 W39 | 库 W40 | VPK W39 | VPK W40 |
| --- | --- | --- | --- | --- |
| 0 | 997 | 980 | 14 | 14 |
| 1 | 16 | 55 | 3 | 3 |
| 2 | 19 | 24 | 0 | 0 |
| 3 | 9 | 18 | 0 | 4 |
| 4–5 | 8 | 39 | 2 | 6 |
| 6–10 | 25 | 23 | 4 | 3 |
| 11–20 | 3 | 2 | 5 | 3 |
| 21–50 | 25 | 2 | 3 | 0 |
| 51–100 | 26 | 0 | 0 | 0 |
| 101–500 | 13 | 0 | 2 | 0 |
| 501+ | 2 | 0 | 0 | 0 |
| Unit 总数 | 1143 | 1143 | 33 | 33 |
| 部位总数 | 7394 | 587 | 683 | 100 |
| 单 Unit 最大值 | 1182 | 24 | 225 | 11 |

### 冲突与读取问题

同一条 Unit 记录可计入多项原因。读取问题按问题代码计数。

| 原因 | 库 W39 | 库 W40 | VPK W39 | VPK W40 |
| --- | --- | --- | --- | --- |
| unitRead | 1 | 1 | 0 | 0 |
| ambiguousPatch | 1 | 1 | 0 | 0 |
| 不同待补部位共用顶点或接缝 | 34 | 0 | 3 | 0 |
| rig 部分匹配或多份匹配（W39） | 38 | 0 | 0 | 0 |
| 候选的已有覆盖边界不清 | 9 | 17 | 10 | 12 |
| 原生 SM 范围未知 | 45 | 5 | 0 | 0 |

## 38 条管理器 rig 记录逐 Unit 复核

38 条都能在同一 Mod 的其他 Unit 或选项找到剩余骨。其中未归属 0 条、不同 rig 驱动域交叉 0 条、映射或父链不一致 0 条。34 条解除 Unit 冲突，另 4 条仍有候选部位的覆盖边界问题。骨数依次为本 Unit 命中、其他 Unit/选项有归属、未唯一归属。骨名见 JSON 的 rigMatches。

| Mod | Unit | rig 骨数（本/其他/未归属） | 有蒙皮覆盖的 rig 链 | 复核结果 | 整体结论 |
| --- | --- | --- | --- | --- | --- |
| 2505895990 | 9ba626afa44a3aa3/6d942445033e0001 | #1 21/12/0 | 13 | 跨 Unit/选项有归属 | 冲突跳过 |
| 2505895990 | 9ba626afa44a3aa3/6d942445033e0002 | #1 12/21/0 | 10 | 跨 Unit/选项有归属 | 冲突跳过 |
| 2505895990 | 9ba626afa44a3aa3/6d942445033e0006 | #1 2/31/0 | 2 | 跨 Unit/选项有归属 | 冲突跳过 |
| 2505895990 | 9ba626afa44a3aa3/b4fc8d632d7b1d23 | #1 12/21/0 | 10 | 跨 Unit/选项有归属 | 冲突跳过 |
| 2594256797 | 9ba626afa44a3aa3/79bd6ace03c60001 | #1 19/16/0 | 13 | 跨 Unit/选项有归属 | 全部已有物理 |
| 2594256797 | 9ba626afa44a3aa3/79bd6ace03c60002 | #1 16/19/0 | 12 | 跨 Unit/选项有归属 | 全部已有物理 |
| 2594256797 | 9ba626afa44a3aa3/b96626b491953d6f | #1 16/19/0 | 12 | 跨 Unit/选项有归属 | 全部已有物理 |
| 2606520120 | 9ba626afa44a3aa3/2a4806e381ec0006 | #1 2/47/0 | 2 | 跨 Unit/选项有归属 | 冲突跳过 |
| 3621723720 | 9ba626afa44a3aa3/46ca388f0c9b0006 | #1 2/40/0 | 2 | 跨 Unit/选项有归属 | 没有可补 |
| 3730700338 | 9ba626afa44a3aa3/079d12e38aec0006 | #1 1/33/0 | 1 | 跨 Unit/选项有归属 | 冲突跳过 |
| VRC Lime(R18) | 9ba626afa44a3aa3/74386b7866d30001 | #1 28/32/0 | 21 | 跨 Unit/选项有归属 | 冲突跳过 |
| VRC Lime(R18) | 9ba626afa44a3aa3/74386b7866d30002 | #1 32/28/0 | 14 | 跨 Unit/选项有归属 | 冲突跳过 |
| VRC Lime(R18) | 9ba626afa44a3aa3/af592ac08538289b | #1 32/28/0 | 14 | 跨 Unit/选项有归属 | 冲突跳过 |
| airi初代恶堕战斗员zoey | 9ba626afa44a3aa3/06c8571d53660006 | #1 4/33/0 | 4 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod | b186eae3f2b61509/61b3454c7e18aa01 | #2 6/26/0 | 2 | 跨 Unit/选项有归属 | 没有可补 |
| mod | b186eae3f2b61509/b69bc1bf1c0bd5c5 | #2 10/22/0 | 3 | 跨 Unit/选项有归属 | 没有可补 |
| mod | b186eae3f2b61509/bd6394328a162b66 | #2 6/26/0 | 2 | 跨 Unit/选项有归属 | 没有可补 |
| mod | b186eae3f2b61509/f93d508ad9fa980d | #2 10/22/0 | 3 | 跨 Unit/选项有归属 | 没有可补 |
| mod-options-body-3ec9fbdf580b956d2689837c-f613fcc707ee5f240493dc8a | b186eae3f2b61509/7ea0088b1192f975 | #1 46/46/0 | 10 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-3ec9fbdf580b956d2689837c-f613fcc707ee5f240493dc8a | b186eae3f2b61509/b01f561a105a6182 | #1 46/46/0 | 10 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-6d3f7c3667e9c27f6e4502b7-4788c78d2a097d3620e4deaa | b186eae3f2b61509/7ea0088b1192f975 | #1 6/6/0 | 2 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-6d3f7c3667e9c27f6e4502b7-4788c78d2a097d3620e4deaa | b186eae3f2b61509/b01f561a105a6182 | #1 6/6/0 | 2 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-90259d2f0390505df11f8734-0b7cd518481846110be42539 | b186eae3f2b61509/61b3454c7e18aa01 | #1 40/40/0 | 16 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-90259d2f0390505df11f8734-0b7cd518481846110be42539 | b186eae3f2b61509/bd6394328a162b66 | #1 40/40/0 | 16 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-90259d2f0390505df11f8734-142243ddb8d455f4b20521cf | b186eae3f2b61509/61b3454c7e18aa01 | #1 30/30/0 | 11 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-90259d2f0390505df11f8734-142243ddb8d455f4b20521cf | b186eae3f2b61509/bd6394328a162b66 | #1 30/30/0 | 11 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-757e2531c387cf178a5f0d84 | b186eae3f2b61509/61b3454c7e18aa01 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-757e2531c387cf178a5f0d84 | b186eae3f2b61509/bd6394328a162b66 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-c20b4dfac2f6195d2315de6d | b186eae3f2b61509/61b3454c7e18aa01 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-c20b4dfac2f6195d2315de6d | b186eae3f2b61509/bd6394328a162b66 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-c5f08796ef8f6858c2b32fc1 | b186eae3f2b61509/61b3454c7e18aa01 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-c5f08796ef8f6858c2b32fc1 | b186eae3f2b61509/bd6394328a162b66 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-f1c4abd251a3ca465f640f41 | b186eae3f2b61509/61b3454c7e18aa01 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-9a42722c7bcf5f2f2dfebcf8-f1c4abd251a3ca465f640f41 | b186eae3f2b61509/bd6394328a162b66 | #1 10/10/0 | 3 | 跨 Unit/选项有归属 | 全部已有物理 |
| mod-options-body-f2f65529ede5ef01f285dade-4e8e23e0735fb4f02c1313dd | b186eae3f2b61509/b69bc1bf1c0bd5c5 | #1 5/5/0 | 1 | 跨 Unit/选项有归属 | 冲突跳过 |
| mod-options-body-f2f65529ede5ef01f285dade-4e8e23e0735fb4f02c1313dd | b186eae3f2b61509/f93d508ad9fa980d | #1 5/5/0 | 1 | 跨 Unit/选项有归属 | 冲突跳过 |
| 【少女前线2：追放】奇塔（qita） 罗谢 (1) | 9ba626afa44a3aa3/18ff552b00260002 | #1 49/7/0 | 24 | 跨 Unit/选项有归属 | 冲突跳过 |
| 【少女前线2：追放】奇塔（qita） 罗谢 (1) | 9ba626afa44a3aa3/18ff552b00260006 | #1 10/46/0 | 4 | 跨 Unit/选项有归属 | 冲突跳过 |

## 45 条原生 SM 记录逐 Unit 回读

W39 的 45 是 Unit 记录数，分布在 41 个库节点。W40 解析 40 条，其中 33 条 jiggle 表为空、7 条读到驱动节点，5 条仍未知。带「抖动」的婚纱和胧嫣样本未命中这组 W39 原生 SM 冲突。

| Mod | Unit | SM 回读 | 驱动节点和范围 | 已覆盖候选类别 | 整体结论 |
| --- | --- | --- | --- | --- | --- |
| AMRMOD4_AR938648 | 9ba626afa44a3aa3/89c5493e08ca4207 | 原生 SM 89c5493e08ca4207 已解析，驱动节点 1 个。 | barrel_jiggle（枪管节点，最细有覆盖 LOD 0 个顶点） | — | 没有可补 |
| CoDMWII2023 FJX Imperium R 36 Eruptor 9738 2 2026-10-23T05-18Z CPFisYJOa_AR296645-R-36-Long boi | 9ba626afa44a3aa3/8dc91f277c6096ee | 原生 SM 80f1a156d9fa1e36 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| CoDMWII2023 FJX Imperium R 36 Eruptor 9738 2 2026-10-23T05-18Z CPFisYJOa_AR296645-R-36-Shorty | 9ba626afa44a3aa3/8dc91f277c6096ee | 原生 SM 80f1a156d9fa1e36 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| EFT ORSIS T 5000M RS 422 Railgun 16820 1 2026-10-01T15-53Z hpXU1scw7_AR658980-EFT ORSIS T-5000M-EFT ORSIS T-5000M | 9ba626afa44a3aa3/2e9d0bdc48b09e60 | 原生 SM 2e9d0bdc48b09e60 已解析，驱动节点 0 个。 | — | — | 冲突跳过 |
| EFT ORSIS T 5000M RS 422 Railgun 16820 1 2026-10-01T15-53Z hpXU1scw7_AR658980-EFT ORSIS T-5000M-EFT ORSIS T-5000M | 9ba626afa44a3aa3/503c0e01fbafa86a | 原生 SM 503c0e01fbafa86a 的模拟范围未解析：输入 Patch 集缺少所引用的 SM 资源。 | — | — | 冲突跳过 |
| Glowing Supply Icons v4.2 but it glows again 9120 4.2 2026-09-01T02-37Z IzUPRha2W_AR724359-Supply Pod | 9ba626afa44a3aa3/5052ec6a928ccf1a | 原生 SM 5052ec6a928ccf1a 的模拟范围未解析：输入 Patch 集缺少所引用的 SM 资源。 | — | — | 冲突跳过 |
| Glowing Supply Icons v4.2 but it glows again 9120 4.2 2026-09-01T02-37Z IzUPRha2W_AR724359-Support Weapon Pod | 9ba626afa44a3aa3/b52beaae4f85c391 | 原生 SM b52beaae4f85c391 的模拟范围未解析：输入 Patch 集缺少所引用的 SM 资源。 | — | — | 冲突跳过 |
| SAM_AR504427 | 9ba626afa44a3aa3/e0dc1d1dec92d23b | 原生 SM e0dc1d1dec92d23b 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| SEAF大炮_AR163049 | 9ba626afa44a3aa3/9a61cd939a7e0256 | 原生 SM 9a61cd939a7e0256 的模拟范围未解析：输入 Patch 集缺少所引用的 SM 资源。 | — | — | 冲突跳过 |
| Tesla and Illuminate tower range indicator_AR926590-tesla | 9ba626afa44a3aa3/74599e56f72f9d7e | 原生 SM 74599e56f72f9d7e 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【4.28】扑克牌替换C4背包_AR708909 | 9ba626afa44a3aa3/51f50d6321f52f3d | 原生 SM 51f50d6321f52f3d 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【4.28】扑克牌补给背包_AR583721 | 9ba626afa44a3aa3/4ef9a47109239a58 | 原生 SM 4ef9a47109239a58 已解析，驱动节点 1 个。 | boss_jiggle（背包装备节点，最细有覆盖 LOD 32568 个顶点） | — | 全部已有物理 |
| 【泛光】命运2严苛光芒-铬合金未来换SMG-34 司炉者_51fix_AR427380 | 9ba626afa44a3aa3/72fe4b13f726c344 | 原生 SM 72fe4b13f726c344 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】命运2严苛光芒-铬合金未来换SMG-34 司炉者_51fix_AR427380 | 9ba626afa44a3aa3/8a307bd1811a5fe9 | 原生 SM 8a307bd1811a5fe9 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】命运2亡者传说-再次死亡换SG-97 扫荡者_430fix_AR432920 | 9ba626afa44a3aa3/dcd1c835407ef7ba | 原生 SM dcd1c835407ef7ba 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】命运2反常行动换P-33制导手枪_AR899213 | 9ba626afa44a3aa3/14d5d4506056c7a4 | 原生 SM 14d5d4506056c7a4 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】命运2深埋血脉原皮换GP-20最后通牒_430fix_AR610953 | 9ba626afa44a3aa3/9eb160830321bfd6 | 原生 SM 9eb160830321bfd6 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】命运2缩影-布瑞还原换LAS-98激光大炮_430fix_AR443281 | 9ba626afa44a3aa3/d54b9505c0f72873 | 原生 SM d54b9505c0f72873 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】命运2裂波者-伪科学换LAS-5长柄镰_AR437079 | 9ba626afa44a3aa3/27ee1ed8f6fb6356 | 原生 SM 27ee1ed8f6fb6356 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】命运2过往罪孽换无后座-背包_429fix_AR874665 | 9ba626afa44a3aa3/96dfc6542aa22980 | 原生 SM 96dfc6542aa22980 已解析，驱动节点 1 个。 | boss_jiggle（背包装备节点，最细有覆盖 LOD 10408 个顶点） | — | 全部已有物理 |
| 【泛光】命运2过往罪孽换无后座-背包_429fix_AR874665 | 9ba626afa44a3aa3/9f80d67a12a7e40f | 原生 SM 9f80d67a12a7e40f 已解析，驱动节点 0 个。 | — | — | 全部已有物理 |
| 【泛光】命运2龙腾换SG-451野炊_430fix_AR396924 | 9ba626afa44a3aa3/d323de60855898ac | 原生 SM 41eac4a03987faa0 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】尘白-净空启迪换AR-2野狼_51fix_AR190345 | 9ba626afa44a3aa3/84354339522c932d | 原生 SM 84354339522c932d 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】尘白-肴新•太阳风暴换R-36爆裂铳_430fix_AR224096 | 9ba626afa44a3aa3/8dc91f277c6096ee | 原生 SM 80f1a156d9fa1e36 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【泛光】战双四把剑换补给背包_429fix_AR730744 | 9ba626afa44a3aa3/4ef9a47109239a58 | 原生 SM 4ef9a47109239a58 已解析，驱动节点 1 个。 | boss_jiggle（背包装备节点，最细有覆盖 LOD 16697 个顶点） | — | 全部已有物理 |
| 【泛光】逆战未来死神猎手-幽航猎影换LAS-13三叉戟_429fix_AR199334 | 9ba626afa44a3aa3/3c86e871923f3970 | 原生 SM 3c86e871923f3970 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【流光】命运2时间子句换FLAM-80焚燃者喷火器_429fix_AR762873 | 9ba626afa44a3aa3/78a8185f63a70795 | 原生 SM 78a8185f63a70795 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【流光】命运2瞬变风暴换MGX-42子弹风暴_AR591315 | 9ba626afa44a3aa3/b16c9d490aa59b77 | 原生 SM b16c9d490aa59b77 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【流光】命运2金耀禁能者换SMG-203英勇无畏_AR445408 | 9ba626afa44a3aa3/186ea95de7306b1a | 原生 SM 9571ca51f0daf35b 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 【流光】命运2领航员-仪式军械库换ARC-12雷霆_AR245754 | 9ba626afa44a3aa3/076dd5d4f4360204 | 原生 SM 076dd5d4f4360204 已解析，驱动节点 2 个。 | jiggle_r（右侧装备节点，最细有覆盖 LOD 0 个顶点）、jiggle_l（左侧装备节点，最细有覆盖 LOD 0 个顶点） | — | 没有可补 |
| 【流光】逆战未来-死神猎手换反器材_429fix_AR732835 | 9ba626afa44a3aa3/89c5493e08ca4207 | 原生 SM 89c5493e08ca4207 已解析，驱动节点 1 个。 | barrel_jiggle（枪管节点，最细有覆盖 LOD 0 个顶点） | — | 没有可补 |
| 大双足_AR782872 | 9ba626afa44a3aa3/ef570293245a17c2 | 原生 SM ef570293245a17c2 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 守岸人 替换 女舰长 | 9ba626afa44a3aa3/d87d04aacbc0269c | 原生 SM d87d04aacbc0269c 已解析，驱动节点 0 个。 | — | — | 可补 |
| 构筑_AR950685 | 9ba626afa44a3aa3/a2a86454f67fbc47 | 原生 SM a2a86454f67fbc47 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 构筑_AR950685 | 9ba626afa44a3aa3/a57ae2a703c02899 | 原生 SM a57ae2a703c02899 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 炮舰设施高亮_AR722728 | 9ba626afa44a3aa3/a8ae6952b375ef6c | 原生 SM a8ae6952b375ef6c 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 热熔地雷高亮_AR686777-三个只能选一个开 | 9ba626afa44a3aa3/ee4c107b941ab7f4 | 原生 SM ee4c107b941ab7f4 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 热熔地雷高亮_AR686777-只有标志 | 9ba626afa44a3aa3/ee4c107b941ab7f4 | 原生 SM ee4c107b941ab7f4 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 热熔地雷高亮_AR686777-热熔本体加更大的标志 | 9ba626afa44a3aa3/ee4c107b941ab7f4 | 原生 SM ee4c107b941ab7f4 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 热熔地雷高亮_AR686777-热熔本体加标志 | 9ba626afa44a3aa3/ee4c107b941ab7f4 | 原生 SM ee4c107b941ab7f4 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 猎杀器_AR770294 | 9ba626afa44a3aa3/965eae5a51acdd4a | 原生 SM 965eae5a51acdd4a 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 精简油泵_AR658846 | 9ba626afa44a3aa3/813d73b22b65eb2d | 原生 SM 813d73b22b65eb2d 的模拟范围未解析：输入 Patch 集缺少所引用的 SM 资源。 | — | — | 冲突跳过 |
| 索普气罐换B-100便携式地狱火背包_429fix_AR120719 | 9ba626afa44a3aa3/9ace8638421abc8e | 原生 SM 9ace8638421abc8e 已解析，驱动节点 1 个。 | boss_jiggle（背包装备节点，最细有覆盖 LOD 5376 个顶点） | — | 全部已有物理 |
| 超级地球终端_AR411787 | 9ba626afa44a3aa3/3468f975cf61a436 | 原生 SM 3468f975cf61a436 已解析，驱动节点 0 个。 | — | — | 没有可补 |
| 雷达_AR824741 | 9ba626afa44a3aa3/62d2c45a8b9703cc | 原生 SM 62d2c45a8b9703cc 已解析，驱动节点 0 个。 | — | — | 没有可补 |

## 验收样本

### (抖动-裸足_高跟鞋)少前2可露凯婚纱换O-3甲_AR186220

整体「可补」。有 1 个把握大的未覆盖部位可补。 自动可补 1 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/63/0/4/47915 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/63/0/4/4814 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/63/0/4/4970 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/LongHair/63/0/4/5183 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Veil/63/0/4/1926 | 披风/飘带·头纱 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |

- 9ba626afa44a3aa3/8a026ed4c1830deb 长发与头纱的最小顶点间距，按 LOD 依次为 0 · 0 模型单位（骨架尺度 0.000%，层叠）、1 · 0 模型单位（骨架尺度 0.000%，层叠）、2 · 0 模型单位（骨架尺度 0.000%，层叠）、3 · 0 模型单位（骨架尺度 0.000%，层叠）。
- 无候选的身体 Unit 为 9ba626afa44a3aa3/15b1f3836eb316a7、9ba626afa44a3aa3/bc5c227362ad43dc。

### (抖动-裸足_高跟鞋)少前2可露凯婚纱换B-08-CE-74-FS-38_429fix_AR679132

整体「可补」。有 3 个把握大的未覆盖部位可补。 自动可补 3 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| 9ba626afa44a3aa3/3955c182f378fc1a | default/Accessory/63/0/4/47915 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/3955c182f378fc1a | default/Accessory/63/0/4/4814 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/3955c182f378fc1a | default/Accessory/63/0/4/4970 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/3955c182f378fc1a | default/LongHair/63/0/4/5183 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/3955c182f378fc1a | default/Veil/63/0/4/1926 | 披风/飘带·头纱 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8267eeb000494f71 | default/Accessory/63/0/4/47915 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8267eeb000494f71 | default/Accessory/63/0/4/4814 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8267eeb000494f71 | default/Accessory/63/0/4/4970 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8267eeb000494f71 | default/LongHair/63/0/4/5183 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/8267eeb000494f71 | default/Veil/63/0/4/1926 | 披风/飘带·头纱 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/b0ab67861753638a | default/Accessory/63/0/4/2888 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/b0ab67861753638a | default/Accessory/63/0/4/3044 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/b0ab67861753638a | default/Accessory/63/0/4/45989 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/b0ab67861753638a | default/LongHair/63/0/4/3257 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/b0ab67861753638a | default/Veil/63/0/4/0 | 披风/飘带·头纱 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |

- 9ba626afa44a3aa3/3955c182f378fc1a 长发与头纱的最小顶点间距，按 LOD 依次为 0 · 0 模型单位（骨架尺度 0.000%，层叠）、1 · 0 模型单位（骨架尺度 0.000%，层叠）、2 · 0 模型单位（骨架尺度 0.000%，层叠）、3 · 0 模型单位（骨架尺度 0.000%，层叠）。
- 9ba626afa44a3aa3/8267eeb000494f71 长发与头纱的最小顶点间距，按 LOD 依次为 0 · 0 模型单位（骨架尺度 0.000%，层叠）、1 · 0 模型单位（骨架尺度 0.000%，层叠）、2 · 0 模型单位（骨架尺度 0.000%，层叠）、3 · 0 模型单位（骨架尺度 0.000%，层叠）。
- 9ba626afa44a3aa3/b0ab67861753638a 长发与头纱的最小顶点间距，按 LOD 依次为 0 · 0 模型单位（骨架尺度 0.000%，层叠）、1 · 0 模型单位（骨架尺度 0.000%，层叠）、2 · 0 模型单位（骨架尺度 0.000%，层叠）、3 · 0 模型单位（骨架尺度 0.000%，层叠）。
- 无候选的身体 Unit 为 9ba626afa44a3aa3/6814376571f9a642、9ba626afa44a3aa3/834547bc83a76133。

### 少前2可露凯婚纱（独立）-20261114-151734

整体「可补」。有 1 个把握大的未覆盖部位可补。 自动可补 1 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| 9ba626afa44a3aa3/1dec2d6e99cc0001 | default/Accessory/63/0/4/47915 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/1dec2d6e99cc0001 | default/Accessory/63/0/4/4814 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/1dec2d6e99cc0001 | default/Accessory/63/0/4/4970 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/1dec2d6e99cc0001 | default/LongHair/63/0/4/5183 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/1dec2d6e99cc0001 | default/Veil/63/0/4/1926 | 披风/飘带·头纱 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/1dec2d6e99cc0003 | default/Skirt/16/0/3/16168 | 裙摆 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/1dec2d6e99cc0004 | default/Skirt/16/0/3/16168 | 裙摆 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/3c0ddea923ac3837 | default/Skirt/16/0/3/16168 | 裙摆 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/9c129175affa406c | default/Skirt/16/0/3/16168 | 裙摆 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |

- 9ba626afa44a3aa3/1dec2d6e99cc0001 长发与头纱的最小顶点间距，按 LOD 依次为 0 · 0 模型单位（骨架尺度 0.000%，层叠）、1 · 0 模型单位（骨架尺度 0.000%，层叠）、2 · 0 模型单位（骨架尺度 0.000%，层叠）、3 · 0 模型单位（骨架尺度 0.000%，层叠）。

### VRC Manuka 【TwinkleSpica】替换RS-89-裙子

整体「可补」。有 1 个把握大的未覆盖部位可补。 自动可补 1 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| 9ba626afa44a3aa3/70e7fbb31e1d0b37 | default/Accessory/6/0/4/1691 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/70e7fbb31e1d0b37 | default/Accessory/6/0/4/4537 | 挂件 | 认不准 | 未覆盖 | 无法在所有视觉 LOD 间建立唯一部位对应。 |
| 9ba626afa44a3aa3/70e7fbb31e1d0b37 | default/Accessory/6/0/4/7383 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/70e7fbb31e1d0b37 | default/Skirt/6/0/4/23932 | 裙摆 | 把握大 | 未覆盖 | 腰线下的骨盆带权布片横跨双腿，裙缘远离腿骨轴的顶点占 100 %。 |


### VRC Manuka 【TwinkleSpica】替换RS-89-本体

整体「可补」。有 1 个把握大的未覆盖部位可补。 自动可补 1 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| 9ba626afa44a3aa3/518852b536a151ef | default/Accessory/10/0/4/5966 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/Accessory/10/0/4/6524 | 挂件 | 认不准 | 未覆盖 | 无法在所有视觉 LOD 间建立唯一部位对应。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/Accessory/10/0/4/9050 | 挂件 | 认不准 | 未覆盖 | 无法在所有视觉 LOD 间建立唯一部位对应。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/Accessory/10/0/4/9720 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/Accessory/10/2/2/3916 | 挂件 | 认不准 | 未覆盖 | 无法在所有视觉 LOD 间建立唯一部位对应。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/Accessory/10/2/2/3959 | 挂件 | 认不准 | 未覆盖 | 无法在所有视觉 LOD 间建立唯一部位对应。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/Accessory/10/2/2/941 | 挂件 | 认不准 | 未覆盖 | 无法在所有视觉 LOD 间建立唯一部位对应。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/LongHair/10/0/4/11537 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/518852b536a151ef | default/Veil/10/0/4/10862 | 披风/飘带·头纱 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/b8de946711888c99 | default/Skirt/29/0/5/141 | 裙摆 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/c9b5a226bc66acb0 | default/Skirt/29/0/5/141 | 裙摆 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |

- 9ba626afa44a3aa3/518852b536a151ef 长发与头纱的最小顶点间距，按 LOD 依次为 0 · 0.000615818 模型单位（骨架尺度 0.135%，层叠）、1 · 0.00132067 模型单位（骨架尺度 0.289%，层叠）、2 · 0 模型单位（骨架尺度 0.000%，层叠）、3 · 0 模型单位（骨架尺度 0.000%，层叠）。
- 无候选的身体 Unit 为 9ba626afa44a3aa3/b821893b2bb4b89b、9ba626afa44a3aa3/e596a8b12ea4b01e。

### 金狮换FS-37SC_AR508263-本体

整体「可补」。有 2 个把握大的未覆盖部位可补。 自动可补 2 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| 9ba626afa44a3aa3/1438b7c93b07407d | default/Accessory/71/0/4/47208 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/1438b7c93b07407d | default/Accessory/71/0/4/47330 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/1438b7c93b07407d | default/LongHair/71/0/4/33066 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/488d2cb9f60413f2 | default/Accessory/71/0/4/47282 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/488d2cb9f60413f2 | default/Accessory/71/0/4/47404 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/488d2cb9f60413f2 | default/LongHair/71/0/4/33066 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |

- 无候选的身体 Unit 为 9ba626afa44a3aa3/0bf9edc2f5ae9399、9ba626afa44a3aa3/2159d45015bcef28、9ba626afa44a3aa3/24e4aae2b1c554ab、9ba626afa44a3aa3/4212fd82c0201a13、9ba626afa44a3aa3/567ae0c12a867b69、9ba626afa44a3aa3/8cb9f630e5f4ab48、9ba626afa44a3aa3/c4859372c8f1e415、9ba626afa44a3aa3/cbbe932b3ed5ab52、9ba626afa44a3aa3/d8e994e9cda395c6、9ba626afa44a3aa3/e2c71b22667de4f3、9ba626afa44a3aa3/eda02676a442f609、9ba626afa44a3aa3/f51f7a17968867a4。

### (抖动)尘白-胧嫣原皮换O-3甲_AR479939

整体「可补」。有 1 个把握大的未覆盖部位可补。 自动可补 1 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| 9ba626afa44a3aa3/34a40a5ae7a392ba | default/Accessory/16/0/3/394 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/34a40a5ae7a392ba | default/Accessory/16/0/3/450 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/32/0/3/16127 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/32/0/3/20809 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/32/0/3/21025 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/32/0/3/23259 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/32/0/3/23853 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/81/0/3/15484 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/81/0/3/19187 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/81/0/3/27813 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/Accessory/81/0/3/5848 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/8a026ed4c1830deb | default/LongHair/81/0/3/4665 | 长发 | 把握大 | 未覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| 9ba626afa44a3aa3/f479e48687a13b31 | default/Accessory/16/0/3/394 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| 9ba626afa44a3aa3/f479e48687a13b31 | default/Accessory/16/0/3/450 | 挂件 | 需确认 | 未覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |

- 无候选的身体 Unit 为 9ba626afa44a3aa3/15b1f3836eb316a7、9ba626afa44a3aa3/21bece05f48a2bf0、9ba626afa44a3aa3/49502fb48797411e、9ba626afa44a3aa3/629a9ed4422eab27、9ba626afa44a3aa3/63f4ef572404c7d2、9ba626afa44a3aa3/bc5c227362ad43dc、9ba626afa44a3aa3/c317592295bb9375、9ba626afa44a3aa3/c76d11f7ff9443d5。

### 3537420906.vpk

整体「冲突跳过」。已有覆盖或链的独立性无法确认，整个 Mod 跳过。 自动可补 0 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| models/survivors/survivor_teenangst.mdl | 0:0/LongHair/68/0/0:0/21471 | 长发 | 把握大 | 未知 | 已有链影响 432/810 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst.mdl | 0:0/LongHair/68/0/0:0/26919 | 长发 | 把握大 | 未知 | 已有链影响 425/810 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst.mdl | 0:0/LongHair/68/0/0:0/7 | 长发 | 把握大 | 已覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| models/survivors/survivor_teenangst.mdl | 1:0/Chest/14/0/1:0/21988 | 胸部 | 需确认 | 未知 | 已有链影响 131/161 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst_light.mdl | 0:0/LongHair/68/0/0:0/0 | 长发 | 把握大 | 已覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |
| models/survivors/survivor_teenangst_light.mdl | 0:0/LongHair/68/0/0:0/21521 | 长发 | 把握大 | 未知 | 已有链影响 432/810 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst_light.mdl | 0:0/LongHair/68/0/0:0/26969 | 长发 | 把握大 | 未知 | 已有链影响 425/810 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst_light.mdl | 1:0/Chest/14/0/1:0/21988 | 胸部 | 需确认 | 未知 | 已有链影响 131/161 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |

- models/survivors/survivor_teenangst.mdl 有 Source jigglebone 已覆盖 41 条。
- models/survivors/survivor_teenangst.mdl 有候选部位的物理覆盖边界无法确认。
- models/survivors/survivor_teenangst_light.mdl 有 Source jigglebone 已覆盖 41 条。
- models/survivors/survivor_teenangst_light.mdl 有候选部位的物理覆盖边界无法确认。

### 3730700338.vpk

整体「冲突跳过」。已有覆盖或链的独立性无法确认，整个 Mod 跳过。 自动可补 0 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| models/survivors/survivor_teenangst.mdl | 1:0/Accessory/14/0/1:0/13565 | 挂件 | 需确认 | 未知 | 已有链影响 2/20 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst.mdl | 1:0/Accessory/68/0/1:0/33791 | 挂件 | 需确认 | 未知 | 已有链影响 100/130 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst.mdl | 1:0/Skirt/0/0/1:0/3323 | 裙摆 | 需确认 | 未知 | 已有链影响 609/2957 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst_light.mdl | 1:0/Accessory/14/0/1:0/13863 | 挂件 | 需确认 | 未知 | 已有链影响 2/20 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst_light.mdl | 1:0/Accessory/68/0/1:0/33792 | 挂件 | 需确认 | 未知 | 已有链影响 100/130 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_teenangst_light.mdl | 1:0/Skirt/0/0/1:0/3621 | 裙摆 | 需确认 | 未知 | 已有链影响 609/2957 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |

- models/survivors/survivor_teenangst.mdl 有 Source jigglebone 已覆盖 29 条。
- models/survivors/survivor_teenangst.mdl 有候选部位的物理覆盖边界无法确认。
- models/survivors/survivor_teenangst_light.mdl 有 Source jigglebone 已覆盖 29 条。
- models/survivors/survivor_teenangst_light.mdl 有候选部位的物理覆盖边界无法确认。

### 2606520120.vpk

整体「冲突跳过」。已有覆盖或链的独立性无法确认，整个 Mod 跳过。 自动可补 0 个。

| Unit | 部位键 | 类别 | 置信度 | 覆盖 | 依据或限制 |
| --- | --- | --- | --- | --- | --- |
| models/survivors/survivor_manager.mdl | 0:0/Accessory/13/0/0:0/19024 | 挂件 | 需确认 | 未知 | 已有链影响 42/108 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_manager.mdl | 0:0/Accessory/13/0/0:0/23663 | 挂件 | 需确认 | 未知 | 已有链影响 56/87 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。 |
| models/survivors/survivor_manager.mdl | 0:0/LongHair/13/0/0:0/25319 | 长发 | 需确认 | 已覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| models/survivors/survivor_manager.mdl | 0:0/LongHair/13/0/0:0/25673 | 长发 | 需确认 | 已覆盖 | 静态形状无法确定柔性或固定方式，需人工确认。 |
| models/survivors/survivor_manager.mdl | 1:0/LongHair/13/0/1:0/16292 | 长发 | 把握大 | 已覆盖 | 头部带权的窄根连接向下离开头颈包络的细长自由段。 |

- models/survivors/survivor_manager.mdl 有 Source jigglebone 已覆盖 22 条。
- models/survivors/survivor_manager.mdl 有候选部位的物理覆盖边界无法确认。

### 三份婚纱的身体几何

- AR186220 与 AR679132 的有效身体输入未发现独立版同款下摆。腰线相连且横跨双腿的组件约下垂 0.28 倍骨盆到膝距离、深度约 0.26 倍，远离大腿骨轴的裙缘顶点为 0%。较长的其他网格位于单腿或足部，缺少腰线相连的双侧自由段。
- 独立版的腰线下连通区有两个网格规模，最细 LOD 约 5,226／6,196 个顶点。下垂为 2.16／2.19 倍骨盆到膝，宽约 0.84 倍，深约 0.47／0.50 倍。裙缘有效盆骨权重为 0%、有效腿权为 100%。W39 的最长 1.23 倍和裙缘带权门槛均会漏掉这块网格。W40 单独检查长下摆的双侧跨度和膝到踝的完整腿轴，远离腿轴约 90%／91%，保留需确认的绑权判断。
- 三份头部网格的宽片均为 9,062 顶点，约宽 5.70 倍、深 2.91 倍头颈长。长发与头纱测得零间距时，独立的顶点下标可处在同一位置。两者仍保留各自的部位与层叠记录。

## 验证

- Debug solution 首次命令退出 1，原文「生成失败。」「0 个警告」「0 个错误」。核对进程命令行后清理了该次生成残留的 140 个 MSBuild 节点。后续依照 solution 清单逐项目生成，最终 15 项均退出 0，原文「已成功生成。」「0 个警告」「0 个错误」。普查与生成均按最终二进制串行完成准备，避免过渡版本的文件锁。
- 所有 dotnet 命令携带 -nodeReuse:false -m:8 -p:NuGetAudit=false。按项目执行生成和全量测试，同时关闭项目并发和编译器共享。测试 TEMP、应用数据和 .NET CLI 临时目录均指向工作树内沙盒。

| 测试程序集 | 测试输出原文 |
| --- | --- |
| Decryptor.Tests | 已通过! - 失败:     0，通过:     5，已跳过:     0，总计:     5，持续时间: 166 ms - Decryptor.Tests.dll (net8.0) |
| HD2ModAdaptation.Tests | 已通过! - 失败:     0，通过:   212，已跳过:     0，总计:   212，持续时间: 317 ms - HD2ModAdaptation.Tests.dll (net8.0) |
| HD2ModCli.Tests | 已通过! - 失败:     0，通过:   213，已跳过:     0，总计:   213，持续时间: 29 s - HD2ModCli.Tests.dll (net10.0) |
| HD2ModCore.Tests | 已通过! - 失败:     0，通过:  1869，已跳过:     0，总计:  1869，持续时间: 59 s - HD2ModCore.Tests.dll (net10.0) |
| HD2SourceMigration.Tests | 失败!  - 失败:     1，通过:   612，已跳过:     1，总计:   614，持续时间: 10 s - HD2SourceMigration.Tests.dll (net8.0) |
| HD2SourceModel.Tests | 已通过! - 失败:     0，通过:    72，已跳过:     0，总计:    72，持续时间: 189 ms - HD2SourceModel.Tests.dll (net8.0) |

- 全量用例合计失败 1，通过 2983，已跳过 1，总计 2985。唯一已知失败为 Hd2MaterialTemplateTests.EmbeddedTemplatesAreUsedWhenNoSdkDirectoryExists。TEMP 在库内时测试沿父目录发现 SDK，预期 embedded，实际读取库内 SDK 材质。本批保留该测试。
- 新增测试覆盖发束与内缝合并、头纱分离与层叠、腿权长裙、多 Unit rig、独立 rig 与相交 rig、原生 SM 回读和独立长发、以及认不准部位的提示。两次实际 CLI 字节对照的 SHA-256 如下。
  - 20261114-151734 c73fe59dd467bfb142144e3459f5b791d224533b9fb1e73a98c35e1969c3c3e7
  - TwinkleSpica】替换RS-89-裙子 6db378f8774dff652c807a89da9e9b23d0e956eeb7e92c8b11c2658d028cb797
  - AMRMOD4_AR938648 187f666122a3164e0019856157df4dc438c96abc5d996c3692ab53258aa1e8ae
- 公共 Lua harness 原命令检测到 PATH 没有 Lua 5.1，随后用本机已有的 Lupa 2.8／LuaJIT 2.1 运行同一脚本，原文「合计 PASS=486 FAIL=0；红=0」。两项缺外部夹具按既有规则跳过。新增工具安装数为 0。
- Git 工作区保留 W39 基线和本批改动。只读普查未启动游戏、管理器或 IAS 客户端。真实游戏库和 Mod 库只读。

## 待决

- 若要覆盖仅在原档中存在的 SM，需明确如何提供只读原档来源，以及如何核对有效资源归档。
- TwinkleSpica 的宽薄头附件材质、腿权长裙的绑权重分配和头纱真实面间距需要后续证据。三份婚纱的头纱与长发存在层叠，是否在下一阶段一起补以及如何设置碰撞参数待定。
- 指定 VPK 同一部位仍有作者 jigglebone 部分覆盖。后续如要放行，需先确认能否分离作者链上的静态附属片。

## 全部「把握大」部位

共 112 个，包含已覆盖、未知和整体冲突时的高置信部位。

| 输入 | Mod/VPK | 类别 | 部位 ID | 覆盖 | 整体结论 |
| --- | --- | --- | --- | --- | --- |
| 库 | (抖动)尘白-胧嫣原皮换O-3甲_AR479939 | 长发 | 9ba626afa44a3aa3/8a026ed4c1830deb/default/LongHair/81/0/3/4665 | 未覆盖 | 可补 |
| 库 | (抖动)尘白-胧嫣原皮换O-3甲_AR479939（替换-CM-17）_AR173432 | 长发 | 9ba626afa44a3aa3/7448d6435b76f984/default/LongHair/81/0/3/4665 | 未覆盖 | 可补 |
| 库 | (抖动)尘白-胧嫣原皮换O-3甲_AR479939（替换-CM-17）_AR173432 | 长发 | 9ba626afa44a3aa3/92e1b00fa5ee5ded/default/LongHair/81/0/3/4665 | 未覆盖 | 可补 |
| 库 | (抖动)尘白-胧嫣原皮换O-3甲_AR479939（替换-CM-17）_AR173432 | 长发 | 9ba626afa44a3aa3/ffc28ef4b7c57c38/default/LongHair/81/0/3/4665 | 未覆盖 | 可补 |
| 库 | (抖动)尘白-胧嫣原皮换O-3甲_AR479939（替换-CM-17）_AR173432 | 长发 | 9ba626afa44a3aa3/ffd714c25cd3f1a7/default/LongHair/81/0/3/4665 | 未覆盖 | 可补 |
| 库 | (抖动-裸足_高跟鞋)少前2可露凯婚纱换B-08-CE-74-FS-38_429fix_AR679132 | 长发 | 9ba626afa44a3aa3/3955c182f378fc1a/default/LongHair/63/0/4/5183 | 未覆盖 | 可补 |
| 库 | (抖动-裸足_高跟鞋)少前2可露凯婚纱换B-08-CE-74-FS-38_429fix_AR679132 | 长发 | 9ba626afa44a3aa3/8267eeb000494f71/default/LongHair/63/0/4/5183 | 未覆盖 | 可补 |
| 库 | (抖动-裸足_高跟鞋)少前2可露凯婚纱换B-08-CE-74-FS-38_429fix_AR679132 | 长发 | 9ba626afa44a3aa3/b0ab67861753638a/default/LongHair/63/0/4/3257 | 未覆盖 | 可补 |
| 库 | (抖动-裸足_高跟鞋)少前2可露凯婚纱换O-3甲_AR186220 | 长发 | 9ba626afa44a3aa3/8a026ed4c1830deb/default/LongHair/63/0/4/5183 | 未覆盖 | 可补 |
| 库 | 2594256797 | 长发 | 9ba626afa44a3aa3/79bd6ace03c60001/default/LongHair/10/0/4/10000 | 已覆盖 | 全部已有物理 |
| 库 | 2594256797 | 长发 | 9ba626afa44a3aa3/79bd6ace03c60001/default/LongHair/10/0/4/8053 | 已覆盖 | 全部已有物理 |
| 库 | 2606520120 | 长发 | 9ba626afa44a3aa3/2a4806e381ec0002/default/LongHair/10/0/4/56 | 已覆盖 | 冲突跳过 |
| 库 | 2606520120 | 长发 | 9ba626afa44a3aa3/841c3529728d079a/default/LongHair/10/0/4/56 | 已覆盖 | 冲突跳过 |
| 库 | 2827787187 | 长发 | 9ba626afa44a3aa3/0100d1156dca0002/default/LongHair/10/0/4/10615 | 未知 | 冲突跳过 |
| 库 | 2827787187 | 长发 | 9ba626afa44a3aa3/915bcd63f45c5f98/default/LongHair/10/0/4/10615 | 未知 | 冲突跳过 |
| 库 | 2987603481 | 长发 | 9ba626afa44a3aa3/0391b96269f3608e/default/LongHair/10/0/4/3650 | 已覆盖 | 没有可补 |
| 库 | 2987603481 | 长发 | 9ba626afa44a3aa3/56da343a49740002/default/LongHair/10/0/4/3650 | 已覆盖 | 没有可补 |
| 库 | 3010610736 | 长发 | 9ba626afa44a3aa3/33dc4446ba640002/default/LongHair/10/0/4/3810 | 已覆盖 | 没有可补 |
| 库 | 3010610736 | 长发 | 9ba626afa44a3aa3/33dc4446ba640002/default/LongHair/10/0/4/4360 | 已覆盖 | 没有可补 |
| 库 | 3010610736 | 长发 | 9ba626afa44a3aa3/ec4c3373ea416713/default/LongHair/10/0/4/3810 | 已覆盖 | 没有可补 |
| 库 | 3010610736 | 长发 | 9ba626afa44a3aa3/ec4c3373ea416713/default/LongHair/10/0/4/4360 | 已覆盖 | 没有可补 |
| 库 | 3537420906 | 长发 | 9ba626afa44a3aa3/0abbd49417360002/default/LongHair/10/0/4/0 | 未知 | 冲突跳过 |
| 库 | 3537420906 | 长发 | 9ba626afa44a3aa3/17df47e60ca36849/default/LongHair/10/0/4/0 | 未知 | 冲突跳过 |
| 库 | 3621723720 | 长发 | 9ba626afa44a3aa3/46ca388f0c9b0002/default/LongHair/10/0/4/1723 | 已覆盖 | 没有可补 |
| 库 | 3621723720 | 长发 | 9ba626afa44a3aa3/46ca388f0c9b0002/default/LongHair/10/0/4/7 | 已覆盖 | 没有可补 |
| 库 | 3621723720 | 长发 | 9ba626afa44a3aa3/74fa01a11be3f987/default/LongHair/10/0/4/1723 | 已覆盖 | 没有可补 |
| 库 | 3621723720 | 长发 | 9ba626afa44a3aa3/74fa01a11be3f987/default/LongHair/10/0/4/7 | 已覆盖 | 没有可补 |
| 库 | 3703189971 | 长发 | 9ba626afa44a3aa3/1813fbcb7f0764c7/default/LongHair/10/0/4/10067 | 未覆盖 | 冲突跳过 |
| 库 | 3703189971 | 长发 | 9ba626afa44a3aa3/1813fbcb7f0764c7/default/LongHair/10/0/4/5955 | 未知 | 冲突跳过 |
| 库 | 3703189971 | 长发 | 9ba626afa44a3aa3/7e12077833580002/default/LongHair/10/0/4/10067 | 未覆盖 | 冲突跳过 |
| 库 | 3703189971 | 长发 | 9ba626afa44a3aa3/7e12077833580002/default/LongHair/10/0/4/5955 | 未知 | 冲突跳过 |
| 库 | 3730700338 | 长发 | 9ba626afa44a3aa3/079d12e38aec0002/default/LongHair/10/0/4/11317 | 已覆盖 | 冲突跳过 |
| 库 | 3730700338 | 长发 | 9ba626afa44a3aa3/fee0ea6a4b00bfba/default/LongHair/10/0/4/11317 | 已覆盖 | 冲突跳过 |
| 库 | Airi kitty nitty and royal bunny 2.3-10415-v1-1-1770357928-20261118-034509 | 长发 | 9ba626afa44a3aa3/1170c6160ac39134/default/LongHair/80/0/3/335327 | 未覆盖 | 可补 |
| 库 | Airi kitty nitty and royal bunny 2.3-10415-v1-1-1770357928-20261118-034509 | 长发 | 9ba626afa44a3aa3/3686718c2450ed23/default/LongHair/80/0/3/279407 | 未覆盖 | 可补 |
| 库 | Airi kitty nitty and royal bunny 2.3-10415-v1-1-1770357928-20261118-034509 | 长发 | 9ba626afa44a3aa3/e8cc534202f70002/default/LongHair/80/0/3/279407 | 未覆盖 | 可补 |
| 库 | Airi kitty nitty and royal bunny 2.3-10415-v1-1-1770357928-20261118-034509 | 长发 | 9ba626afa44a3aa3/e8cc534202f70003/default/LongHair/80/0/3/335327 | 未覆盖 | 可补 |
| 库 | BP-77_pack_AR834759-本体 | 长发 | 9ba626afa44a3aa3/deda39751f6f5621/default/LongHair/10/0/4/14493 | 未覆盖 | 可补 |
| 库 | VRC Airi【Asphodel】replace SA_AR130071-Body | 长发 | 9ba626afa44a3aa3/7892817e6d8181e1/default/LongHair/10/0/4/11302 | 未覆盖 | 可补 |
| 库 | VRC Airi【Asphodel】replace SA_AR130071-Body | 长发 | 9ba626afa44a3aa3/7892817e6d8181e1/default/LongHair/10/0/4/11830 | 未覆盖 | 可补 |
| 库 | VRC Airi【Asphodel】replace SA_AR266677-Body | 长发 | 9ba626afa44a3aa3/538ecc930ebe39d5/default/LongHair/10/0/4/11302 | 未覆盖 | 可补 |
| 库 | VRC Airi【Asphodel】replace SA_AR266677-Body | 长发 | 9ba626afa44a3aa3/538ecc930ebe39d5/default/LongHair/10/0/4/11830 | 未覆盖 | 可补 |
| 库 | VRC Lime(R18) | 长发 | 9ba626afa44a3aa3/74386b7866d30001/default/LongHair/10/0/4/11479 | 未知 | 冲突跳过 |
| 库 | VRC Lime(R18) | 裙摆 | 9ba626afa44a3aa3/74386b7866d30002/default/Skirt/6/0/4/2992 | 已覆盖 | 冲突跳过 |
| 库 | VRC Lime(R18) | 裙摆 | 9ba626afa44a3aa3/af592ac08538289b/default/Skirt/6/0/4/2992 | 已覆盖 | 冲突跳过 |
| 库 | VRC Manuka 【TwinkleSpica】替换RS-89-20261117-212350 | 长发 | 9ba626afa44a3aa3/00da7763cfa60001/default/LongHair/10/0/4/11537 | 未覆盖 | 可补 |
| 库 | VRC Manuka 【TwinkleSpica】替换RS-89-20261117-212350 | 裙摆 | 9ba626afa44a3aa3/70e7fbb31e1d0b37/default/Skirt/6/0/4/23932 | 未覆盖 | 可补 |
| 库 | VRC Manuka 【TwinkleSpica】替换RS-89-本体 | 长发 | 9ba626afa44a3aa3/518852b536a151ef/default/LongHair/10/0/4/11537 | 未覆盖 | 可补 |
| 库 | VRC Manuka 【TwinkleSpica】替换RS-89-裙子 | 裙摆 | 9ba626afa44a3aa3/70e7fbb31e1d0b37/default/Skirt/6/0/4/23932 | 未覆盖 | 可补 |
| 库 | ZZZ Norma UF 16 Inspector_AR578202 | 长发 | 9ba626afa44a3aa3/1fe223fe0d211852/default/LongHair/16/0/3/6489 | 未覆盖 | 可补 |
| 库 | airi初代恶堕战斗员zoey | 长发 | 9ba626afa44a3aa3/06c8571d53660002/default/LongHair/10/0/4/33563 | 已覆盖 | 冲突跳过 |
| 库 | airi初代恶堕战斗员zoey | 长发 | 9ba626afa44a3aa3/06c8571d53660002/default/LongHair/10/0/4/39831 | 已覆盖 | 冲突跳过 |
| 库 | airi初代恶堕战斗员zoey | 长发 | 9ba626afa44a3aa3/bb3f8df5a2a02194/default/LongHair/10/0/4/33563 | 已覆盖 | 冲突跳过 |
| 库 | airi初代恶堕战斗员zoey | 长发 | 9ba626afa44a3aa3/bb3f8df5a2a02194/default/LongHair/10/0/4/39831 | 已覆盖 | 冲突跳过 |
| 库 | mod | 长发 | 84fd7aab7cf6f62d/d93884ea73aaae2b/default/LongHair/16/0/3/12258 | 已覆盖 | 没有可补 |
| 库 | mod-options-body-f2f65529ede5ef01f285dade-4e8e23e0735fb4f02c1313dd | 裙摆 | b186eae3f2b61509/b69bc1bf1c0bd5c5/default/Skirt/12/0/3/7 | 已覆盖 | 冲突跳过 |
| 库 | mod-options-body-f2f65529ede5ef01f285dade-4e8e23e0735fb4f02c1313dd | 裙摆 | b186eae3f2b61509/f93d508ad9fa980d/default/Skirt/12/0/3/7 | 已覆盖 | 冲突跳过 |
| 库 | mod-options-helmet-144b870bf72db7680bfeff76-30a76265b008d3460a938b89 | 长发 | 84fd7aab7cf6f62d/d93884ea73aaae2b/default/LongHair/16/0/3/17194 | 已覆盖 | 冲突跳过 |
| 库 | mod-options-helmet-144b870bf72db7680bfeff76-647b40027c83c5b911b73162 | 长发 | 84fd7aab7cf6f62d/d93884ea73aaae2b/default/LongHair/16/0/3/6657 | 已覆盖 | 全部已有物理 |
| 库 | mod-options-helmet-144b870bf72db7680bfeff76-cd54924e127a006dc66b3b1b | 长发 | 84fd7aab7cf6f62d/d93884ea73aaae2b/default/LongHair/16/0/3/6657 | 已覆盖 | 全部已有物理 |
| 库 | shinano Honmei Knit替换CW-9白狼 I-92消防队 CE-27裂地者-20261117-212331 | 长发 | 9ba626afa44a3aa3/43a5b67cffa60001/default/LongHair/21/0/3/7495 | 未覆盖 | 可补 |
| 库 | shinano Honmei Knit替换CW-9白狼 I-92消防队 CE-27裂地者-20261117-212331 | 长发 | 9ba626afa44a3aa3/43a5b67cffa60001/default/LongHair/21/0/3/8579 | 未覆盖 | 可补 |
| 库 | 【差分】碧蓝航线-埃吉尔睡衣换DP-8_54fix_AR743110 | 长发 | 9ba626afa44a3aa3/510291bd9b94c994/default/LongHair/100/0/4/3434 | 未覆盖 | 可补 |
| 库 | 【裸足差分_抖动】少前2-芙洛伦-翠雀媚换O-3甲_AR223834 | 长发 | 9ba626afa44a3aa3/8a026ed4c1830deb/default/LongHair/63/0/4/2459 | 未覆盖 | 可补 |
| 库 | 埃吉尔睡衣-TG-122-完成版（身体+头盔）_AR590794 | 长发 | 9ba626afa44a3aa3/e79251f8f34d351a/default/LongHair/100/0/4/3434 | 未覆盖 | 可补 |
| 库 | 天宫心替换DS-10巨兽猎手 DS-42联邦之刃 DS191天蝎-20261117-212402 | 裙摆 | 9ba626afa44a3aa3/4e6527bd40390002/default/Skirt/24/0/3/30321 | 未覆盖 | 可补 |
| 库 | 天宫心替换DS-10巨兽猎手 DS-42联邦之刃 DS191天蝎-20261117-212402 | 裙摆 | 9ba626afa44a3aa3/b73039120ded7184/default/Skirt/37/0/3/30321 | 未覆盖 | 可补 |
| 库 | 守岸人 替换 女舰长 | 长发 | 9ba626afa44a3aa3/d87d04aacbc0269c/default/LongHair/53/0/8/5222 | 未覆盖 | 可补 |
| 库 | 少前2-芙洛伦-翠雀媚（独立）-20261114-151848 | 长发 | 9ba626afa44a3aa3/f258f6621d410001/default/LongHair/63/0/4/2459 | 未覆盖 | 可补 |
| 库 | 少前2可露凯婚纱（独立）-20261114-151734 | 长发 | 9ba626afa44a3aa3/1dec2d6e99cc0001/default/LongHair/63/0/4/5183 | 未覆盖 | 可补 |
| 库 | 尘白-胧嫣-20261114-152003 | 长发 | 9ba626afa44a3aa3/171960c6d9e60001/default/LongHair/81/0/3/4665 | 未覆盖 | 可补 |
| 库 | 爱弥斯民主官 | 长发 | 9ba626afa44a3aa3/82595b5d94c57343/default/LongHair/74/0/4/58352 | 未覆盖 | 可补 |
| 库 | 爱弥斯民主官 | 裙摆 | 9ba626afa44a3aa3/82595b5d94c57343/default/Skirt/9/0/4/16375 | 未覆盖 | 可补 |
| 库 | 爱弥斯民主官_2 | 长发 | 9ba626afa44a3aa3/82595b5d94c57343/default/LongHair/74/0/4/58352 | 未覆盖 | 可补 |
| 库 | 爱弥斯民主官_2 | 裙摆 | 9ba626afa44a3aa3/82595b5d94c57343/default/Skirt/9/0/4/16375 | 未覆盖 | 可补 |
| 库 | 碧蓝航线-埃吉尔睡衣（独立）-20261114-151921 | 长发 | 9ba626afa44a3aa3/0ae3e21650110002/default/LongHair/100/0/4/22501 | 未覆盖 | 可补 |
| 库 | 碧蓝航线-埃吉尔睡衣（独立）-20261114-151921 | 长发 | 9ba626afa44a3aa3/0ae3e21650110003/default/LongHair/100/0/4/26549 | 未覆盖 | 可补 |
| 库 | 碧蓝航线-埃吉尔睡衣（独立）-20261114-151921 | 长发 | 9ba626afa44a3aa3/7dcd75cc8ff74c3e/default/LongHair/100/0/4/26549 | 未覆盖 | 可补 |
| 库 | 碧蓝航线-埃吉尔睡衣（独立）-20261114-151921 | 长发 | 9ba626afa44a3aa3/84632800e512dca2/default/LongHair/100/0/4/22501 | 未覆盖 | 可补 |
| 库 | 金狮换FS-37SC_AR508263-本体 | 长发 | 9ba626afa44a3aa3/1438b7c93b07407d/default/LongHair/71/0/4/33066 | 未覆盖 | 可补 |
| 库 | 金狮换FS-37SC_AR508263-本体 | 长发 | 9ba626afa44a3aa3/488d2cb9f60413f2/default/LongHair/71/0/4/33066 | 未覆盖 | 可补 |
| 库 | 金狮换TG_AR687699-金狮换TG-8-本体 | 长发 | 9ba626afa44a3aa3/03f604f060d6f93b/default/LongHair/71/0/4/33066 | 未覆盖 | 可补 |
| 库 | 金狮换TG_AR687699-金狮换TG-8-本体 | 长发 | 9ba626afa44a3aa3/d65cf7c1fcbe0991/default/LongHair/71/0/4/33066 | 未覆盖 | 可补 |
| 库 | 金狮换TG_AR687699-金狮换TG-8_pack-本体 | 长发 | 9ba626afa44a3aa3/03f604f060d6f93b/default/LongHair/71/0/4/33066 | 未覆盖 | 可补 |
| 库 | 金狮换TG_AR687699-金狮换TG-8_pack-本体 | 长发 | 9ba626afa44a3aa3/d65cf7c1fcbe0991/default/LongHair/71/0/4/33066 | 未覆盖 | 可补 |
| VPK | 2606520120.vpk | 长发 | models/survivors/survivor_manager.mdl/1:0/LongHair/13/0/1:0/16292 | 已覆盖 | 冲突跳过 |
| VPK | 2827787187.vpk | 裙摆 | models/survivors/survivor_mechanic.mdl/1:0/Skirt/1/0/1:0/3709 | 已覆盖 | 冲突跳过 |
| VPK | 2987603481.vpk | 长发 | models/infected/witch.mdl/1:0/LongHair/17/0/1:0/257 | 已覆盖 | 没有可补 |
| VPK | 2987603481.vpk | 长发 | models/infected/witch_bride.mdl/1:0/LongHair/17/0/1:0/257 | 已覆盖 | 没有可补 |
| VPK | 3537420906.vpk | 长发 | models/survivors/survivor_teenangst.mdl/0:0/LongHair/68/0/0:0/21471 | 未知 | 冲突跳过 |
| VPK | 3537420906.vpk | 长发 | models/survivors/survivor_teenangst.mdl/0:0/LongHair/68/0/0:0/26919 | 未知 | 冲突跳过 |
| VPK | 3537420906.vpk | 长发 | models/survivors/survivor_teenangst.mdl/0:0/LongHair/68/0/0:0/7 | 已覆盖 | 冲突跳过 |
| VPK | 3537420906.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/0:0/LongHair/68/0/0:0/0 | 已覆盖 | 冲突跳过 |
| VPK | 3537420906.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/0:0/LongHair/68/0/0:0/21521 | 未知 | 冲突跳过 |
| VPK | 3537420906.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/0:0/LongHair/68/0/0:0/26969 | 未知 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst.mdl/0:0/LongHair/14/0/0:0/1992 | 已覆盖 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst.mdl/0:0/LongHair/14/0/0:0/2303 | 已覆盖 | 冲突跳过 |
| VPK | 3621723720.vpk | 裙摆 | models/survivors/survivor_teenangst.mdl/4:0/Skirt/0/0/4:0/635 | 未知 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst.mdl/7:0/LongHair/14/0/7:0/2049 | 已覆盖 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst.mdl/7:0/LongHair/14/0/7:0/4991 | 已覆盖 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/0:0/LongHair/14/0/0:0/1992 | 已覆盖 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/0:0/LongHair/14/0/0:0/2303 | 已覆盖 | 冲突跳过 |
| VPK | 3621723720.vpk | 裙摆 | models/survivors/survivor_teenangst_light.mdl/4:0/Skirt/0/0/4:0/635 | 未知 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/7:0/LongHair/14/0/7:0/2049 | 已覆盖 | 冲突跳过 |
| VPK | 3621723720.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/7:0/LongHair/14/0/7:0/4991 | 已覆盖 | 冲突跳过 |
| VPK | 3703189971.vpk | 长发 | models/survivors/survivor_teenangst.mdl/2:0/LongHair/16/0/2:0/5222 | 未覆盖 | 冲突跳过 |
| VPK | 3703189971.vpk | 裙摆 | models/survivors/survivor_teenangst.mdl/3:0/Skirt/0/0/3:0/435 | 已覆盖 | 冲突跳过 |
| VPK | 3703189971.vpk | 长发 | models/survivors/survivor_teenangst_light.mdl/2:0/LongHair/16/0/2:0/5222 | 未覆盖 | 冲突跳过 |
| VPK | 3703189971.vpk | 裙摆 | models/survivors/survivor_teenangst_light.mdl/3:0/Skirt/0/0/3:0/435 | 已覆盖 | 冲突跳过 |
| VPK | VRC Lime(R18) .vpk | 裙摆 | models/survivors/survivor_coach.mdl/2:0/Skirt/0/0/2:0/2016 | 已覆盖 | 冲突跳过 |
| VPK | VRC Lime(R18) .vpk | 长发 | models/survivors/survivor_coach.mdl/3:0/LongHair/14/0/3:0/8709 | 已覆盖 | 冲突跳过 |
| VPK | VRC Lime(R18) .vpk | 长发 | models/survivors/survivor_coach.mdl/3:0/LongHair/14/0/3:0/9227 | 已覆盖 | 冲突跳过 |

## 派活方验收（2026-11-25）

- 复核：`dotnet build WpfApp1.sln -c Debug` 0 警告 0 错误；正常 TEMP 下 `HD2SourceMigration.Tests` 失败 0、通过 613、跳过 1（W39/W40 报告里那条模板用例失败确认为仓库内 TEMP 造成的环境问题）。
- 结论：碎块合并、头纱单列、rig 多 Unit 归属、原生 SM 回读均达到要求，可进入阶段 2。
- 带入阶段 2 的用户决定：短发头壳不补，单独垂下的短发束识别为「需确认」；外套只补下摆且「需确认」；婚纱头纱与长发零间距层叠，生成后实测再定是否同补及参数。
