import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { archivePin } from './lib/plugin-archives.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..');

function fail(message) {
  console.error(`WinUI packaging check failed: ${message}`);
  process.exitCode = 1;
}

function readText(relativePath) {
  const fullPath = path.join(repoRoot, relativePath);
  if (!fs.existsSync(fullPath)) {
    fail(`missing ${relativePath}`);
    return '';
  }
  return fs.readFileSync(fullPath, 'utf8');
}

function requireSnippet(source, file, snippet) {
  if (!source.includes(snippet)) {
    fail(`${file} must include ${snippet}.`);
  }
}

const requiredFiles = [
  'packaging/winui/sumafile-winui.nsi',
  'packaging/winui/Product.wxs',
  'scripts/run-pwsh.cmd',
  'scripts/build-winui-release.cmd',
  'scripts/build-winui-release.ps1',
  'scripts/check-winui.mjs',
  'scripts/write-latest-winui.mjs',
  'scripts/write-third-party-notices.mjs',
  'scripts/lib/third-party-notices.mjs',
  'scripts/smoke-winui-startup.ps1',
  'scripts/smoke-winui-file-ops.ps1',
  'scripts/smoke-winui-msi.ps1',
  'scripts/smoke-winui-nsis.ps1',
  'scripts/smoke-winui-upgrade.ps1',
  'scripts/smoke-winui-msi-lifecycle.ps1',
  'scripts/lib/wix-msi.ps1',
  'scripts/generate-winui-icon.py',
  'scripts/check-winui-parity-gate.mjs',
  'docs/development/PARITY_GATE.md',
  'src-winui/SimpleFile.App/SimpleFile.App.csproj',
  'src-winui/SimpleFile.PluginSdk/SimpleFile.PluginSdk.csproj',
  'src-winui/SimpleFile.PluginHost/SimpleFile.PluginHost.csproj',
  'crates/simplefile-service/Cargo.toml',
  // The media process: decoders for image formats Windows may have no codec for. It ships beside the service.
  'crates/sumafile-media/Cargo.toml',
  'crates/sumafile-media-client/Cargo.toml',
  // The video process: video thumbnails through Windows' own decoders. It ships beside the service too.
  'crates/sumafile-video/Cargo.toml',
  'crates/sumafile-imaging/Cargo.toml',
  // Decoders ported from Oculante carry its MIT licence, and the text ships in the payload.
  'crates/sumafile-media/LICENSE-oculante.txt',
  'crates/sumafile-plugin/Cargo.toml',
  'crates/sumafile-plugin/README.md',
  'crates/simplefile-ipc/README.md',
  'plugins.lock.json',
  'scripts/build-plugins.ps1',
  'scripts/prepare-plugins.mjs',
  'scripts/check-plugin-archives.mjs',
  'scripts/expand-plugin-archive.ps1',
  'scripts/review-plugin-set.mjs',
  'scripts/lib/plugin-archives.mjs',
  'scripts/lib/plugin-inputs.mjs',
  'scripts/lib/copy-powershell-runtime.ps1',
  'scripts/lib/plugin-set.mjs',
  'scripts/lib/plugin-staging.ps1',
  'scripts/test-plugin-staging.ps1',
];

for (const relativePath of requiredFiles) {
  if (!fs.existsSync(path.join(repoRoot, relativePath))) {
    fail(`missing ${relativePath}`);
  }
}

const nsis = readText('packaging/winui/sumafile-winui.nsi');
const installedProcesses = readText('packaging/winui/InstalledProcesses.nsh');
const setupOwnership = readText('packaging/winui/SetupOwnership.nsh');
const wxs = readText('packaging/winui/Product.wxs');
const buildScript = readText('scripts/build-winui-release.ps1');
const packageJson = readText('package.json');
const releaseYml = readText('.github/workflows/release.yml');
const ciYml = readText('.github/workflows/ci.yml');
const releaseBuildYml = readText('.github/workflows/release-build.yml');
const installerSmokeYml = readText('.github/workflows/installer-smoke.yml');
const appCsproj = readText('src-winui/SimpleFile.App/SimpleFile.App.csproj');
const pluginStaging = readText('scripts/lib/plugin-staging.ps1');

