# Repository Guidelines

## Project Structure & Module Organization

ClipFlow is a Windows clipboard history app built with C#, .NET 8, WinUI 3, and the Windows App SDK.

- `ClipFlow/ClipFlow/`: application entry points, `Views/`, `ViewModels/`, platform `Services/`, Debug-only `Diagnostics/`, and branded `Assets/`.
- `ClipFlow/ClipFlow.Core/`: models, SQLite persistence (`winsqlite3.dll`), content identity, text paging, and localized `.resx` resources.
- `ClipFlow/ClipFlow.Tests/`: executable core acceptance checks and clipboard fixtures.
- `scripts/`: PowerShell build, test, packaging, and asset tools.
- `docs/`: current validation and Store release instructions. Earlier notes live in `docs/archive/`, and dependency notices in `licenses/`.

## Build, Test, and Development Commands

Run these commands from the repository root on Windows. Install .NET SDK 8 or newer. CI uses .NET 10, and the first restore requires network access.

- `./scripts/Build.ps1 -Run`: build and launch the unpackaged Debug x64 app. Pass `-OutputDirectory <dir>` to reuse a build output folder for faster incremental iteration.
- `./scripts/Build.ps1 -Configuration Release`: build the Release app.
- `./scripts/Test.ps1`: run core acceptance checks and test-harness validation.
- `./scripts/Test-PreviewControls.ps1`: run headless WinUI checks (`preview-controls` and `close-without-tray` / `ViewLifecycleScenario`) covering real `MainWindow` controls, card recycling, thumbnail viewport lifecycle, image preview, and recording/tray controls without activating a window.
- `./scripts/Test.ps1 -Integration -AllowDesktopInteraction`: exercise the UI, mouse, keyboard, and clipboard on an idle or isolated Windows desktop.
- `./scripts/Test-ReleaseReadiness.ps1`: run release source checks used by CI.

Store packaging requires Visual Studio MSBuild and WinUI/MSIX tooling; follow `docs/STORE-RELEASE.md`.

## Coding Style & Naming Conventions

Match nearby code: four-space C# indentation, file-scoped namespaces, PascalCase types/members, camelCase locals/parameters, and `_camelCase` private fields. Keep nullable annotations enabled and follow existing XAML formatting. No dedicated formatter or linter configuration is checked in.

Preserve MVVM boundaries, native Fluent controls, theme resources, and keyboard accessibility. Keep expensive I/O off the UI thread.

## Engineering Taste & Anti-Rot

- **Validate at trust boundaries, trust internal invariants**: Check untrusted or external boundaries once (clipboard payloads, filesystem paths, SQLite/JSON deserialization, WinRT/OS interop). Do not litter internal methods with redundant `null`, type, or "impossible state" guards that C# nullable types or upstream invariants already guarantee.
- **No silent swallowing or invented fallbacks**: Never add broad `catch (Exception)` blocks, silent retries, arbitrary range clamping, or fabricated defaults (`""`, `0`, empty collections) just to keep running. Catch only specific, expected boundary exceptions where recovery is intentional; let broken internal invariants fail loudly.
- **Fix root causes, not symptoms**: Never mask layout, threading, or lifecycle bugs with `Task.Delay` workarounds, extra boolean band-aids, or parallel fallback branches.
- **Proportionality & zero speculative bloat**: Keep edits strictly proportional to the problem. Do not introduce unused interfaces, wrapper layers, config knobs, or legacy compatibility shims "just in case". When replacing a path, delete dead code cleanly rather than leaving fallback branches behind.

## Architecture & Release Invariants

- **Localization**: Keep all user-facing strings synchronized across `Strings.resx` (zh-CN), `Strings.en-US.resx`, and `Strings.zh-TW.resx`; never hardcode UI copy.
- **Persistence & privacy**: `HistoryStore` uses Windows `winsqlite3.dll` with versioned migrations in `Migrate()`; never drop or recreate a failing database. `LifecycleLog` must never write clipboard content, user paths, or exception messages.
- **Memory & UI layout**: Keep `MainViewModel` backed by lightweight `HistoryPreview` entries (never retain full multi-MB text in list items). Attach `ThumbnailViewport` only to fixed-size containers and never mutate layout-affecting properties synchronously inside `EffectiveViewportChanged`.
- **Release gates**: Keep `ClipFlow/Directory.Build.props`, `ClipFlow/ClipFlow/Package.appxmanifest`, `ClipFlow/ClipFlow/app.manifest`, and release docs (`README.md`, `PRIVACY.md`, `docs/STORE-RELEASE.md`, `docs/VALIDATION.md`) on the exact same version.

## Testing Guidelines

- **Default agent verification (non-disruptive)**: Run `./scripts/Test.ps1`, `./scripts/Test-PreviewControls.ps1`, and `./scripts/Test-ReleaseReadiness.ps1`.
- **Desktop-interactive tests (notify, do not auto-run)**: Tests with `-AllowDesktopInteraction` (`Test.ps1 -Integration`, `Test-QuickFeatures.ps1`, `Test-Tray.ps1`, `Test-TitleBar.ps1`, `Test-PackagedStartup.ps1`, `Smoke-Release.ps1`) activate windows, simulate keyboard/mouse input, or touch the clipboard. When changes touch clipboard, image, tray, theme, view, or startup behavior, **inform the user which interactive test applies and that it will interrupt their active desktop/clipboard, and do not run it unless the user explicitly approves**.
- **Where to add tests**:
  - Core logic: `ClipFlow/ClipFlow.Tests/Program.cs` using `Check(condition, "descriptive behavior")` (executable console app, not `dotnet test`).
  - Headless WinUI controls/views: `ClipFlow/ClipFlow/Diagnostics/PreviewControlsScenario.cs` or `ViewLifecycleScenario.cs` (Debug-only, stripped from Release, executed by `Test-PreviewControls.ps1`).
- Use GUID-isolated data directories, preserve migration/favorite/settings behavior, and remove temporary `artifacts/` outputs when finished.

## Commit, Security & Configuration

Keep diffs focused and follow `CONTRIBUTING.md` for commit/PR conventions. Preserve local-only storage; discuss new networking, telemetry, or permissions first. Never commit clipboard data, databases, screenshots containing private content, credentials, certificates, personal Store associations, absolute drive-qualified paths, or build outputs.
