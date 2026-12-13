'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { REVIEW_STATE_KEY, registerHunkReviewCommands } = require('../hunk-review');

function rangeOf(selection) {
  return {
    start: { line: selection.start.line, character: selection.start.character },
    end: { line: selection.end.line, character: selection.end.character }
  };
}

function createHarness(initialText, {
  startLine = 1,
  endLine = 2,
  endCharacter = 5,
  afterCaptureText,
  dirty = false,
  saveResult = true
} = {}) {
  let text = initialText;
  let textReads = 0;
  let onWarning = null;
  let onReveal = null;
  let warningAnswer = 'Reject hunk';
  let commandError = null;
  const activeListeners = new Set();
  const handlers = new Map();
  const commandCalls = [];
  const stateUpdates = [];
  const warningCalls = [];
  const informationMessages = [];
  const errorMessages = [];
  const store = new Map();
  let saveCalls = 0;

  class Position {
    constructor(line, character) { this.line = line; this.character = character; }
  }
  class Selection {
    constructor(start, end) {
      this.start = start;
      this.end = end;
      this.isEmpty = start.line === end.line && start.character === end.character;
    }
  }

  const document = {
    uri: { scheme: 'file', toString: () => 'file:///repo/example.js' },
    isDirty: dirty,
    getText: () => {
      const capturedText = text;
      textReads++;
      if (textReads === 1 && afterCaptureText !== undefined)
        queueMicrotask(() => { text = afterCaptureText; });
      return capturedText;
    },
    save: async () => { saveCalls++; return saveResult; },
    lineAt: line => {
      const value = text.split(/\r\n|\n|\r/)[line] || '';
      return { range: { end: new Position(line, value.length) } };
    }
  };
  const editor = {
    document,
    selection: new Selection(new Position(startLine, 0), new Position(endLine, endCharacter)),
    revealRange() { if (onReveal) onReveal(); }
  };

  const vscode = {
    Position,
    Selection,
    TextEditorRevealType: { InCenterIfOutsideViewport: 1 },
    window: {
      activeTextEditor: editor,
      onDidChangeActiveTextEditor: listener => {
        activeListeners.add(listener);
        return { dispose: () => activeListeners.delete(listener) };
      },
      showInformationMessage: message => informationMessages.push(message),
      showErrorMessage: message => errorMessages.push(message),
      showWarningMessage: async (...args) => {
        warningCalls.push(args);
        if (onWarning) onWarning();
        return warningAnswer;
      }
    },
    workspace: { asRelativePath: () => 'src/example.js' },
    commands: {
      registerCommand: (name, handler) => {
        handlers.set(name, handler);
        return { dispose() {} };
      },
      executeCommand: async (name, ...args) => {
        commandCalls.push({ command: name, args, range: rangeOf(vscode.window.activeTextEditor.selection) });
        if (commandError) throw commandError;
      }
    }
  };
  const workspaceState = {
    get: (key, fallback) => store.has(key) ? store.get(key) : fallback,
    update: async (key, value) => {
      stateUpdates.push({ key, value });
      store.set(key, value);
    }
  };

  const guarded = async (_label, action) => {
    try { return await action(); }
    catch (error) {
      vscode.window.showErrorMessage(`PaRuX: ${error.message}`);
      return undefined;
    }
  };
  registerHunkReviewCommands(vscode, guarded, workspaceState);
  return {
    handlers,
    commandCalls,
    stateUpdates,
    warningCalls,
    informationMessages,
    errorMessages,
    saveCalls: () => saveCalls,
    ledger: () => store.get(REVIEW_STATE_KEY) || [],
    setText: value => { text = value; },
    setWarningEffect: effect => { onWarning = effect; },
    setRevealEffect: effect => { onReveal = effect; },
    cancelWarning: () => { warningAnswer = undefined; },
    failCommand: () => { commandError = new Error('inert command refused'); },
    setDirty: value => { document.isDirty = value; },
    replaceDocumentWithSameUri: () => { editor.document = { ...document }; },
    focusElsewhere: () => {
      const other = { ...editor, document: { ...document, uri: { scheme: 'file', toString: () => 'file:///fixture/other.js' } },
        selection: new Selection(new Position(28, 0), new Position(29, 1)) };
      vscode.window.activeTextEditor = other;
      for (const listener of activeListeners) listener(other);
    },
    refocusOriginal: () => {
      vscode.window.activeTextEditor = editor;
      for (const listener of activeListeners) listener(editor);
    },
    activeListenerCount: () => activeListeners.size
  };
}