let packageScripts = {};
try {
  packageScripts = JSON.parse(packageJson).scripts ?? {};
} catch (error) {
  fail(`package.json must be valid JSON: ${error.message}`);
}

const nsisSnippets = [
  'Name "SumaFile"',
  '!include "SetupOwnership.nsh"',
  'Call SetupOwnership',
  'Call un.SetupOwnership',
  '!include "InstalledProcesses.nsh"',
  'Call StopInstalledProcesses',
  'Call un.StopInstalledProcesses',
  '!insertmacro MUI_PAGE_COMPONENTS',
  'SumaFile.exe',
  'InstallDir "$LOCALAPPDATA\\Programs\\SumaFile-WinUI"',
  'RequestExecutionLevel user',
  'QuietUninstallString',
  'RMDir /r "$INSTDIR\\tools\\7zip"',
  '$INSTDIR\\plugins\\com.sumafile.sevenzip',
  '$INSTDIR\\plugins\\com.sumafile.remote',
  '$INSTDIR\\plugins\\com.sumafile.git',
  // A reinstall or upgrade without /D= goes to the folder the last install used, so the user's plugins, plugin data,
  // approvals and plugin log in that folder are kept.
  'InstallDirRegKey HKCU',
];

for (const snippet of nsisSnippets) {
  requireSnippet(nsis, 'packaging/winui/sumafile-winui.nsi', snippet);
}

for (const snippet of ['InstallLocation', 'UninstallString', 'InstallDir',
  'CheckSetupEntry "$INSTDIR\\simplefile-service.exe" 0 0', 'CheckSetupEntry "$INSTDIR\\uninstall.exe" 0 0']) {
  requireSnippet(setupOwnership, 'packaging/winui/SetupOwnership.nsh', snippet);
}

// The installer replaces each bundled plugin folder, never the whole plugins root or plugins-data: those hold the
// user's plugins and every plugin's data (phase 4). The closing quote right after the folder keeps the per-plugin
// lines from matching. "never touched" was the pre-phase-4 promise about a %LOCALAPPDATA% user root.
const forbiddenNsisSnippets = [
  'never touched',
  'RMDir /r "$INSTDIR\\plugins"',
  'RMDir /r "$INSTDIR\\plugins-data"',
];

for (const snippet of forbiddenNsisSnippets) {
  if (nsis.includes(snippet)) {
    fail(`packaging/winui/sumafile-winui.nsi must not contain ${snippet}; user plugins and plugin data in $INSTDIR survive a reinstall or upgrade.`);
  }
}

// Identically named processes in other installations belong to the user.
if (/\btaskkill\b/i.test(nsis + installedProcesses + setupOwnership) || /"(?:7za|git)\.exe"/i.test(installedProcesses)) {
  fail('Setup must only close application processes verified to belong to this installation.');
}
for (const snippet of ['QueryFullProcessImageNameW', 'StrCmp $8 $5 0 closeHandle', 'TerminateProcess(p r7']) {
  requireSnippet(installedProcesses, 'packaging/winui/InstalledProcesses.nsh', snippet);
}

const wxsSnippets = [
  'Name="SumaFile"',
  'InstallScope="perUser"',
  'SimpleFileWinUIFiles',
  'WixUI_FeatureTree',
  'MigrateFeatures="yes"',
  'SumaFile.exe',
  // The release identity; only the lifecycle smoke's build defines LifecycleSmoke and gets its own.
  'UpgradeCode = "8F3C1B6A-4D2E-4E91-9C77-2A6B5E1D0C44"',
  // A major upgrade installs into the remembered folder, and uninstall alone purges the four app-owned items there.
  'xmlns:util="http://schemas.microsoft.com/wix/UtilExtension"',
  'util:RemoveFolderEx',
  'NOT UPGRADINGPRODUCTCODE',
  'Name="InstallDir"',
  'SUMAFILE_PURGE_PLUGINS',
  'SUMAFILE_PURGE_DATA',
  'SumaFile-no-purge',
  'Name="plugins.log*"',
  'Name="plugin-approvals.json*"',
  // Removes the install folder once the purge emptied it; RemoveFolder never deletes a folder that holds anything.
  '<RemoveFolder Id="PurgeEmptyInstallDir" Property="SUMAFILE_PURGE_FILES" On="uninstall" />',
];

