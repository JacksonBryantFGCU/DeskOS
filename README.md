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

- **Widget board:** widgets snap into a right-side board with a faint glass panel. Hover or right-click the board's edge tab to pick a layout, like Windows snap layouts: with three widgets, for example, one full-height column on the left and two stacked on the right. Widgets resize to fill the board, and the layout is remembered for each widget count. You can also pick the board width. Win+` brings the board up over the app you're in, tinted to match it; press it again to send it back. On the desktop itself, Win+` collapses the board to the tab and expands it.
- **Code widget:** a built-in widget with Projects and Git tabs. Projects lists your project folders newest first, opening them in VS Code Insiders, Windows Terminal or File Explorer. Git shows changes and ahead/behind status for each repo, with fetch and fast-forward pull buttons. Add it from the widget drawer; DeskOS asks once before it runs PowerShell and git.
- **Widget drawer:** Alt+A (or `#` in the command bar) opens a searchable list of every widget DeskOS can add, next to the board. Add puts one on the board. If nothing matches, *Create “…” as a widget* opens Widget Studio and builds it from what you typed.
- **Command bar:** double-tap Ctrl runs DeskOS commands as well as finding apps and files. Type a project name to open it in VS Code, open a terminal there, or `git pull` it. With dev-kit in `Documents\dev-kit`, *Work on* a project runs dev-kit's `work` command, and typing `new-app vite my-site` creates a new app in a terminal. Type `>` to list every command, `@` for your Spaces, `#` to add a widget (`#weather`), or `,` to search Settings. Board, layout and widget-drawer commands are there too. Ctrl+, in the command bar opens Settings.
- **Script commands:** every `.ps1`, `.cmd` or `.bat` file in `%USERPROFILE%\DeskOS\commands` shows up in the command bar as a command. It runs hidden and its last line of output appears as a toast. A `# @title`, `# @description` or `# @terminal` line at the top of the script changes its name, adds a description, or runs it in a visible terminal. Search for *Open the script commands folder* to get started; DeskOS adds a README and an example.
- **Spaces:** a Space is one project's setup: which apps are open and where their windows sit, which dev servers run, and which widgets the board shows. Arrange your windows and board the way you like for a project, then type `@save` and a name in the command bar (for example `@save ace-ai`; `save space ace-ai` works too). A list of the open windows comes up first so you can untick any that don't belong. Later, *Open Space ace-ai* reopens the apps that aren't running (VS Code opens the project's folder), puts every window back in its place, starts the dev servers in the background (see Dev servers below; add `"servers": "terminal"` to a Space to run them in a Windows Terminal window instead), and switches the board to that Space's widgets and layout. Minimized windows are left out when saving. Store apps such as WhatsApp or Windows Terminal are started again by their app ID. The Space's toast lists any widgets it hid; add `"hideOtherWidgets": false` to a Space's `board` to keep your other widgets showing. Alt+Shift+S lists your Spaces. Spaces are plain JSON files in `%USERPROFILE%\DeskOS\spaces`; *Edit Space …* opens one. Dev servers are only added for projects whose VS Code tasks don't already start them, such as dev-kit projects.
- **Status bar:** a thin bar across the top of the main screen; Windows keeps maximized windows below it. It shows the project you're on (taken from the window in front, such as VS Code's title, or the last Space you opened) with its git branch, changed files and commits to push or pull; the dev servers listening on local ports (click one to open it in the browser or stop it); open pull requests and the latest CI run for the project's GitHub repo (through the `gh` CLI); and what Claude Code is doing in your latest session (working or your turn, the project and how much context it's using), with a toast when Claude finishes. Claude Code status is read from its session files, so no Claude Code settings are changed. The bar steps aside for full-screen apps. Alt+B shows or hides it (or right-click it). If GitHub doesn't answer, the last result stays, dimmed.
- **AI with your Claude subscription:** in Settings › AI, choose *Claude (your subscription, via Claude Code)*. Widget Studio and the other AI features then run through the Claude Code CLI with your Claude Pro or Max login, so no API key is needed and usage counts against your plan. Claude Code must be installed and signed in (run `claude` once). It runs with no tools, no MCP servers and no settings files, as a plain chat model.
- **Dev servers:** DeskOS can run a project's dev servers for you in the background: the `dev` script in its package.json (npm or pnpm, in the project folder or in `frontend` and `backend`), or a Space's commands. Starting them asks first whether to open the project in VS Code Insiders too, and which other running dev servers to stop so two projects don't fight over a port (when VS Code's own tasks start the project's server, as in dev-kit projects, DeskOS doesn't start a second copy). Stop, restart them, or open their log, from the command bar (*Start dev servers: ace-ai*) or the status bar's project menu. The last 200 lines of each server's output are kept, and the full log is in DeskOS's data folder under `dev-servers`. If a server stops on its own, the camera island shows why (the error line) with *Restart* and *Show log*. Servers DeskOS started are stopped when DeskOS exits.
- **Start Claude Code here:** *Start Claude Code in ace-ai* in the command bar, or *Start Claude Code here* in the status bar's project menu, opens the project in VS Code Insiders with `claude --dangerously-skip-permissions` running in its terminal. It works the way dev-kit projects do: a *Claude* task in `.vscode/tasks.json` that runs when the folder opens (DeskOS adds it if the project doesn't have one). For a new project, type `claude new my-app`: DeskOS makes the folder in your projects folder, runs `git init`, and opens it the same way. If the project is already open in VS Code, run the *Claude* task from *Tasks: Run Task*.
- **Shortcuts:** double-tap Ctrl opens the command bar, Alt+W shows or hides all widgets, Alt+A adds a widget, Win+` brings up the board, Alt+B shows or hides the status bar, Alt+Shift+S lists Spaces, Alt+L picks up your top open loop and Alt+, opens Settings. Spaces moved off Alt+S in 2.2 so Outlook's Alt+S (Send) works again. When you record a shortcut in Settings, DeskOS stops you from picking one of its own fixed shortcuts and warns when the one you pick is a common shortcut in other apps (such as Alt+D in browsers, Alt+S in Outlook or Ctrl+, in VS Code). Upgrading from DeskOS 2.0 moves the command bar from Alt+D and show/hide widgets from F7 once, unless you had changed them.
- **Planned:** a Claude Code progress HUD, a script runner, and project and command scopes in the Alt+D search popup, aimed at replacing Raycast-style tools.

Status: early development. Installers are on the [Releases](https://github.com/JacksonBryantFGCU/DeskOS/releases) page. They are not code-signed yet, so Windows SmartScreen shows a warning; choose *More info*, then *Run anyway*.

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
| Name and icons | DeskOS name and its own logo; DeskBox logos removed |
| Updates | Checked against this repository's GitHub releases |
| Widget catalog and AI prompts | Loaded from this repository's `catalog/` folder |
| Feedback, website, donation, author pages | Removed from Settings; upstream feedback API disabled |
| Installer | Own app ID and install folder, so it never upgrades or removes an official DeskBox install |
| Desktop layout | New widgets go to a free spot; the widget board arranges and sizes them automatically |

The original DeskBox README is kept as [README.upstream.md](README.upstream.md).

## License

DeskOS is licensed under [GPL-3.0-only](LICENSE), the same license DeskBox is offered under, and keeps all original copyright notices. See [LICENSING.md](LICENSING.md) for the upstream project's licensing terms, including its trademark reservation, which is why this fork uses its own name and branding.

Copyright © 2026 Tianyu Zhu (original DeskBox code). Modifications © 2026 Jackson Bryant.
