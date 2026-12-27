import assert from 'node:assert/strict';
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { checkoutPlugins, root } from '../lib/plugin-inputs.mjs';

// docs/INTEGRITY_RULES.md lists what SumaFile must never do to a user's files, and for each rule the tests that
// hold it. This holds the list to the tests: a test that is renamed, removed or switched off fails here until the
// rule names what holds it now. The tests themselves run in CI's Rust and WinUI jobs; this runs with the repo checks.
let plugins;
function resolveFile(relative) {
  if (relative.startsWith('plugins/')) plugins ??= checkoutPlugins();
  return path.join(relative.startsWith('plugins/') ? plugins : root, relative);
}
// Windows checks text files out with CRLF line endings; the patterns below are written with \n.
const read = relative => readFileSync(resolveFile(relative), 'utf8').replace(/\r\n/gu, '\n');
const rulesFile = 'docs/INTEGRITY_RULES.md';

// A rule: "## 3. A move never destroys the only copy of a file", some text, and "Held by:" with one line for each
// file: "- `path` — `test`, `test`", or "- UI smoke — `scenario`".
function rules() {
  const text = read(rulesFile);
  const sections = text.split(/^## /mu).slice(1);
  return sections.filter(section => /^\d+\. /u.test(section)).map(section => {
    const [heading, ...body] = section.split('\n');
    const [, number, title] = heading.match(/^(\d+)\. (.+)$/u);
    const held = body.join('\n').split(/^Held by:$/mu)[1] ?? '';
    const tests = [];
    for (const line of held.split('\n').filter(line => line.startsWith('- '))) {
      const names = [...line.matchAll(/`([^`]+)`/gu)].map(match => match[1]);
      if (line.startsWith('- UI smoke — ')) {
        for (const scenario of names) tests.push({ kind: 'smoke', name: scenario });
      } else {
        const [file, ...inFile] = names;
        assert.ok(line.startsWith(`- \`${file}\` — `), `rule ${number}: a line names a file and then its tests: ${line}`);
        for (const name of inFile) tests.push({ kind: file.endsWith('.cs') ? 'csharp' : 'rust', file, name });
      }
    }
    return { number: Number(number), title, text: body.join('\n'), tests };
  });
}

// The lines just above a test's declaration: its attributes.
function above(source, at, lines) {
  return source.slice(0, at).split('\n').slice(-lines - 1).join('\n');
}

test('every rule is numbered, describes its protection and references active host tests or plugins', () => {
  const all = rules();
  assert.ok(all.length >= 10, `${all.length} rules`);
  assert.deepEqual(all.map(rule => rule.number), all.map((_, index) => index + 1), 'numbered from 1, in order');
  const smoke = readdirSync(path.join(root, 'src-winui/SimpleFile.App/UiSmoke'))
    .filter(name => /^UiSmokeDriver(?:\..+)?\.cs$/u.test(name))
    .map(name => read(`src-winui/SimpleFile.App/UiSmoke/${name}`))
    .join('\n');
  const verification = read('docs/development/WINUI_RUNTIME_VERIFICATION.md');

  for (const rule of all) {
    const where = `rule ${rule.number} (${rule.title})`;
    assert.ok(rule.text.trim().length > 80, `${where} says what it protects and how`);
    const automated = rule.tests.filter(held => held.kind !== 'smoke');
    assert.ok(automated.length >= 1, `${where} is held by at least one Rust or C# test`);
    const names = rule.tests.map(held => `${held.file ?? 'smoke'}:${held.name}`);
    assert.deepEqual(names, [...new Set(names)], `${where} names no test twice`);

    for (const held of rule.tests) {
      if (held.kind === 'smoke') {
        assert.ok(smoke.includes(`scenario = "${held.name}"`), `${where}: the UI smoke has the scenario ${held.name}`);
        assert.ok(verification.includes(`\`${held.name}\``), `${where}: ${held.name} is described in WINUI_RUNTIME_VERIFICATION.md`);
        continue;
      }
      if (!isPluginTest(held)) assertTestRuns(held, where);
    }
  }
});

