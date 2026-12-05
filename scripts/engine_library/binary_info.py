"""Additional file metadata for native dependencies and portable symbols."""
import hashlib
import struct
from common import dump, require


def pdb_streams(data):
    require(data.startswith(b'BSJB'), 'Portable PDB metadata root')
    version_length, = struct.unpack_from('<I',data,12)
    end=(16+version_length+3)&~3
    _,count=struct.unpack_from('<HH',data,end)
    pos=end+4
    streams=[]
    for _ in range(count):
        offset,size=struct.unpack_from('<II',data,pos)
        stop=data.index(0,pos+8)
        name=data[pos+8:stop].decode('ascii')
        pos=(stop+4)&~3
        require(offset+size<=len(data),name)
        streams.append({'stream':name,'offset':offset,'length':size,'sha256':hashlib.sha256(data[offset:offset+size]).hexdigest()})
    return streams


def native_pe(data):
    pe,=struct.unpack_from('<I',data,60)
    require(data[pe:pe+4]==b'PE\0\0','PE header')
    machine,n=struct.unpack_from('<HH',data,pe+4)
    size,=struct.unpack_from('<H',data,pe+20)
    opt=pe+24
    magic,=struct.unpack_from('<H',data,opt)
    require(magic in (0x10b,0x20b),'PE optional header')
    directories=opt+(112 if magic==0x20b else 96)
    sections=[]
    for i in range(n):
        pos=opt+size+i*40
        name=data[pos:pos+8].split(b'\0')[0].decode('ascii')
        virt,rva,raw_size,ptr=struct.unpack_from('<IIII',data,pos+8)
        require(ptr+raw_size<=len(data),name)
        sections.append((name,rva,ptr,raw_size))
    def address(rva):
        for _,start,ptr,length in sections:
            if start<=rva<start+length:
                return ptr+rva-start
        raise ValueError(f'Unmapped PE RVA {rva:x}')
    def string(rva):
        start=address(rva)
        return data[start:data.index(0,start)].decode('ascii')
    export_rva,_,import_rva,_=struct.unpack_from('<IIII',data,directories)
    imports=[]
    if import_rva:
        pos=address(import_rva)
        while True:
            row=struct.unpack_from('<IIIII',data,pos)
            if not any(row):
                break
            imports.append(string(row[3]))
            pos+=20
    exports=[]
    if export_rva:
        pos=address(export_rva)
        count,=struct.unpack_from('<I',data,pos+24)
        names,=struct.unpack_from('<I',data,pos+32)
        if count:
            table=address(names)
            for i in range(count):
                exports.append(string(struct.unpack_from('<I',data,table+i*4)[0]))
    return {'machine':hex(machine),'sections':sections,'imports':imports,'namedExports':exports}


def import_aux(lib,source):
    for path,kind in lib.db.execute("SELECT file,'native-pe' FROM assembly WHERE json_extract(metadata,'$.kind')='native'").fetchall():
        p=source/path
        lib.db.execute('INSERT INTO auxiliary_binary VALUES(?,?,?)',(p.relative_to(source).as_posix(),kind,dump(native_pe(p.read_bytes()))))
    for p in source.rglob('*.pdb'):
        lib.db.execute('INSERT INTO auxiliary_binary VALUES(?,?,?)',(p.relative_to(source).as_posix(),'portable-pdb',dump(pdb_streams(p.read_bytes()))))
