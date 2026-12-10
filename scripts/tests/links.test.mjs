// Links in the app: source pins for SimpleFile.App code, which is not compiled on Linux.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const app = 'src-winui/SimpleFile.App';
const read = (path) => readFileSync(path, 'utf8');
const method = (source, declaration) => {
  const at = source.indexOf(declaration);
  assert.ok(at >= 0, `missing ${declaration}`);
  const indent = source.slice(source.lastIndexOf('\n', at) + 1, at).match(/^\s*/u)[0];
  const end = source.indexOf(`\n${indent}}`, at);
  assert.ok(end > at, `no end of ${declaration}`);
  return source.slice(at, end);
};

test('a row whose link changes is drawn again', () => {
  const chrome = read(`${app}/MainWindow.Chrome.cs`);
  const same = chrome.slice(chrome.indexOf('private static bool SameFileRow('), chrome.indexOf('private static bool SameDriveRow('));
  for (const property of ['LinkKind', 'LinkState', 'LinkText', 'LinkBadge']) {
    assert.match(same, new RegExp(`left\\.${property} == right\\.${property}`, 'u'), `SameFileRow compares ${property}`);
  }
});

test('a row carries its link and shows it in the Link column', () => {
  const rows = read(`${app}/ExplorerRows.cs`);
  const from = method(rows, 'public static FileRow From(');
  assert.match(from, /LinkKind = entry\.LinkKind/u);
  assert.match(from, /LinkState = entry\.LinkState/u);
  assert.match(from, /LinkText = LinkPresentation\.ColumnText\(entry\)/u);
  assert.match(from, /LinkBadge = LinkPresentation\.BadgeGlyph\(entry\)/u);
  assert.match(rows, /"symlink" => LinkText/u);
});

test('every layout puts the link badge over its icon', () => {
  const view = read(`${app}/FileRowView.xaml.cs`);
  const icons = view.match(/_iconImage = CreateIcon\(iconSize\);/gu) ?? [];
  const badges = view.match(/AddLinkBadge\(/gu) ?? [];
  assert.ok(icons.length >= 5, `${icons.length} icons`);
  assert.equal(badges.length, icons.length + 1, 'one badge per icon, and its definition');
  assert.match(method(view, 'private void ApplyRow()'), /ApplyLinkBadge\(Row\)/u);
});