for (const snippet of wxsSnippets) {
  requireSnippet(wxs, 'packaging/winui/Product.wxs', snippet);
}

// The purge names the app-owned folders, never the install folder itself, which a custom install may share with
// the user's other files.
const removeFolderExElements = wxs.match(/<util:RemoveFolderEx\s[^>]*>/g) ?? [];
for (const element of removeFolderExElements) {
  if (element.includes('Property="SUMAFILE_PURGE_SOURCE"')) {
    fail('packaging/winui/Product.wxs must not purge Property="SUMAFILE_PURGE_SOURCE" with util:RemoveFolderEx; that is the whole install folder.');
  } else if (!/Property="SUMAFILE_PURGE_(PLUGINS|DATA)"/.test(element)) {
    fail(`packaging/winui/Product.wxs util:RemoveFolderEx may only purge SUMAFILE_PURGE_PLUGINS or SUMAFILE_PURGE_DATA: ${element}`);
  }
}

// Both installer smokes check that the media process arrived beside the service.
for (const [name, source] of [
  ['scripts/smoke-winui-msi.ps1', readText('scripts/smoke-winui-msi.ps1')],
  ['scripts/smoke-winui-nsis.ps1', readText('scripts/smoke-winui-nsis.ps1')],
]) {
  requireSnippet(source, name, 'sumafile-media.exe');
  requireSnippet(source, name, 'sumafile-video.exe');
}

// The production generation, package and process tests must name the same files.
const runtimePath = 'src-winui/SimpleFile.Core/BackgroundRuntime.files';
const runtimeFiles = readText(runtimePath).trimEnd().split(/\r?\n/u);
const requiredRuntime = [
  ...['SumaFile', 'SumaFile.Supervisor'].flatMap(name =>
    ['.exe', '.dll', '.deps.json', '.runtimeconfig.json'].map(extension => name + extension)),
  'simplefile-service.exe', 'sumafile-engine.exe', 'SimpleFile.Ipc.dll', 'SimpleFile.Core.dll',
  'SimpleFile.PluginHost.dll', 'SimpleFile.PluginSdk.dll', 'resources.pri',
  'App.xbf', 'MainWindow.xbf', 'BackgroundTransferWindow.xbf',
];
for (const name of requiredRuntime) if (!runtimeFiles.includes(name)) fail(runtimePath + ' is missing ' + name);
if (new Set(runtimeFiles.map(name => name.toLowerCase())).size !== runtimeFiles.length ||
    runtimeFiles.some(name => !/^[a-z0-9][a-z0-9._-]*\.(exe|dll|json|xbf|pri)$/iu.test(name))) {
  fail('Invalid or repeated transfer runtime file.');
}
for (const file of ['scripts/verify-winui-packages.ps1', 'scripts/test-background-transfers.ps1']) {
  requireSnippet(readText(file), file, 'Get-TransferRuntimeFiles');
}
const coreProject = 'src-winui/SimpleFile.Core/SimpleFile.Core.csproj';
requireSnippet(readText(coreProject), coreProject, 'EmbeddedResource Include="BackgroundRuntime.files"');

const buildSnippets = [
  'simplefile-service',
  // Built, copied beside the service, required in the payload, and stopped before files are replaced.
  '"-p", "sumafile-media"',
  '"sumafile-media.exe"',
  // The video process gets everything the media process gets.
  '"-p", "sumafile-video"',
  '"sumafile-video.exe"',
  'LICENSE-oculante.txt',
  'scripts/write-third-party-notices.mjs',
  'LICENSE.txt',
  'THIRD-PARTY-NOTICES.txt',
  'THIRD-PARTY.json',
  'dotnet publish',
  'Invoke-Native node @("scripts/check-winui-packaging.mjs")',
  'SumaFile.exe',
  'x64-winui-portable.zip',
  'x64-winui-setup.exe',
  'x64-winui.msi',
  'latest-winui.json',
  'Get-TransferRuntimeFiles',
  // The absence check for 1.0.4's tools\7zip; stagingSnippets police the plugin folder's file list.
  'tools\\7zip',
  'scripts/prepare-plugins.mjs',
  '"--configuration", "Release"',
  '"--verify", $Destination',
  // The release pipeline stages the C# tests' fixtures (the Hello plugin, the SFTP test server) before check:winui.
  'build-fixture-plugin.ps1',
  'Assert-BundledPlugins',
  // The payload carries no app-owned plugin files (a user plugin, plugin data, approvals, the plugin log).
  'Get-AppOwnedPluginItems',
  // The MSI is built by scripts/lib/wix-msi.ps1, which the lifecycle smoke shares.
  'WixUtilExtension',
  'New-WinUIMsi',
];

