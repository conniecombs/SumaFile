import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// The conflict prompt keeps its choices in view. A dialog is 756 units tall at most, or as tall as its window, and
// cuts off what does not fit, from its end. As one stack the prompt lost "Do this for all remaining conflicts"
// first: with two versions of a picture (a thumbnail beside each card's text leaves the path less width and more
// lines), with long paths, and in any window under some 780 units. The dialog is WinUI code, so the UI smoke is
// where this is seen: it shows the prompt for a picture with long names in a short window.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the UI smoke shows the prompt in a short window and finds its choices above its buttons', () => {
  const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Polish.cs');
  const check = smoke.slice(smoke.indexOf('private async Task SmokeConflictPromptInAShortWindowAsync('));
  assert.ok(check.length > 0 && smoke.includes('await SmokeConflictPromptInAShortWindowAsync('), 'the check is there and is run');
  // Two versions of a picture, so that each card has its thumbnail, under long names.
  assert.match(check, /ThumbnailLoader = _prompts\.LoadConflictThumbnailAsync/u);
  assert.match(check, /ShownThumbnails == 2/u);
  // A window shorter than the prompt would like to be, and put back afterwards.
  assert.match(check, /AppWindow\.Resize\(/u);
  assert.match(check, /finally\s*\{[^}]*AppWindow\.Resize\(before\)/u);
  // The choices and the check box are measured against where the buttons begin.
  assert.match(check, /"ChoiceButtons"/u);
  assert.match(check, /"ApplyToAll"/u);
  assert.match(check, /"PrimaryButton"/u);
  assert.match(check, /it is cut off/u);
  // A picture of it, kept with the polish screenshots of a passing run.
  assert.match(check, /conflict-short-polish\.png/u);
  // And with all five choices once More rules… is pressed, again once the prompt is set up anew and reused.
  const method = check.slice(0, check.indexOf('private static void SmokeInvoke('));
  assert.match(method, /"MoreRules"/u);
  assert.match(method, /Items\.Count == 5/u);
  assert.match(method, /with all five choices/u);
  assert.ok((method.match(/SetConflict\(/gu) ?? []).length >= 2, 'the prompt is set up again, as a reused one is');
  assert.match(method, /conflict-short-expanded-polish\.png/u);
  assert.match(read('docs/development/WINUI_RUNTIME_VERIFICATION.md'), /all five/u);
});
