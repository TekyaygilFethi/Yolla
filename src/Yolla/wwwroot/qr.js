// Local QR encoder for short Yolla URLs. Version 6-L, byte mode, mask 0.
// 2 Reed-Solomon blocks of 68 data + 18 check bytes. No URL leaves the browser.
function drawQR(canvas, url) {
  const data = new TextEncoder().encode(url);
  if (data.length > 134) return false;
  const bytes = [0x40 | (data.length >> 4)];
  let carry = data.length << 4;
  for (const b of data) { bytes.push((carry & 255) | (b >> 4)); carry = b << 4; }
  bytes.push(carry & 255);
  for (let pad = 0; bytes.length < 136; pad++) bytes.push(pad % 2 ? 0x11 : 0xec);

  function multiply(a, b) {
    let result = 0;
    while (b) {
      if (b & 1) result ^= a;
      b >>= 1;
      a = (a << 1) ^ (a & 128 ? 0x11d : 0);
    }
    return result;
  }
  let gen = [1];
  for (let i = 0, root = 1; i < 18; i++, root = multiply(root, 2)) {
    gen.push(0);
    for (let j = gen.length - 1; j > 0; j--) gen[j] ^= multiply(gen[j - 1], root);
  }
  function block(input) {
    const rem = Array(18).fill(0);
    for (const b of input) {
      const factor = b ^ rem.shift();
      rem.push(0);
      for (let i = 0; i < 18; i++) rem[i] ^= multiply(gen[i + 1], factor);
    }
    return input.concat(rem);
  }
  const a = block(bytes.slice(0, 68)), b = block(bytes.slice(68));
  const words = a.flatMap((v, i) => [v, b[i]]);

  const n = 41, grid = Array.from({ length: n }, () => Array(n).fill(null));
  function square(cx, cy, r, whiteRing) {
    for (let y = -r; y <= r; y++) for (let x = -r; x <= r; x++) {
      const d = Math.max(Math.abs(x), Math.abs(y));
      if (grid[cy + y]?.[cx + x] !== undefined) grid[cy + y][cx + x] = d !== whiteRing && d !== 4;
    }
  }
  for (let i = 0; i < n; i++) grid[i][6] = grid[6][i] = i % 2 === 0;
  square(3, 3, 4, 2); square(n - 4, 3, 4, 2); square(3, n - 4, 4, 2);
  square(34, 34, 2, 1);
  const fmt = i => (0x77c4 >> i) & 1;
  for (let i = 0; i < 8; i++) {
    grid[i < 6 ? i : i + 1][8] = grid[8][n - 1 - i] = fmt(i);
  }
  for (let i = 8; i < 15; i++) {
    grid[8][i === 8 ? 7 : 14 - i] = grid[n - 15 + i][8] = fmt(i);
  }
  grid[n - 8][8] = true;
  let bit = 0, up = true;
  for (let right = n - 1; right > 0; right -= 2, up = !up) {
    if (right === 6) right--;
    for (let i = 0; i < n; i++) {
      const y = up ? n - 1 - i : i;
      for (const x of [right, right - 1]) {
        if (grid[y][x] !== null) continue;
        grid[y][x] = ((words[bit >> 3] >> (7 - bit % 8)) & 1) ^ ((x + y) % 2 === 0);
        bit++;
      }
    }
  }
  const ctx = canvas.getContext('2d'), scale = 6;
  canvas.width = canvas.height = (n + 8) * scale;
  ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, canvas.width, canvas.height);
  ctx.fillStyle = '#000';
  grid.forEach((row, y) => row.forEach((dark, x) => {
    if (dark) ctx.fillRect((x + 4) * scale, (y + 4) * scale, scale, scale);
  }));
  return true;
}
