import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import test from 'node:test';
import { windowDependencyViolations } from '../check-window-dependencies.mjs';

const core = 'src-winui/SimpleFile.Core/SimpleFile.Core.csproj';
const app = 'src-winui/SimpleFile.App/SimpleFile.App.csproj';
const project = items => `<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>${items}</ItemGroup></Project>`;
const reference = path => `<ProjectReference Include="${path}" />`;

function check(t, files) {
  const root = mkdtempSync(join(tmpdir(), 'sumafile-dependencies-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  for (const [name, text] of Object.entries({ [core]: project(''), ...files })) {
    const path = join(root, name);
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(path, text);
  }
  return windowDependencyViolations(root);
}

test('WinUI is allowed in App and a shared dependency is not a cycle', t => {
  const shared = reference('../Shared/Shared.csproj');
  assert.deepEqual(check(t, {
    [app]: project(`<PackageReference Include="Microsoft.WindowsAppSDK" />${shared}
      <ProjectReference Include="..\\SimpleFile.Core\\SimpleFile.Core.csproj" />`),
    [core]: project(`${shared}<PackageReference Include="CommunityToolkit.Mvvm" />
      <!-- <PackageReference Include="Microsoft.UI.Xaml" /><ProjectReference Include="missing.csproj"/> -->`),
    'src-winui/Shared/Shared.csproj': '<Project><PropertyGroup><UseWinUI>false</UseWinUI></PropertyGroup></Project>',
    'src-winui/Shared/obj/Generated.csproj': project(reference('Generated.csproj')),
    'src-winui/Shared/Generated/Bad.csproj': project(reference('missing.csproj')),
    'src-winui/bin/Bad.csproj': project(reference('missing.csproj')),
  }), []);
});

test('cycles include build-only references and projects outside src-winui', t => {
  const plugin = 'plugins/Panel/Panel.csproj';
  assert.deepEqual(check(t, {
    [app]: project(`<ProjectReference ReferenceOutputAssembly="false"
        Include = '..\\..\\plugins\\Panel\\Panel.csproj' />`),
    [plugin]: project(reference('../../' + app)),
  }), [`Project reference cycle: ${app} -> ${plugin} -> ${app}`]);
});

test('disconnected self-references and missing projects fail the check', t => {
  const path = 'src-winui/Tools/Tool.csproj';
  assert.deepEqual(check(t, {
    [path]: project(reference('Tool.csproj;Missing.csproj')),
  }), [
    `Project reference cycle: ${path} -> ${path}`,
    `Unresolved project reference: ${path} -> src-winui/Tools/Missing.csproj`,
  ]);
});

test('Core rejects WinUI packages, assembly references, global imports and inherited build settings', t => {
  const errors = check(t, {
    [core]: project(`<PackageReference Version="2" Include="Microsoft.WindowsAppSDK" />
      <Reference Include="Microsoft.UI.Xaml, Version=2.0.0.0" />
      <Reference Include="..\\lib\\Microsoft.WinUI.dll" />
      <Using Include="Microsoft.UI.Dispatching" />`),
    'src-winui/Directory.Build.props': '<Project><PropertyGroup><UseWinUI>True</UseWinUI></PropertyGroup></Project>',
  });
  assert.deepEqual(errors, [
    `WinUI dependency in Core: ${core} (Microsoft.WindowsAppSDK, Microsoft.UI.Xaml, Version=2.0.0.0, Microsoft.WinUI.dll, Microsoft.UI.Dispatching, UseWinUI)`,
  ]);
});

test('Core also rejects WinUI through a helper project and its NuGet dependency graph', t => {
  const helper = 'helpers/Helper.csproj';
  assert.deepEqual(check(t, {
    [core]: project(reference('$(MSBuildThisFileDirectory)../../' + helper)),
    [helper]: project('<PackageReference Include="Widgets" />'),
    'helpers/packages.lock.json': JSON.stringify({ dependencies: {
      'net10.0-windows': { 'Microsoft.WindowsAppSDK.WinUI': { type: 'Transitive' } },
    } }),
  }), [`WinUI dependency in Core: ${core} -> ${helper} (Microsoft.WindowsAppSDK.WinUI)`]);
});

test('the App project itself is off limits to Core', t => {
  assert.deepEqual(check(t, {
    [core]: project(reference('../SimpleFile.App/SimpleFile.App.csproj')),
    [app]: project(''),
  }), [`WinUI dependency in Core: ${core} -> ${app} (SimpleFile.App)`]);
});

test('current projects have no cycles and Core stays free of WinUI', () => {
  assert.deepEqual(windowDependencyViolations(resolve(import.meta.dirname, '../..')), []);
});