test('accept stages only the revalidated range and records one accepted decision', async () => {
  const h = createHarness('head\none\ntwo\ntail', {
    afterCaptureText: 'inserted\nhead\none\ntwo\ntail'
  });

  await h.handlers.get('parux.acceptHunk')();

  assert.deepEqual(h.commandCalls, [{
    command: 'git.stageSelectedRanges',
    args: [],
    range: {
      start: { line: 2, character: 0 },
      end: { line: 3, character: 3 }
    }
  }]);
  assert.equal(h.stateUpdates.length, 1);
  assert.equal(h.stateUpdates[0].key, REVIEW_STATE_KEY);
  assert.equal(h.ledger().length, 1);
  assert.equal(h.ledger()[0].action, 'accepted');
  assert.equal(h.ledger()[0].originalStartLine, 1);
  assert.equal(h.ledger()[0].resolvedStartLine, 2);
  assert.equal(h.ledger()[0].relocated, true);
  assert.equal(h.activeListenerCount(), 0);
});

test('reject reverts only the revalidated range and excludes the neighbouring line', async () => {
  const h = createHarness('head\nfirst\nsecond\nneighbor\ntail', { endCharacter: 6 });
  h.setWarningEffect(() => h.setText('inserted\nhead\nfirst\nsecond\nneighbor\ntail'));

  await h.handlers.get('parux.rejectHunk')();

  assert.deepEqual(h.commandCalls, [{
    command: 'git.revertSelectedRanges',
    args: [],
    range: {
      start: { line: 2, character: 0 },
      end: { line: 3, character: 6 }
    }
  }]);
  assert.equal(h.stateUpdates.length, 1);
  assert.equal(h.ledger().length, 1);
  assert.equal(h.ledger()[0].action, 'rejected');
  assert.equal(h.ledger()[0].resolvedStartLine, 2);
  assert.equal(h.ledger()[0].lineCount, 2);
  assert.equal(h.ledger()[0].relocated, true);
  assert.equal(h.activeListenerCount(), 0);
});

test('rejecting a stale hunk displays the stale message without a command or decision', async () => {
  const h = createHarness('head\none\ntwo\ntail');
  h.setWarningEffect(() => h.setText('head\nchanged\ntwo\ntail'));

  await h.handlers.get('parux.rejectHunk')();

  assert.equal(h.warningCalls.length, 1);
  assert.deepEqual(h.errorMessages, [
    'PaRuX: The selected hunk changed or was deleted before the decision could be applied. Re-open the diff and review it again.'
  ]);
  assert.deepEqual(h.commandCalls, []);
  assert.deepEqual(h.stateUpdates, []);
  assert.deepEqual(h.ledger(), []);
});

test('rejecting an ambiguously anchored hunk displays ambiguity without a command or decision', async () => {
  const h = createHarness('x\ndup\ny\nq\ndup\nz', { startLine: 1, endLine: 1, endCharacter: 3 });
  h.setWarningEffect(() => h.setText('p\ndup\nr\ns\ndup\nt'));

  await h.handlers.get('parux.rejectHunk')();

  assert.equal(h.warningCalls.length, 1);
  assert.deepEqual(h.errorMessages, [
    'PaRuX: The selected hunk now matches multiple locations. PaRuX will not guess which copy to change; re-select the intended hunk.'
  ]);
  assert.deepEqual(h.commandCalls, []);
  assert.deepEqual(h.stateUpdates, []);
  assert.deepEqual(h.ledger(), []);
});

