# Freehand.Catalog

[English](README.md) | **中文**

原版模型目录（`src/freehand/modelmetadata.py`、`modelicons.py`）的移植：

- `ModelMetadata` —— 内置 `model-metadata.json` 中的模型能力（`Clean`、`Capabilities`、`Build`、`Lookup`、`Bundled`）、推理等级（`EffortLevels`、`CleanEfforts`、`BuildEfforts`、`Efforts`、`BundledEfforts`）以及价格/限额；
- `ModelIcons`、`ModelIconIndex` —— 来自内置 `model-icons.json` 的模型品牌图标（`IconFor`、`IconsFor`、`Svg`、`Build`、`Index`），不访问网络。

数据文件 `Data/model-metadata.json`、`Data/model-icons.json`、`Data/model-icons.LICENSE` 从原版原样复制（sha256 一致）并作为资源嵌入；`model-icons.LICENSE` 会复制到构建输出旁。图标来源与许可（MIT、LobeHub 与 models.dev）列在 `Data/model-icons.LICENSE` 中；模型元数据由 models.dev 目录生成（原版的 `scripts/model-metadata.py`）。`freehand models --sync` 与 `freehand-agents models --sync` 在本地把内置目录写入 `~/.freehand/models.json`，不访问网络。