// The pinned checkout is required for the full suite. Keep this test separate
// so a missing checkout cannot prevent verification of the remaining host rules.
const isPluginTest = held => held.file?.startsWith('plugins/');
test('pinned plugin sources contain the integrity tests listed for them', () => {
  for (const rule of rules()) {
    for (const held of rule.tests.filter(isPluginTest)) {
      assertTestRuns(held, `rule ${rule.number} (${rule.title})`);
    }
  }
});

function assertTestRuns(held, where) {
  assert.ok(existsSync(resolveFile(held.file)), `${where}: ${held.file} is there`);
  const source = read(held.file);
  if (held.kind === 'rust') {
    const at = source.search(new RegExp(`^\\s*(?:async )?fn ${held.name}\\(\\)`, 'mu'));
    assert.ok(at >= 0, `${where}: ${held.file} has the test ${held.name}`);
    // What stands between the end of the item before and this declaration: the test's own attributes.
    const attributes = above(source, at, 6).split(/^\s*\}\s*$/mu).at(-1);
    assert.match(attributes, /^\s*#\[(?:test|tokio::test(?:\([^)\n]*\))?)\]\s*$/mu, `${where}: ${held.name} is a test`);
    assert.doesNotMatch(attributes, /#\[ignore/u, `${where}: ${held.name} is not switched off`);
  } else {
    const at = source.search(new RegExp(`^\\s*public (?:async Task|void) ${held.name}\\(`, 'mu'));
    assert.ok(at >= 0, `${where}: ${held.file} has the test ${held.name}`);
    // As for Rust: what stands between the end of the member before and this declaration. A theory has a
    // line for each of its cases there, so a fixed few lines above is not enough.
    const attributes = above(source, at, 40).split(/^\s*\}\s*$/mu).at(-1);
    assert.match(attributes, /\[(?:Fact|Theory)[\](]/u, `${where}: ${held.name} is a test`);
    assert.doesNotMatch(attributes, /Skip\s*=/u, `${where}: ${held.name} is not switched off`);
  }
}

test('each promise a rule makes is held by the test named for it', () => {
  // A sentence of a rule, and the test that holds it: the rule's own Held-by list must name that test, so that the
  // check above makes sure the test is there and runs.
  const safety = 'crates/simplefile-service/src/progress/safety.rs';
  const promises = [
    [4, 'A refusal by an available bin stops the replacement.', safety, 'a_refused_recycle_retains_both_originals'],
    [4, 'A competing file that takes the name is kept.', safety, 'a_name_taken_meanwhile_leaves_the_original_in_the_bin_and_says_so'],
  ];
  const all = rules();
  for (const [number, sentence, file, name] of promises) {
    const rule = all.find(candidate => candidate.number === number);
    assert.ok(rule, `rule ${number}`);
    assert.ok(rule.text.includes(sentence), `rule ${number} says: ${sentence}`);
    assert.ok(rule.tests.some(held => held.file === file && held.name === name), `rule ${number} names ${name} for: ${sentence}`);
  }
});

test('the rules are reached from the README and the transfer reference, and link to headings that exist', () => {
  assert.match(read('README.md'), /\(docs\/INTEGRITY_RULES\.md\)/u);
  assert.match(read('docs/TRANSFER_TUNING.md'), /\(INTEGRITY_RULES\.md\)/u);
  const text = read(rulesFile);
  const anchorsOf = file => new Set([...read(file).matchAll(/^#{1,6} (.+)$/gmu)].map(([, heading]) => heading
    .toLowerCase().replace(/[^\p{L}\p{N} _-]/gu, '').trim().replaceAll(' ', '-')));
  for (const [, file, anchor] of text.matchAll(/\]\(([A-Z_]+\.md)#([^)]+)\)/gu)) {
    assert.ok(anchorsOf(`docs/${file}`).has(anchor), `docs/${file} has the heading #${anchor}`);
  }
});

test('the check notices a rule whose test is gone', () => {
  // The parser reads what the check goes by: were it to find no tests, every rule would pass.
  const all = rules();
  const total = all.reduce((sum, rule) => sum + rule.tests.length, 0);
  assert.ok(total >= 30, `${total} tests are named by the rules`);
  assert.ok(all.every(rule => rule.tests.length >= 1));
  assert.ok(all.some(rule => rule.tests.some(held => held.kind === 'csharp')), 'a C# test is among them');
  assert.ok(all.some(rule => rule.tests.some(held => held.kind === 'smoke')), 'a smoke scenario is among them');
});