test('accept and reject refuse an unsaved document before any Git command', async () => {
  const h = createHarness('head\none\ntwo\ntail', { dirty: true, saveResult: true });

  for (const command of ['parux.acceptHunk', 'parux.rejectHunk'])
    await h.handlers.get(command)();

  assert.equal(h.saveCalls(), 0);
  assert.equal(h.warningCalls.length, 0);
  assert.deepEqual(h.errorMessages, [
    'PaRuX: Save the file yourself, then review the hunk again. PaRuX did not save it.',
    'PaRuX: Save the file yourself, then review the hunk again. PaRuX did not save it.'
  ]);
  assert.deepEqual(h.commandCalls, []);
  assert.deepEqual(h.stateUpdates, []);
  assert.deepEqual(h.ledger(), []);
});

function assertNoDecision(h) {
  assert.deepEqual(h.commandCalls, []);
  assert.deepEqual(h.stateUpdates, []);
  assert.deepEqual(h.informationMessages, []);
  assert.equal(h.saveCalls(), 0);
  assert.equal(h.activeListenerCount(), 0);
}

test('Accept refuses an editor switch while its original text snapshot is pending', async () => {
  const h = createHarness('head\none\ntwo\ntail');
  const pending = h.handlers.get('parux.acceptHunk')();
  h.focusElsewhere();
  await pending;
  assertNoDecision(h);
  assert.match(h.errorMessages[0], /active editor changed/);
});

test('Reject never targets another active editor or resurrects an A-to-B-to-A visit', async () => {
  for (const returnToOriginal of [false, true]) {
    const h = createHarness('head\none\ntwo\ntail');
    h.setWarningEffect(() => {
      h.focusElsewhere();
      if (returnToOriginal) h.refocusOriginal();
    });
    await h.handlers.get('parux.rejectHunk')();
    assert.equal(h.warningCalls.length, 1);
    assertNoDecision(h);
    assert.match(h.errorMessages[0], /active editor changed/);
  }
});

test('Reject refuses an object replacement even if the document has the same URI and text', async () => {
  const h = createHarness('head\none\ntwo\ntail');
  h.setWarningEffect(() => h.replaceDocumentWithSameUri());
  await h.handlers.get('parux.rejectHunk')();
  assertNoDecision(h);
  assert.match(h.errorMessages[0], /active editor changed/);
});

test('Reject rechecks dirty state after confirmation and never saves it', async () => {
  const h = createHarness('head\none\ntwo\ntail');
  h.setWarningEffect(() => h.setDirty(true));
  await h.handlers.get('parux.rejectHunk')();
  assertNoDecision(h);
  assert.match(h.errorMessages[0], /Save the file yourself/);
});

test('Accept and Reject recheck active focus at the global dispatch boundary', async () => {
  for (const name of ['parux.acceptHunk', 'parux.rejectHunk']) {
    const h = createHarness('head\none\ntwo\ntail');
    h.setRevealEffect(() => h.focusElsewhere());
    await h.handlers.get(name)();
    assertNoDecision(h);
    assert.match(h.errorMessages[0], /active editor changed/);
  }
});

test('Cancelled confirmation and failed adapter invocation dispose their focus listeners', async () => {
  const cancelled = createHarness('head\none\ntwo\ntail');
  cancelled.cancelWarning();
  assert.equal(cancelled.activeListenerCount(), 0);
  const pending = cancelled.handlers.get('parux.rejectHunk')();
  assert.equal(cancelled.activeListenerCount(), 1);
  await pending;
  assertNoDecision(cancelled);
  assert.deepEqual(cancelled.errorMessages, []);

  const failed = createHarness('head\none\ntwo\ntail');
  failed.failCommand();
  await failed.handlers.get('parux.acceptHunk')();
  assert.equal(failed.commandCalls.length, 1);
  assert.equal(failed.activeListenerCount(), 0);
  assert.deepEqual(failed.stateUpdates, []);
  assert.deepEqual(failed.informationMessages, []);
});
