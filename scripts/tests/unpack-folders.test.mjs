import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// "Unpack folder here" for several folders asks a question when names collide. The dialog is WinUI code, so the UI
// smoke is where it runs for real: it is shown, its answers and their names are checked, Unpack is pressed, and the
// folders are unpacked, undone and redone through the real file service.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the UI smoke answers the question in the real dialog and unpacks through the file service', () => {
  const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.cs');
  assert.match(smoke, /CheckpointAsync\("unpack-folders"\)/u);
  assert.match(smoke, /SmokeUnpackFoldersAsync\(/u);

  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.UnpackFolders.cs');
  assert.match(scenario, /scenario = "unpack-folders"/u);
  assert.match(scenario, /UnpackFoldersAsync\(/u, 'the workspace method the menu entry uses');
  assert.match(scenario, /AskAboutUnpackCollisionsAsync\(/u, "the window's own question");
  assert.match(scenario, /SmokeOpenDialogAsync\(/u);
  assert.match(scenario, /AutomationProperties\.GetName\(/u, 'each answer has a name a screen reader reads');
  assert.match(scenario, /PrimaryButton/u);
  assert.match(scenario, /SmokeInvoke\(/u);
  assert.match(scenario, /Undo\.UndoAsync\(/u);
  assert.match(scenario, /Undo\.RedoAsync\(/u);
  assert.match(scenario, /SmokeCaptureAsync\(/u, 'a picture of the dialog for the report');
});

test('the scenario is in the list of what the smoke runs', () => {
  assert.match(read('docs/development/WINUI_RUNTIME_VERIFICATION.md'), /`unpack-folders`/u);
});
