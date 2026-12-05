<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/deskos/wordmark-dark.png">
  <img src="docs/images/deskos/wordmark-light.png" alt="DeskOS" width="360">
</picture>

**A developer-focused Windows 11 desktop: organized desktop boxes, a Raycast-style search launcher, live widgets for your code, and Claude Code integration, all in one app with one consistent look.**

</div>

> **Unofficial derivative.** DeskOS is an independent, modified version of [DeskBox](https://github.com/Tianyu199509/DeskBox) by Tianyu Zhu (朱天雨). It is **not affiliated with, endorsed by, or supported by** Tianyu Zhu or the DeskBox project. Please report DeskOS problems [here](https://github.com/JacksonBryantFGCU/DeskOS/issues), not to the DeskBox project.

## What DeskOS adds

DeskOS keeps everything DeskBox does (file boxes, clipboard history, global search, todos, quick notes, capsules, custom widgets) and tunes it for software development:

- **Coding widgets:** project launcher, git status board, script runner, Claude Code progress HUD, GitHub panel, ports and Docker panels.
- **Search as a launcher:** project and command scopes in the Alt+D popup, aimed at replacing Raycast-style tools.
- **Editor and terminal actions:** open folders in VS Code Insiders or Windows Terminal straight from desktop boxes.

Status: early development, no installer published yet.

## Build from source

Requirements: Windows 11, .NET SDK 10.0.404 (pinned in `global.json`), Visual Studio 2026 with the C++ x64 build tools and Windows 11 SDK, and the Rust toolchain pinned in `rust-toolchain.toml`.

```powershell
dotnet restore .\DeskBox.sln -p:Platform=x64
dotnet build .\src\DeskBox\DeskBox.csproj --configuration Debug --no-restore -p:Platform=x64 -v:minimal
dotnet test .\tests\DeskBox.Tests\DeskBox.Tests.csproj --configuration Debug --no-restore -p:Platform=x64 -v:minimal
```

Internal project, namespace and executable names still read `DeskBox` on purpose, which keeps merges from upstream small. The user-facing name, icons, installer identity and update/catalog endpoints are DeskOS's own.

Four tests are known to fail outside UTC+8 or on PCs without a `D:` drive; they depend on the original author's environment, not on DeskOS changes.

## Differences from upstream DeskBox

| Area | DeskOS |
| --- | --- |
| Name and icons | DeskOS name and its own placeholder mark; DeskBox logos removed |
| Updates | Checked against this repository's GitHub releases |
| Widget catalog and AI prompts | Loaded from this repository's `catalog/` folder |
| Feedback, website, donation, author pages | Removed from Settings; upstream feedback API disabled |
| Installer | Own app ID, so it never upgrades or removes an official DeskBox install |

The original DeskBox README is kept as [README.upstream.md](README.upstream.md).

## License

DeskOS is licensed under [GPL-3.0-only](LICENSE), the same license DeskBox is offered under, and keeps all original copyright notices. See [LICENSING.md](LICENSING.md) for the upstream project's licensing terms, including its trademark reservation, which is why this fork uses its own name and branding.

Copyright © 2026 Tianyu Zhu (original DeskBox code). Modifications © 2026 Jackson Bryant.