for (const snippet of buildSnippets) {
  requireSnippet(buildScript, 'scripts/build-winui-release.ps1', snippet);
}

// Both release workflows rely on this group. The manual build can turn off all three together.
const basicSmoke = buildScript.match(/^if \(-not \$SkipSmoke\) \{[\s\S]*?^\}/m)?.[0] ?? '';
const smokeScripts = ['startup', 'file-ops', 'msi'].map(name => `smoke-winui-${name}.ps1`);
const calls = buildScript.replace(/^\s*#.*$/gm, '').match(/\bsmoke-winui-(?:startup|file-ops|msi)\.ps1\b|\bsmoke:winui(?:-file-ops|-msi)?(?![\w:-])/gi) ?? [];
if (calls.length !== smokeScripts.length || smokeScripts.some(script => !calls.includes(script) || !basicSmoke.includes(script))) {
  fail('scripts/build-winui-release.ps1 must run startup, packaged file operations and MSI smoke once each inside the -SkipSmoke guard.');
}

// BackendSessionTests starts a real service. Testing before the Cargo
// build silently skipped those tests on a clean checkout and picked up a
// stale protocol on incremental builds. Pin the same file we package.
const serviceSteps = [
  '$serviceExe = Build-ServiceExecutable',
  '$env:SIMPLEFILE_SERVICE_PATH = $serviceExe',
  'Invoke-Native node @("scripts/check-winui.mjs")',
  '$env:SIMPLEFILE_SERVICE_PATH = $previousServicePath',
  'New-WinUIPayload -PublishDir $publishDir -ServiceExe $serviceExe',
].map(step => buildScript.indexOf(step));
if (serviceSteps.some((position, i) => position < 0 || (i > 0 && position <= serviceSteps[i - 1]))) {
  fail('Build the release service before check:winui and test the exact executable staged in the payload.');
}

const wixMsiSnippets = [
  'function Resolve-WixBin',
  'function New-WinUIMsi',
  '-ext',
  'WixUtilExtension',
  '-sice:ICE03',
  '-sice:ICE38',
  '-sice:ICE64',
  '-sice:ICE91',
];

const wixMsi = readText('scripts/lib/wix-msi.ps1');
for (const snippet of wixMsiSnippets) {
  requireSnippet(wixMsi, 'scripts/lib/wix-msi.ps1', snippet);
}

const npmSnippets = [
  '"build:winui:release"',
  '"smoke:winui"',
  '"smoke:winui-file-ops"',
  '"smoke:winui-msi"',
  '"smoke:winui-installer"',
  '"smoke:winui-upgrade"',
  '"smoke:winui-upgrade:required"',
  '"smoke:winui-msi-lifecycle"',
  '"release:build"',
  '"dev:winui"',
  '"build:plugins"',
  '"check:plugin-archives": "node scripts/check-plugin-archives.mjs"',
];

for (const snippet of npmSnippets) {
  requireSnippet(packageJson, 'package.json', snippet);
}

const releaseBuildCommand = 'scripts\\build-winui-release.cmd';
const expectedReleaseAliases = {
  build: releaseBuildCommand,
  'build:winui:release': releaseBuildCommand,
  'release:build': releaseBuildCommand,
  'release:local': 'npm run check:release && npm run release:build',
  'check:winui': 'node scripts/check-winui.mjs',
  'check:window-architecture': 'node scripts/check-winui.mjs --architecture-only',
};

for (const [name, expectedCommand] of Object.entries(expectedReleaseAliases)) {
  if (packageScripts[name] !== expectedCommand) {
    fail(`package.json script ${name} must be "${expectedCommand}".`);
  }
}

if (Object.hasOwn(packageScripts, 'release:winui')) {
  fail('package.json should not keep the redundant release:winui alias; use release:build.');
}



requireSnippet(appCsproj, 'SimpleFile.App.csproj', 'CopyWindowsAppSdkMergedPri');
requireSnippet(appCsproj, 'SimpleFile.App.csproj', 'PublishUnpackagedXamlPayload');
requireSnippet(appCsproj, 'SimpleFile.App.csproj', '<ApplicationIcon>..\\..\\packaging\\winui\\icon.ico</ApplicationIcon>');
requireSnippet(appCsproj, 'SimpleFile.App.csproj', '<AssemblyName>SumaFile</AssemblyName>');
requireSnippet(appCsproj, 'SimpleFile.App.csproj', 'SumaFile.png');
requireSnippet(appCsproj, 'SimpleFile.App.csproj', 'SumaFile.ico');
requireSnippet(appCsproj, 'SimpleFile.App.csproj', 'CopyBundledPlugins');
for (const ui of ['TextInspector', 'FileMix', 'IntelligentAutoTagger']) {
  requireSnippet(appCsproj, 'SimpleFile.App.csproj', 'SumaFile.' + ui + '.sfplugin');
}
if (/<ProjectReference[^>]+[\\/]plugins[\\/]/i.test(appCsproj)) fail('Product plugins must come from the pinned set.');
const pin = JSON.parse(readText('plugins.lock.json'));
for (const configuration of ['Debug', 'Release']) archivePin(configuration, pin);
for (const field of ['commit', 'sdkCommit']) {
  if (!/^[0-9a-f]{40}$/.test(pin[field])) fail('Expected a full revision for ' + field);
}
for (const id of ['git', 'remote', 'sevenzip', 'filemix', 'textinspector', 'intelligentautotagger']) {
  if (!pin.versions['com.sumafile.' + id]) fail('Missing plugin version for ' + id);
}
if (Object.keys(pin.versions).length !== 6) fail('Unexpected plugin in plugins.lock.json');

// The staging library is what polices the bundled plugin folder's contents.
const stagingSnippets = [
  'target\\plugin-stage',
  '7za.exe',
  '7za.dll',
  '7zxa.dll',
  'License.txt',
  'SUMAFILE_BUNDLE.md',
  'bundled.json',
  'com.sumafile.sevenzip',
  'sumafile-sevenzip-backend.exe',
  'com.sumafile.remote',
  'sumafile-remote-backend.exe',
  'SumaFile.Remote.dll',
  'SumaFile.Remote.Model.dll',
  'SumaFile.Remote.deps.json',
  'com.sumafile.git',
  'sumafile-git-backend.exe',
  'SumaFile.Git.dll',
  'SumaFile.Git.Model.dll',
  'SumaFile.Git.deps.json',
  'Assert-BundledPluginsFresh',
];

for (const snippet of stagingSnippets) {
  requireSnippet(pluginStaging, 'scripts/lib/plugin-staging.ps1', snippet);
}

const workflowSnippets = [
  ['ci.yml', ciYml, 'setup-dotnet'],
  ['ci.yml', ciYml, 'check:winui'],
  ['ci.yml', ciYml, 'simplefile-service'],
  ['ci.yml', ciYml, 'build-plugins.ps1'],
  ['ci.yml', ciYml, 'test-plugin-staging.ps1'],
  ['ci.yml', ciYml, 'check:winui-startup-budget'],
  ['release.yml', releaseYml, 'build-winui-release.ps1'],
  ['release.yml', releaseYml, 'latest-winui.json'],
  ['release.yml', releaseYml, 'SumaFile_*_x64-winui-portable.zip'],
  ['release.yml', releaseYml, 'x64-winui-portable.zip'],
  ['release.yml', releaseYml, 'RequireUpdaterSignature'],
  ['release.yml', releaseYml, 'SIMPLEFILE_UPDATER_PUBLIC_KEY'],
  ['release.yml', releaseYml, 'smoke:winui-upgrade:required'],
  ['release-build.yml', releaseBuildYml, 'dist/winui'],
  ['release-build.yml', releaseBuildYml, 'SumaFile_*_x64-winui-portable.zip'],
  ['release-build.yml', releaseBuildYml, 'build-winui-release.ps1'],
  ['release-build.yml', releaseBuildYml, 'smoke:winui-upgrade'],
  ['installer-smoke.yml', installerSmokeYml, 'smoke:winui'],
  ['installer-smoke.yml', installerSmokeYml, 'smoke:winui-file-ops'],
  ['installer-smoke.yml', installerSmokeYml, 'SumaFile_*_x64-winui-portable.zip'],
  ['installer-smoke.yml', installerSmokeYml, 'smoke:winui-upgrade'],
  ['installer-smoke.yml', installerSmokeYml, 'smoke:winui-msi-lifecycle'],
  ['release-build.yml', releaseBuildYml, 'smoke:winui-msi-lifecycle'],
  ['release.yml', releaseYml, 'smoke:winui-msi-lifecycle'],
];

for (const [file, source, snippet] of workflowSnippets) {
  requireSnippet(source, file, snippet);
}

// Plugin files live in the installation folder (phase 4). The smokes that launch the app point the plugin log at
// their disposable folder, so nothing is written into the payload or the Debug output.
const pluginLogSmokes = [
  'scripts/smoke-winui-startup.ps1',
  'scripts/smoke-winui-ui.ps1',
  'scripts/smoke-winui-msi.ps1',
];

for (const smoke of pluginLogSmokes) {
  requireSnippet(readText(smoke), smoke, 'SUMAFILE_PLUGIN_LOG_PATH');
}

// The installer smokes install only into a disposable folder and never touch another install: they refuse while
// SumaFile runs or a per-user install exists, snapshot the default install folder, and launch only their own copy
// with the plugin overrides removed. None may fall back to the default install folder's executable.
const installerSmokes = [
  'scripts/smoke-winui-nsis.ps1',
  'scripts/smoke-winui-msi-lifecycle.ps1',
  'scripts/smoke-winui-upgrade.ps1',
];
const installerSmokeSnippets = [
  'Get-SumaFileUninstallEntries -Scope CurrentUser',
  'Assert-NoSumaFileProcess',
  'Get-FolderSnapshot',
  'Start-InstalledSumaFile',
];
const forbiddenInstallerSmokeSnippets = ['Programs\\SumaFile-WinUI\\SumaFile.exe'];

for (const smoke of installerSmokes) {
  const source = readText(smoke);
  for (const snippet of installerSmokeSnippets) {
    requireSnippet(source, smoke, snippet);
  }
  const normalized = source.replace(/\\\\|\//g, '\\').toLowerCase();
  for (const snippet of forbiddenInstallerSmokeSnippets) {
    if (normalized.includes(snippet.toLowerCase())) {
      fail(`${smoke} must not launch ${snippet}; installer smokes run only the copy they installed.`);
    }
  }
}

// No script reads or writes the pre-release plugin locations under %LOCALAPPDATA%\SumaFile again. Escaped
// backslashes and forward slashes count too. Only this file names them; the staging library and its test build
// these paths from segments.
const forbiddenScriptSnippets = [
  'SumaFile\\plugins.log',
  'SumaFile\\plugins-data',
  'SumaFile\\plugin-approvals.json',
];
const forbiddenScanExtensions = new Set(['.ps1', '.mjs', '.js']);
const selfPath = path.join('scripts', 'check-winui-packaging.mjs');

function scriptFiles(relativeDir) {
  const files = [];
  for (const entry of fs.readdirSync(path.join(repoRoot, relativeDir), { withFileTypes: true })) {
    const relative = path.join(relativeDir, entry.name);
    if (entry.isDirectory()) {
      if (entry.name !== 'node_modules') files.push(...scriptFiles(relative));
    } else if (forbiddenScanExtensions.has(path.extname(entry.name).toLowerCase())) {
      files.push(relative);
    }
  }
  return files;
}

for (const file of scriptFiles('scripts')) {
  if (file === selfPath) continue;
  const normalized = fs.readFileSync(path.join(repoRoot, file), 'utf8').replace(/\\\\|\//g, '\\');
  for (const snippet of forbiddenScriptSnippets) {
    if (normalized.toLowerCase().includes(snippet.toLowerCase())) {
      fail(`${file.split(path.sep).join('/')} must not reference the pre-release plugin location ${snippet}; plugin files live in the installation folder.`);
    }
  }
}

// Spec §12: plugin crates and the shared leaf crate they use never depend on the
// host crates. Later plugin crates join this list.
const pluginCrateManifests = [
  'crates/sumafile-transfer/Cargo.toml',
  'crates/sumafile-plugin/Cargo.toml',
];

for (const manifest of pluginCrateManifests) {
  const source = readText(manifest);
  if (source.includes('simplefile-core') || source.includes('simplefile-service')) {
    fail(`${manifest} must not depend on simplefile-core or simplefile-service (spec §12)`);
  }
}

// Phase 5: the plugin helper crate and the IPC crate it depends on are packaged together as a dry run
// (`npm run pack:crates`, and the Rust quality gate in CI). scripts/tests/plugin-crates-package.test.mjs checks the
// metadata in detail; this keeps the package readable on crates.io and the path dependency packageable.
for (const crate of ['simplefile-ipc', 'sumafile-plugin']) {
  const manifest = `crates/${crate}/Cargo.toml`;
  const source = readText(manifest);
  for (const snippet of ['readme = "README.md"', 'license = "MIT"', 'rust-version = "', 'keywords = [', 'categories = [']) {
    requireSnippet(source, manifest, snippet);
  }
}
if (!/^simplefile-ipc = \{ path = "\.\.\/simplefile-ipc", version = "[^"]+" \}/m.test(readText('crates/sumafile-plugin/Cargo.toml'))) {
  fail('crates/sumafile-plugin/Cargo.toml must give its simplefile-ipc path dependency a version, which cargo package needs.');
}
if (!/^cargo package\b.*-p simplefile-ipc -p sumafile-plugin/.test(packageScripts['pack:crates'] ?? '')) {
  fail('package.json must define pack:crates as a cargo package dry run of simplefile-ipc and sumafile-plugin.');
}

// Phase 5: the SDK packs as SumaFile.PluginSdk with its XML documentation and README (`npm run pack:sdk`, and the
// WinUI host job in CI). PluginSdkPackageTests checks the metadata against PluginSdk.Version; this keeps the package
// and the dry run wired. The id and version apply only while packing, so no referencing project's lock file changes.
const sdkProject = 'src-winui/SimpleFile.PluginSdk/SimpleFile.PluginSdk.csproj';
const sdkCsproj = readText(sdkProject);
for (const snippet of [
  '<GenerateDocumentationFile>true</GenerateDocumentationFile>',
  '<IsPackable>true</IsPackable>',
  `<PackageId Condition="'$(_IsPacking)' == 'true'">SumaFile.PluginSdk</PackageId>`,
  `<PackageVersion Condition="'$(_IsPacking)' == 'true'">`,
  '<PackageLicenseExpression>MIT</PackageLicenseExpression>',
  '<RepositoryUrl>https://github.com/conniecombs/SumaFile</RepositoryUrl>',
  '<PackageReadmeFile>README.md</PackageReadmeFile>',
  '<None Include="README.md" Pack="true" PackagePath="\\" />',
  '<Authors>',
  '<Description>',
]) {
  requireSnippet(sdkCsproj, sdkProject, snippet);
}
if (!fs.existsSync(path.join(repoRoot, 'src-winui/SimpleFile.PluginSdk/README.md'))) {
  fail('missing src-winui/SimpleFile.PluginSdk/README.md, the package README.');
}
if (packageScripts['pack:sdk'] !== 'dotnet pack src-winui/SimpleFile.PluginSdk -c Release -o target/packages') {
  fail('package.json must define pack:sdk as "dotnet pack src-winui/SimpleFile.PluginSdk -c Release -o target/packages".');
}
requireSnippet(ciYml, 'ci.yml', 'npm run pack:sdk');
if (/nuget push/i.test(packageJson) || /nuget push/i.test(ciYml)) {
  fail('Nothing is published: package.json and ci.yml must not run dotnet nuget push.');
}

if (packageJson.includes('build:tauri') || packageJson.includes('smoke:release')) {
  fail('package.json still exposes retired Tauri package scripts.');
}

if (!process.exitCode) {
  console.log('WinUI packaging surface is wired.');
}
