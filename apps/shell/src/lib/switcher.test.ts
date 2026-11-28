/** `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). */
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { switcherModel } from './switcher.ts';

describe('switcherModel', () => {
  it('reads the Shell and the programs with the selection', () => {
    const model = switcherModel({
      items: [
        { title: 'Counter-Strike 2', icon: 'data:image/png;base64,AAAA', shell: false },
        { title: '', icon: null, shell: true },
        { title: 'Discord', icon: 'javascript:alert(1)', shell: false },
      ],
      selected: 1,
    });
    assert.equal(model.selected, 1);
    assert.deepEqual(
      model.items.map((i) => [i.title, i.shell, i.icon !== null]),
      [
        ['Counter-Strike 2', false, true],
        ['', true, false],
        ['Discord', false, false],
      ],
      'only image data URLs are icons',
    );
  });

  it('clamps the selection and survives a malformed payload', () => {
    assert.equal(switcherModel({ items: [{ title: 'A' }, { title: 'B' }], selected: 7 }).selected, 1);
    assert.equal(switcherModel({ items: [{ title: 'A' }], selected: -2 }).selected, 0);
    assert.equal(switcherModel({ items: [{ title: 'A' }], selected: 0.5 }).selected, 0);
    assert.deepEqual(switcherModel(null), { items: [], selected: 0 });
    assert.deepEqual(switcherModel({ items: 'x' }), { items: [], selected: 0 });
    assert.equal(switcherModel({ items: [42] }).items[0]?.title, '');
  });
});
