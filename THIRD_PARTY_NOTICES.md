# Third-party notices

## AlphaDefect-Public (MIT)

`vendor/alphadefect/engine/Sts2Headless/Engine/` holds 43 observation-encoder source files copied byte for byte from
[hmty-CHEN/AlphaDefect-Public](https://github.com/hmty-CHEN/AlphaDefect-Public) at commit
`f77831b6ea77b8ece32daf1912154ae081da875c`, directory `game-v0.114.0/`. Several files under `src/Modelib/`
(`Session/*`, `LiveHooks.cs`) are adapted from the same commit (`RunSession.cs`, `RewardsFlow.cs`, `UiFlows.cs`,
`AgentCardSelector.cs`, `FakeScreens.cs`, `HeadlessFixes.cs`, `GameShim.cs`).
License: MIT, Copyright (c) 2026 Qiyue Chen. The full text is in [`vendor/alphadefect/LICENSE`](vendor/alphadefect/LICENSE).

`vendor/alphadefect/engine/catalog/` (`vocab.txt`, `aliases.txt`, `no_downside_relics.txt`, also shipped in
`mods/Modelib/catalog/`) comes from the same commit and is redistributed with the AlphaDefect author's permission.
Its `NOTICE.md` states these files list entity IDs and numbers derived from the game's data and are not covered by
the MIT license: they are not relicensed under MIT here. `catalog.json` is not included.

## Game assemblies

Modelib compiles against `sts2.dll`, `GodotSharp.dll` and `0Harmony.dll` taken from **your own** copy of
*Slay the Spire 2* (`STS2_GAME_ASSEMBLIES`). None of them, nor any other game file, decompiled source or game text,
is in this repository or redistributed by it.

## JsonSchema.Net (MIT)

`tests/Modelib.Tests` references the NuGet package [JsonSchema.Net](https://github.com/json-everything/json-everything)
(MIT, Copyright (c) Greg Dennis) for the schema test. It is restored by `dotnet`, not vendored.

## Disclaimer

Modelib is an independent project and is not affiliated with, endorsed by, or sponsored by Mega Crit.
*Slay the Spire* is a trademark of Mega Crit.
