"""Import static GARbro release evidence into a read-only reference catalog."""
import json
import struct
from xml.etree import ElementTree

from common import digest, dump, read_json, require


def import_distribution(lib, source, parsed):
    db = lib.db
    manifest = read_json(parsed / '发布包文件清单.json')
    files = manifest['files']
    actual = {p.relative_to(source).as_posix() for p in source.rglob('*') if p.is_file()}
    require(actual == set(files), 'GARbro 发布包文件集合与解析清单不符')
    for name, item in files.items():
        path = source / name
        require(path.stat().st_size == item['bytes'] and digest(path) == item['sha256'].lower(), name)
        db.execute('INSERT INTO distribution_file VALUES(?,?,?,?)',
                   (name, item['sha256'], item['bytes'], dump(item)))
        if path.suffix.lower() in ('.xml', '.config'):
            root = ElementTree.parse(path).getroot()
            elements = list(root.findall('./members/member')) or [root]
            db.executemany('INSERT INTO xml_member VALUES(?,?,?,?)',
                ((name, n, el.get('name', el.tag), ElementTree.tostring(el, encoding='unicode'))
                 for n, el in enumerate(elements, 1)))
    evidence = read_json(parsed / '程序集与调用证据.json.gz')
    for table, field, records in [('assembly','file','packages'), ('type_definition','owner','types')]:
        db.executemany(f'INSERT INTO {table} VALUES(?,?)', ((v[field],dump(v)) for v in evidence[records]))
    db.executemany('INSERT INTO method_definition(method_key,owner,metadata) VALUES(?,?,?)',
                   ((v['key'],v['owner'],dump(v)) for v in evidence['methods']))


def add_hint(db, owner, kind, value, origin):
    db.execute('INSERT OR IGNORE INTO reader_hint VALUES(?,?,?,?)', (owner,kind,value,origin))


