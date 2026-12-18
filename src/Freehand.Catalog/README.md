# Freehand.Catalog

**English** | [中文](README.zh.md)

A port of the original model catalog (`src/freehand/modelmetadata.py`, `modelicons.py`):

- `ModelMetadata` — model capabilities (`Clean`, `Capabilities`, `Build`, `Lookup`, `Bundled`), reasoning levels
  (`EffortLevels`, `CleanEfforts`, `BuildEfforts`, `Efforts`, `BundledEfforts`) and prices/limits from the bundled
  `model-metadata.json`;
- `ModelIcons`, `ModelIconIndex` — brand icons for models (`IconFor`, `IconsFor`, `Svg`, `Build`, `Index`) from the
  bundled `model-icons.json`, without network requests.

The data files `Data/model-metadata.json`, `Data/model-icons.json`, `Data/model-icons.LICENSE` are copied from the
original unchanged (sha256 matches) and embedded as resources; `model-icons.LICENSE` is copied next to the build.
Icon sources and licences (MIT, LobeHub and models.dev) are listed in `Data/model-icons.LICENSE`; model metadata is
generated from the models.dev catalog (the original's `scripts/model-metadata.py`). `freehand models --sync` and
`freehand-agents models --sync` write the bundled catalog to `~/.freehand/models.json` locally, without network
access.
