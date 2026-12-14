// Exercise the browser worker against an independent implementation, including SHA padding boundaries.
import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';

globalThis.self = globalThis;
await import('../src/Yolla/wwwroot/sha256.js');
for (const size of [0, 1, 55, 56, 63, 64, 1000, 1048576, 2097239]) {
  const bytes = randomBytes(size);
  const expected = createHash('sha256').update(bytes).digest('hex');
  let result;
  self.postMessage = message => { result = message; };
  await self.onmessage({ data: new Blob([bytes]) });
  assert.equal(result.hash, expected, 'SHA-256 mismatch at ' + size + ' bytes');
}
console.log('Browser SHA-256 matches Node crypto for all 9 test sizes.');
