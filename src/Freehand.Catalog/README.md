# Freehand.Catalog

Перенос каталога моделей оригинала (`src/freehand/modelmetadata.py`, `modelicons.py`):

- `ModelMetadata` — возможности модели (`Clean`, `Capabilities`, `Build`, `Lookup`, `Bundled`), уровни
  рассуждений (`EffortLevels`, `CleanEfforts`, `BuildEfforts`, `Efforts`, `BundledEfforts`) и цены/лимиты из
  встроенного `model-metadata.json`;
- `ModelIcons`, `ModelIconIndex` — брендовые иконки моделей (`IconFor`, `IconsFor`, `Svg`, `Build`, `Index`) из
  встроенного `model-icons.json` без сетевых запросов.

Данные `Data/model-metadata.json`, `Data/model-icons.json`, `Data/model-icons.LICENSE` скопированы из оригинала
без изменений (sha256 совпадает) и встроены ресурсами; `model-icons.LICENSE` копируется рядом со сборкой.
Источники и лицензии иконок (MIT, LobeHub и models.dev) — в `Data/model-icons.LICENSE`; метаданные моделей
сгенерированы из каталога models.dev (`scripts/model-metadata.py` оригинала).
