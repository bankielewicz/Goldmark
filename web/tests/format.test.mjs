// What the Edit panel's "changed while you were editing" dialog says someone else saved (the slice 5 to 8 boards): one
// field as "saved a change to Owner", several as "saved changes to Cost centre and Backup tier". Runs with the
// repository's Node (type stripping loads the .ts module).
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';

import { savedChanges } from '../src/format.ts';

describe('the conflict dialog’s sentence', () => {
  it('names one changed field as a change to it (the slice 8 boards: "saved a change to Owner")', () => {
    assert.equal(savedChanges(['Owner']), 'saved a change to Owner');
  });

  it('names several as changes, the last after "and" (the slice 5 boards)', () => {
    assert.equal(savedChanges(['Cost centre', 'Backup tier']), 'saved changes to Cost centre and Backup tier');
    assert.equal(
      savedChanges(['Name', 'Cost centre', 'Backup tier']),
      'saved changes to Name, Cost centre and Backup tier',
    );
  });

  it('says "changes to it" when no field the form shows differs', () => {
    assert.equal(savedChanges([]), 'saved changes to it');
  });
});
