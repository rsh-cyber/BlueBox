"""Put GARbro-generated ciphertext and independently calculated checksums into XP3 fixtures."""
from pathlib import Path
import argparse
import struct
import zlib

def chunk(tag, data):
    return tag + struct.pack('<Q', len(data)) + data

def build(vectors, output):
    output.mkdir(parents=True, exist_ok=True)
    for index in sorted({p.name[:3] for p in vectors.glob('[0-9][0-9][0-9]-plain*.bin')}):
        payload = bytearray()
        records = bytearray()
        for encoded in sorted(vectors.glob(index + '-plain*.bin')):
            name = encoded.name.split('-', 1)[1]
            plain = (vectors/name).read_bytes()
            cipher = encoded.read_bytes()
            assert len(cipher) == len(plain) and cipher != plain
            # The second entry also checks decrypt-after-inflate segment order.
            packed = name == 'plain1.bin'
            stored = zlib.compress(cipher) if packed else cipher
            info = struct.pack('<IQQH', 1 << 31, len(plain), len(stored), len(name)) + name.encode('utf-16le')
            seg = struct.pack('<IQQQ', int(packed), 19+len(payload), len(plain), len(stored))
            records += chunk(b'File', chunk(b'info', info) + chunk(b'segm', seg) + chunk(b'adlr', struct.pack('<I', zlib.adler32(plain))))
            payload.extend(stored)
        header = bytes.fromhex('5850330d0a200a1a8b6701') + struct.pack('<Q', 19+len(payload))
        (output/(index+'.xp3')).write_bytes(header+payload+b'\0'+struct.pack('<Q',len(records))+records)

if __name__ == '__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('vectors',type=Path)
    parser.add_argument('output',type=Path)
    parser.add_argument('--init-plain',action='store_true',help='create the three reproducible original plaintexts before invoking the reference writer')
    args=parser.parse_args()
    if args.init_plain:
        import random
        args.vectors.mkdir(parents=True,exist_ok=True)
        for i,size in enumerate((4461,8395,17002)):
            path=args.vectors/f'plain{i}.bin'
            data=random.Random(234094+i).randbytes(size)
            if path.exists():
                if path.read_bytes()!=data:raise ValueError(f'input differs: {path}')
            else:path.write_bytes(data)
    else:build(args.vectors,args.output)
