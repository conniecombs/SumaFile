import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';

const skipped = new Set(['.git', '.vs', 'bin', 'obj', 'artifacts', 'generated', 'node_modules', 'target', 'dist', 'test-results']);
const winUI = /^(?:Microsoft\.(?:WindowsAppSDK|UI|WinUI)|Windows\.UI\.Xaml|CommunityToolkit\.WinUI|WinUIEx|SimpleFile\.App)(?:\.|,|$)/i;

function* projects(directory) {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name);
    if (entry.isDirectory() && !skipped.has(entry.name.toLowerCase())) yield* projects(path);
    else if (entry.isFile() && /\.(?:cs|fs|vb)proj$/i.test(entry.name)) yield path;
  }
}

// Include the nearest shared build files, as well as the project itself.
function* projectInputs(root, project) {
  yield project;
  for (const name of ['Directory.Build.props', 'Directory.Build.targets']) {
    for (let dir = dirname(project); ; dir = dirname(dir)) {
      const path = join(dir, name);
      if (existsSync(path)) {
        yield path;
        break;
      }
      if (dir === root || dir === dirname(dir)) break;
    }
  }
}

// Static check of declared edges across all configurations. Build-only references
// (ReferenceOutputAssembly=false) still participate in the MSBuild graph.
function dependencies(root, project) {
  const references = new Set();
  const ui = new Set();
  if (/^SimpleFile\.App\.csproj$/i.test(basename(project))) ui.add('SimpleFile.App');
  for (const input of projectInputs(root, project)) {
    const xml = readFileSync(input, 'utf8').replace(/<!--[\s\S]*?-->/g, '');
    if (/<UseWinUI\b[^>]*>\s*true\s*<\/UseWinUI>/i.test(xml)) ui.add('UseWinUI');
    const items = /<(ProjectReference|PackageReference|FrameworkReference|Reference|Using)\b(?:[^"'>]|"[^"]*"|'[^']*')*>/gi;
    for (const [tag, kind] of xml.matchAll(items)) {
      const include = /\sInclude\s*=\s*(["'])(.*?)\1/is.exec(tag)?.[2];
      if (!include) continue;
      for (const value of include.split(';').map(part => part.trim()).filter(Boolean)) {
        if (kind.toLowerCase() === 'projectreference') {
          const path = value.replaceAll('\\', '/')
            .replace(/\$\(MSBuildThisFileDirectory\)/gi, () => dirname(input) + sep)
            .replace(/\$\(MSBuildProjectDirectory\)/gi, () => dirname(project));
          references.add(resolve(dirname(project), path));
        } else {
          const name = basename(value.replaceAll('\\', '/'));
          if (winUI.test(name) || /^SumaFile(?:\.dll)?(?:,|$)/i.test(name)) ui.add(name);
        }
      }
    }
  }
  return { references, ui };
}

// NuGet can bring in the Windows App SDK through an unrelated package.
function lockedWinUI(project) {
  const lock = join(dirname(project), 'packages.lock.json');
  if (!existsSync(lock)) return [];
  const { dependencies } = JSON.parse(readFileSync(lock, 'utf8').replace(/^\uFEFF/, ''));
  return Object.values(dependencies).flatMap(target => Object.keys(target).filter(name => winUI.test(name)));
}

export function windowDependencyViolations(root) {
  root = resolve(root);
  const source = join(root, 'src-winui');
  const core = join(source, 'SimpleFile.Core', 'SimpleFile.Core.csproj');
  const display = path => relative(root, path).split(sep).join('/');
  const visited = new Set();
  const stack = [];
  const errors = [];
  function visit(project) {
    const cycle = stack.indexOf(project);
    if (cycle !== -1) {
      errors.push(`Project reference cycle: ${[...stack.slice(cycle), project].map(display).join(' -> ')}`);
      return;
    }
    if (visited.has(project)) return;
    const path = display(project);
    if (isAbsolute(path) || path.startsWith('../') || !statSync(project, { throwIfNoEntry: false })?.isFile()) {
      errors.push(`Unresolved project reference: ${[...stack, project].map(display).join(' -> ')}`);
      return;
    }
    visited.add(project);
    stack.push(project);
    const { references, ui } = dependencies(root, project);
    if (stack[0] === core) {
      for (const name of lockedWinUI(project)) ui.add(name);
      if (ui.size) errors.push(`WinUI dependency in Core: ${stack.map(display).join(' -> ')} (${[...ui].join(', ')})`);
    }
    for (const dependency of references) visit(dependency);
    stack.pop();
  }

  // Start at Core so shared dependencies are checked even if App also uses them.
  visit(core);
  for (const project of projects(source)) visit(project);
  return errors;
}

if (import.meta.main) {
  const errors = windowDependencyViolations(resolve(import.meta.dirname, '..'));
  if (errors.length) {
    for (const error of errors) console.error(error);
    process.exitCode = 1;
  } else {
    console.log('No project reference cycles or WinUI dependencies in Core.');
  }
}
