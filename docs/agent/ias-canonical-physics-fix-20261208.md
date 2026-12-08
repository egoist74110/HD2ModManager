# IAS 共享物理（shared canonical）导致官方 2.0 转换失败：根因与修复

## 根因
官方 `model_profile.compile_profile` 对不带补丁段 / 动态形状 / v2 规则的物理链有硬规则：某 Unit 的骨表只要含该链任一非根关节，就必须含整条链（第 166 行 `assert all(j['bone'] in names ...)`）。
我们的 `VpkExtractor.BuildDomainUnitsAsync` 在骨数 ≤256 的分支里，给**每个** Unit 的 `extraBones` 写入全部链的末端骨（`*_HD2PB_Tip`，`tipBoneByJiggleName.Values`），但链上的真实骨只按该 Unit 的蒙皮选择（`ExtraBoneSubset`）。AQ SDK 再按"Unit 实际蒙皮到的链整条要求"补全。结果：没蒙到某条链的 Unit（8 个小 Unit，84/117/118 骨）骨表里只有该链末端骨、没有链根与中间骨，满足"含非根关节"却不是整链，触发断言。
- urara-zoey：8 个 Unit × 2 链（Choker、Phone_Strap 链），共 16 处。
- gmod-miku-classic：98 处（裙摆、领带、胸部等 13 链，分布在小 Unit 上）。
- gmod-novabeast：184 处（23 链）。
- 其余 5 个样本没有 BODY 共享物理文件（无链），故不触发。头盔域是逐部件 `.hd2phys`，按 Unit 只含自己的链，也不触发。
共享文件名/拆分本身没有问题：`<stem>.<unit>.hd2phys` 与 `canonical.hd2phys` 的选择与官方 make_binding 一致（有逐 Unit 文件用逐 Unit，否则用 canonical）。

## 1.x 的做法
1.6.5 Generator 目录只含运行时（Lua/原生桥），不含打包逻辑；canonical/consumers/requires-shared 由 AQ SDK `shared_physics.compile_shared_physics_pack` 生成，我们和 1.x 作者包用同一份。其设计契约是"完整链、多个 BODY 消费者"（SDK 注释原文），`physics_packaging.required_profile_bones_by_unit` 对被蒙到的链整条保留，对没蒙到的链一根不留。我们的偏差仅在于多喂了孤立的末端骨；骨数 >256 的分支本来就只带已选合成骨的末端骨，与本修复一致。

## 修复
`VpkExtractor.TipNamesForSelectedExtras`：Unit 的末端骨只取其已选合成骨对应的末端骨（两个分支统一规则）。没有改 canonical 文件或 SDK 调用，也没有按样本写死任何参数；Unit 的实际 TransformInfo 不变（仍是完整骨表），只改骨表（rig）声明。
物理不丢失：canonical hd2phys 的链数/关节数修复前后相同（见下），有蒙皮的 Unit 仍由 SDK 补全整链。

## 对比（`tmp/ias-fix/<id>/`，检查脚本 `tmp/ias-fix/check_canonical.py`，只读复刻 make_binding + 第 166 行条件）
| 样本 | convert2 前 | convert2 后 | check 违规 前→后 | canonical 链/关节（前=后） | consumers 骨数（前→后） |
|---|---|---|---|---|---|
| vpk-urara-zoey | 失败 | 成功 15.5 MB | 16→0 | 2/8 | 84..90 → 63..75 |
| gmod-miku-classic | 失败 | 成功 7.8 MB | 98→0 | 13/45 | 117..144 → 63..117 |
| gmod-novabeast | 失败 | 成功 8.3 MB | 184→0 | 23/66 | 118..150 → 63..127 |
| pmx-luotianyi-school（回归） | 成功 | 成功 7.3 MB | 0→0 | 无共享文件，头盔 8 链/26 关节不变 | – |
check 脚本对 5 个原本成功的样本（luotianyi、chiyu、noachis-l 的旧包）也报 0 违规；3 个失败样本旧包报违规，与官方结果一一对应。

## 测试
- 新增 `IasPackagingServiceTests.UnitTipBonesFollowOnlyTheExtraBonesTheUnitCarries`。
- `dotnet build . -c Debug -nodeReuse:false`：0 警告 0 错误。
- HD2SourceMigration.Tests：775 通过 / 1 跳过 / 0 失败（HD2_TEST_MANAGER_ROOT 已设）。脚本目录无 Python 测试，故用 C# 测试。

## 未验证
- 1.x 运行时（原生 DLL）对新包的实机读取没有测：只确认包仍由同一 SDK 通过其自带的映射/父链校验生成，且每个 Unit 的消费关系只是少了无用末端骨（映射本来就允许 UNMAPPED）。需游戏内用 1.x 载入一次。
- 2.0 转换成功后，转换产物里的物理模块与游戏内摆动未检查（zip 内无独立 phys 文件，物理在补丁里）。
- 只改了 VpkExtractor 路径（所有源格式共用）；`PatchExtractor`（普通 Mod 转 IAS）不写末端骨，未改。
- 未改 CliApplication.cs / CliArguments.cs / CliIasPackaging.cs。