def import_readers(lib, parsed, catalog_path):
    db = lib.db
    catalog = read_json(catalog_path)
    current = {(x['assembly'],x['fullName']):x for x in catalog['formats']}
    matrix = read_json(parsed / '逐格式移植矩阵.json')
    require(set(current) == {(x['assembly'],x['fullName']) for x in matrix}, '读取器身份集合不一致')
    for x in matrix:
        entry = current[(x['assembly'],x['fullName'])]
        owner = x['owner']
        require(entry['tag'] == x['tag'] and x['category'] == entry['category'], owner)
        sig = x.get('signatureHex')
        db.execute('INSERT INTO reader VALUES(?,?,?,?,?,?,?,?)',
                   (owner,x['family'],x['tag'],x['category'],sig,entry['support'],entry.get('scope',''),dump(x)))
        if sig:
            add_hint(db,owner,'signature',sig,'primary')
        for registration in x['registrationEvidenceBaseFirst']:
            for instruction in registration['entries']:
                # Preserve every declaration as evidence, including inherited and overridden hints.
                for value in instruction['items'] or []:
                    if instruction['setter'] == 'Extensions' and isinstance(value,str) and not value.startswith('$'):
                        add_hint(db,owner,'extension',value.lower(),registration['method'])
                    if instruction['setter'] == 'Signatures' and type(value) is int and value:
                        add_hint(db,owner,'signature',(value & 0xffffffff).to_bytes(4,'little').hex().upper(),registration['method'])
    handoff = read_json(parsed/'格式别名与配置实现索引.json')
    for owner, rule in handoff['formatAliasRules'].items():
        db.execute('INSERT INTO reference_alias VALUES(?,?,?,?)',(owner,rule['Extension'],rule['Target'],dump(rule)))
        for dest in rule['candidateTargetOwners']:
            db.execute('INSERT INTO alias_reader VALUES(?,?)',(owner,dest))
            add_hint(db,dest,'extension',rule['Extension'].lower(),'alias '+owner)
    db.executemany('INSERT INTO config_type VALUES(?,?)',
                   ((key,dump(value)) for key,value in handoff['schemeAndConfigurationImplementationIndex'].items()))
    external = read_json(parsed/'配置与外部字典索引.json')
    lookup = {(x['assembly']+'|'+x['fullName']):x['owner'] for x in matrix}
    profiles = handoff['configurationCaseProfiles']
    for group in catalog['configurationGroups']:
        tag = group['tag']
        profile = profiles[tag]
        db.execute('INSERT INTO scheme_group VALUES(?,?,?,?)',(tag,group['type'],profile['ref'],dump(profile)))
        db.executemany('INSERT INTO group_reader VALUES(?,?)',((tag,lookup[o]) for o in group['handlers']))
        for field, value in profile['fields'].items():
            cases = [(str(item['key']), dump(item)) for item in value.get('cases',[])]
            fallback = group['fields'].get(field,{})
            if not cases:
                cases += [(str(item['key']),dump(item)) for item in fallback.get('cases',[])]
            cases += [(str(item),dump(item)) for item in fallback.get('entries',[])]
            db.executemany('INSERT INTO scheme_case(tag,field,title,details) VALUES(?,?,?,?)',
                           ((tag,field,title,detail) for title,detail in cases))
    require(external['gameExecutableAliases'] == {a['key']:a['title'] for a in catalog['exeAliases']}, '程序名索引不一致')
    db.executemany('INSERT INTO exe_alias VALUES(?,?)', external['gameExecutableAliases'].items())
    for name in ('Formats.dat','hibiki_works.dat'):
        graph = read_json(parsed/(name+'.记录图.json.gz'))
        key = 'GameData/'+name
        require(graph['fileSHA256'] == db.execute('SELECT sha256 FROM distribution_file WHERE path=?',(key,)).fetchone()[0], key)
        db.executemany('INSERT INTO graph_schema VALUES(?,?,?)',((key,int(k),dump(v)) for k,v in graph['schemas'].items()))
        db.executemany('INSERT INTO graph_node VALUES(?,?,?,?)',((key,int(k),v['kind'],dump(v)) for k,v in graph['objects'].items()))
    return catalog


def import_dictionaries(lib, source, parsed):
    db = lib.db
    external = read_json(parsed/'配置与外部字典索引.json')
    for p in sorted((source/'GameData').glob('*.lst')):
        lines = p.read_text('utf-8-sig').splitlines()
        require(len(lines)==external['sidecars'][p.name]['lines'],p.name)
        db.executemany('INSERT INTO list_line VALUES(?,?,?)',
            (('GameData/'+p.name,i,text) for i,text in enumerate(lines,1)))
    idx = (source/'GameData/NCFileMap.idx').read_bytes()
    names = (source/'GameData/NCFileMap.dat').read_bytes()
    groups, = struct.unpack_from('<I',idx)
    next_pos = 16 + 16 * groups
    spans = {}
    for i in range(groups):
        token,start,count = struct.unpack_from('<QII',idx,16+i*16)
        require(start == next_pos and start+count*16 <= len(idx),'NCFileMap.idx 范围错误')
        next_pos = start + count*16
        batch = []
        new_names = []
        for lookup,offset,length in struct.iter_unpack('<QII',idx[start:next_pos]):
            if offset not in spans:
                raw = names[offset:offset+length]
                require(len(raw)==length,'NCFileMap.dat 范围错误')
                new_names.append((offset,raw,raw.decode('cp932')))
                spans[offset] = length
            require(spans[offset]==length,'NCFileMap.dat 同址长度不一致')
            batch.append((f'{token:016X}',f'{lookup:016X}',offset))
        db.executemany('INSERT INTO nc_name VALUES(?,?,?)',new_names)
        db.executemany('INSERT INTO nc_lookup(group_token,lookup_token,name_offset) VALUES(?,?,?)',batch)
    require(next_pos == len(idx) and sum(spans.values()) == len(names),'NCFileMap 覆盖不完整')
