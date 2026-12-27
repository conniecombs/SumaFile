# SumaFile WinUI solution

The C# side of SumaFile: the WinUI 3 window, its logic, the named-pipe client
for the Rust file service, and the plugin host. The repository
[README](../README.md) describes the product, and
[Architecture](../docs/development/ARCHITECTURE.md) describes how the processes fit
together.

## Projects

`SimpleFile.sln` holds the six projects below and the Hello fixture plugin.
[sumafile-plugins](https://github.com/conniecombs/sumafile-plugins) owns the six product plugins,
the template and the loopback SFTP test server.

| Project | Role |
| --- | --- |
| `SimpleFile.App` | The unpackaged WinUI 3 window: XAML, dialogs, controls, and the Debug-only UI smoke |
| `SimpleFile.Core` | Workspace state and controllers, navigation, transfers, menus, settings, the service's lifetime. No WinUI types |
| `SimpleFile.Ipc` | The length-prefixed JSON-RPC client for the named pipe, binary frame decoding, and the wire models |
| `SimpleFile.PluginSdk` | The contract a plugin's UI assembly is built against; packed as the `SumaFile.PluginSdk` package |
| `SimpleFile.PluginHost` | Plugin discovery, manifests, consent, loading and backend processes |
| `SimpleFile.Tests` | xUnit tests for all of the above |

Target: Windows 10 version 2004 or later and Windows 11, x64,
`net10.0-windows10.0.19041.0`, with the Windows App SDK self-contained.

## Build and test

Run this from the repository root.

```powershell
npm run dev
```

This builds the Rust service, stages the [pinned plugins](../plugins.lock.json)
and runs the app. To build without running, use `npm run build:winui`.
Both commands stage the bundled plugins and optional packages under
`target/plugin-stage/Debug`. See [offline development](../docs/development/README.md#build-the-plugins)
for local inputs.

The tests start the real service and load real plugins. Prepare those dependencies first.

```powershell
cargo build --locked -p simplefile-service
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-fixture-plugin.ps1
npm run build:plugins
npm run check:winui
```

The tests use the staged Git and Remote client DLLs, real backends, and
the server and starter fixture in `target/plugin-stage/Debug/test-tools`. Run
`npm run build:plugins -- -Test` to test the plugin implementations too.

The app finds `simplefile-service.exe` beside itself or in the Cargo output
folders. Set `SIMPLEFILE_SERVICE_PATH` to use another build.

## Release payload

```powershell
npm run build:winui:release
Start-Process dist\winui\payload\SumaFile.exe
```

The three release commands (`build`, `build:winui:release` and
`release:build`) start the same Windows PowerShell script. They work when
the default npm shell cannot find a second copy of npm on a long Windows
`PATH`. Pass build switches after `--`, for example
`npm run build:winui:release -- -OfflinePlugins`. See the
[local plugin requirements](../docs/development/README.md#verify-plugin-archives-offline)
before running that command offline.

The release build writes these files to `dist/winui/`.

- `payload\` with `SumaFile.exe`, `simplefile-service.exe`, the Windows App SDK
  files, bundled `plugins\` and offline `marketplace\` packages
- `SumaFile_<version>_x64-winui-portable.zip`
- `SumaFile_<version>_x64-winui-setup.exe`, when NSIS (`makensis`) is installed
- `SumaFile_<version>_x64-winui.msi`, when WiX 3.14.1 or later is installed
- `latest-winui.json`, the updater manifest

An unpackaged WinUI executable needs `resources.pri` and its `.xbf` files
beside it; the build copies them. If the window never appears, read
`%LOCALAPPDATA%\SumaFile\startup.log`; see [Support](../docs/SUPPORT.md).

[Testing and verification](../docs/REFERENCE.md#testing-and-verification)
lists the smoke tests for the payload and installers.
