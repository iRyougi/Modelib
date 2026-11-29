# Vendored AlphaDefect-Public observation encoder

- Upstream: <https://github.com/hmty-CHEN/AlphaDefect-Public>, commit `f77831b6ea77b8ece32daf1912154ae081da875c` (`f77831b`).
- License: MIT, © 2026 Qiyue Chen — [`LICENSE`](LICENSE) is the upstream file byte for byte.
- Files: `engine/Sts2Headless/Engine/{Observation,ObservationOracle,Decision,Vocab}.cs`, `Obs/**` and `Compat/**` (43 files), copied byte for byte from upstream `game-v0.114.0/` at that commit. [`MANIFEST.sha256`](MANIFEST.sha256) lists their SHA-256; `python modelib/tools/verify_vendor.py [--upstream-git <clone>]` checks them (`.gitattributes` keeps git from rewriting line endings).
- **Not vendored**: `engine/catalog/` (`vocab.txt`, `aliases.txt`, `no_downside_relics.txt`, `catalog.json`). Upstream's `NOTICE.md` states these list entity IDs and numbers derived from the game's data and are not covered by the MIT license. Modelib reads them at run time, read-only, from the user's own AlphaDefect-Public checkout (`MODELIB_AD_CATALOG_DIR`).
- `Obs/Events.cs` contains `Roster`, the Crystal Sphere item list (sizes and counts) taken from the game's rules; it is game-derived data inside MIT-licensed code.
- Do not edit these files. Modelib-specific behaviour lives outside `vendor/` (see `src/Modelib/Adapters/AlphaDefectAdapter.cs`); a deliberate re-vendor replaces the files from a new upstream commit and rewrites the manifest with `--write`.
