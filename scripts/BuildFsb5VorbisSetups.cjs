// Usage: node scripts/BuildFsb5VorbisSetups.cjs <pinned vorbis_codebooks_fsb.h>
const { createHash } = require('node:crypto');
const { readFileSync, writeFileSync } = require('node:fs');
const { join } = require('node:path');
const { crc32, gzipSync } = require('node:zlib');

const directory = join(__dirname, '../vendor/fsb5-vorbis-setups');
const source = JSON.parse(readFileSync(join(directory, 'fsb5-vorbis-source.json'), 'utf8'));
const upstream = readFileSync(process.argv[2]);
if (createHash('sha256').update(upstream).digest('hex') !== source.upstreamSha256)
  throw new Error('The source table must match the pinned upstream revision.');

const setupPattern = /static const uint8_t vcb_([0-9a-f]+)\[\] = \{([\s\S]*?)\};/g;
const setups = [];
for (const [, id, text] of upstream.toString('utf8').matchAll(setupPattern)) {
  const setup = Buffer.from([...text.matchAll(/0x([0-9a-f]{2})/g)].map((match) => parseInt(match[1], 16)));
  const crc = parseInt(id, 16);
  if (crc32(setup) !== crc || setup.subarray(0, 7).toString('ascii') !== '\x05vorbis')
    throw new Error(`Invalid Vorbis packet for CRC32 0x${id}.`);
  const header = Buffer.alloc(7);
  header.writeUInt32LE(crc);
  header[4] = readModeCount(setup);
  header.writeUInt16LE(setup.length, 5);
  setups.push({ crc, data: Buffer.concat([header, setup]) });
}
if (setups.length !== source.packetCount || new Set(setups.map(({ crc }) => crc)).size !== setups.length)
  throw new Error('Unexpected source table packet count.');

const prefix = Buffer.alloc(6);
prefix.write('FSV1');
prefix.writeUInt16LE(setups.length, 4);
setups.sort((a, b) => a.crc - b.crc);
const packed = gzipSync(Buffer.concat([prefix, ...setups.map(({ data }) => data)]), { level: 9 });
writeFileSync(join(directory, 'setup-packets.bin.gz'), packed);
console.log(`${setups.length} Vorbis setup packets, ${packed.length} bytes.`);

function readModeCount(setup) {
  const readBits = (start, count) => {
    let value = 0;
    for (let bit = 0; bit < count; bit++) {
      const at = start + bit;
      value |= ((setup[at >> 3] >> (at & 7)) & 1) << bit;
    }
    return value;
  };

  // The last nonzero bit is the framing bit. The mode list is immediately
  // before it and has 41 bits per mode, following its six-bit count.
  let framing = setup.length * 8 - 1;
  while (framing >= 7 * 8 && readBits(framing, 1) === 0) framing--;
  for (const modes of [2, 1]) {
    const start = framing - modes * 41;
    if (start < 7 * 8 + 6 || readBits(start - 6, 6) !== modes - 1) continue;
    let consistent = true;
    for (let i = 0; i < modes; i++) {
      const pos = start + i * 41;
      consistent &&= readBits(pos, 1) === i && readBits(pos + 1, 16) === 0 && readBits(pos + 17, 16) === 0;
    }
    if (consistent) return modes;
  }
  throw new Error('Unsupported FSB5 setup packet modes.');
}
