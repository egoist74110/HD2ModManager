# 内置 lilToon 着色器

`LilToon.br` 是 Brotli 压缩的资源包，由 `LilToon.cs` 读取，转换角色时按部位套用。

## 来源和许可

- 着色器程序由 [LHD2 材质工坊](https://github.com/MCBlackWhite/hd2-material-workshop) v0.4.112 编译，许可为 AGPL-3.0，全文见 `LICENSE_AGPL-3.0.txt`。
  发布包 SHA-256：`779ca3bf0cee2f931c559c6a2e45646185ff61eb5430dfa93e1d4971e3f6a6fd`。
- 着色算法来自 [lilToon](https://github.com/lilxyzw/lilToon/tree/2.3.4)，许可为 MIT，全文见 `LICENSE_lilToon.txt`。
- 管理器自身为 GPL-3.0，按其第 13 条可以和 AGPL-3.0 组件合并分发。本目录的内容继续适用 AGPL-3.0。

## 内容

- 皮肤、脸、头发、衣服四种部位，各有主体、附加光照和描边三层，共 12 份材质。参数是公用的，见 `source/presets.json`。
- 四种部位各有一套镂空版（主体、附加光照，共 8 份），参数相同，按底图透明通道裁切，不描边。转换时把原遮罩并进底图的透明通道。
- `dither`：工坊编译结果里的抖动图。
- `atlas`、`zero`、`alb`、`nar`、`tg`：自制的纯色中性图（BC7，不标 sRGB），占住没有用到的贴图槽。后四张为 4×4，RGBA 依次是 `0,0,0,0`、`14,14,14,0`、`128,128,255,43`、`128,128,0,0`；`atlas` 为 512×512 的几块纯色拼图。
- `prerequisite`：工坊的共享渲染前置（v7），在游戏原版渲染配置上新增 11 处绘制通道，没有删改原有内容。
  `LilToon.CheckGameAsync` 转换前会比对游戏当前的原版配置，不一致时保留原渲染。

## 重新编译

1. 解压上面版本的工坊发布包，把插件目录放到 `src/liltoon_hd2_next`，再把 `source/` 里的脚本放在 `src` 旁边。
2. `python mk.py` 按 `presets.json` 生成编译请求 `req.json`。
3. `python comp.py req.json out` 编译。
4. `python final.py` 完成材质并用工坊自带的检查逐份校验，结果写到 `final/`。
5. `python -I pre.py 原版配置 gen` 由游戏原版渲染配置生成前置，结果与内置的逐字节一致。原版配置是游戏包 `ee6b1ba7e22d71ed` 里的同名渲染配置。
6. `python pack.py 中性图目录 gen/ee6b1ba7e22d71ed.patch_0 pack.bin` 打包，再用 Brotli（质量 9，窗口 24）压缩为 `LilToon.br`。

底图按 `row_origin='top'` 编译，着色器直接使用原 UV，不翻转 UV 或图片。

底图按 `view='encoded_UNORM'` 编译，由着色器把 sRGB 换算成线性。转换时底图统一写成不带 sRGB 标记的格式（如 99 改 98），像素不变。
实机中这套着色器读 sRGB 标记的底图时显卡不会换算，用 `source_sRGB_view` 编译会让浅色过曝。

游戏更新渲染配置后，需要换用工坊新的前置，并同步更新 `LilToon.cs` 里的 `Baseline`。
