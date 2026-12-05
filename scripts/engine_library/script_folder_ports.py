from pathlib import Path
import base64,concurrent.futures,hashlib,json,struct,sys,zipfile
from cryptography.hazmat.primitives.ciphers import Cipher,algorithms,modes
from verify_audio_folder_ports import read,lines,dump,digest,run
P=lambda *vals:struct.pack('<'+'I'*len(vals),*vals)
def create(root):
    root.mkdir(parents=True,exist_ok=True);owners=read(root.parent/'脚本类型.json');cs=[]
    def emit(tag,name,b,decoded,ext,variant):
        key=f'case{len(cs):02}';folder=Path('文件夹')/key;path=folder/name;p=root/path;p.parent.mkdir(parents=True,exist_ok=True);p.write_bytes(b)
        expected=Path('期望')/(key+ext);p=root/expected;p.parent.mkdir(exist_ok=True)
        if isinstance(decoded,dict):dump(p,decoded)
        else:p.write_bytes(decoded)
        cs.append(dict(id=key,source=path.as_posix(),selected=folder.as_posix(),tag=tag,owner=owners[tag],sample='构造文件',entries=1,expected=expected.as_posix(),variant=variant,sourceSha256=hashlib.sha256(b).hexdigest()))
    body=bytes(range(1,18))+b'\xff'
    for flag in (0,1):
        head=b'QDO_SHO'+bytes(5)+bytes([flag,0]);cipher=bytes((12-v)&255 for v in body) if flag else body
        emit('QDO','demo.qdo',head+cipher,head[:12]+bytes(2)+body,'.qdo',f'标志 {flag}')
    commands=b'\x03abc'+bytes([0x40,120,0x70,65,66,0xa0,49,50,51,0xc0,0,0x6f,2,0,33,0x9f,2,0,67,68,0xbf,2,0,74,75,76])
    payload=b'abcxxxABAB123123123!!CDCDJKLJKL'
    emit('ISD','test.isd',b'TPW\1'+P(len(payload))+struct.pack('<H',3)+commands,payload,'.bin','字面量、短长重复和重叠回引')
    ns='*define\r\ncaption "テスト"\r\ngame\r\n*start\r\nこんにちは。@\r\nend\r\n'.encode('cp932')
    emit('NScripter','nscript.dat',bytes(b^132 for b in ns),ns,'.txt','CP932 定义段、game 指令和开始标签')
    material=hashlib.pbkdf2_hmac('sha1',b'pass','saltは必ず8バイト以上'.encode(),1000,48)
    for data,ext in [('Command\tText\n\tテスト\n'.encode(),'.txt'),(bytes([1,23,0,255,8]),'.bin')]:
        n=16-len(data)%16;cipher=Cipher(algorithms.AES(material[:32]),modes.CBC(material[32:])).encryptor()
        enc=cipher.update(data+bytes([n])*n)+cipher.finalize()
        emit('DSM/UTAGE','data.dsm',base64.b64encode(enc),data,ext,'文本' if ext=='.txt' else '二进制载荷')
    strings=['二番目の場所','最初の場所'];encoded=[s.encode('cp932') for s in strings];order=[1,0];ids=[57,4];table=b'';at=36
    for index,id in zip(order,ids):table+=P(at+(len(encoded[0]) if index else 0),len(encoded[index]),id)
    expected=dict(type=277,rows=[dict(slot=i,id=ids[i],text=strings[index]) for i,index in enumerate(order)])
    emit('SCR/AMI','0000002a',b'SCR\0'+P(277,2)+table+b''.join(encoded),expected,'.json','目录顺序与物理位置、ID 数值顺序不同')
    mixed=root/'混合封包';mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/'scripts.zip','w',zipfile.ZIP_DEFLATED) as z:
        for c in cs:z.write(root/c['source'],c['id']+'/'+Path(c['source']).name)
    bad=root/'反例';bad.mkdir(exist_ok=True)
    for name,b in [('nscript.dat',b'not an NScripter program'),('data.dsm',b'AAAAAAAAAAAAAA=='),('bad.isd',b'TPW\1'+P(300)+b'\x03\x00\xc0\x00'),('0000002a',b'SCR\0'+P(2,3))]:
        (bad/name).write_bytes(b)
    dump(root/'脚本样本.json',cs)
def verify(root,out,cmd):
    cases=read(root/'脚本样本.json');refs={r['id']:r for r in read(root/'原版脚本对照.json')}
    out.mkdir(parents=True,exist_ok=True)
    def choose(c):
        k=c['id'];src=root/c['selected']
        run(*cmd,'--scan',src,'--rules-only','--report',out/(k+'.json'))
        run(*cmd,'--extract',src,'--rules-only','--no-compose','--output',out/k)
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:list(pool.map(choose,cases+[dict(id='mixed',selected='混合封包')]))
    run(*cmd,'--scan',root/'反例','--rules-only','--report',out/'反例.json')
    assert not any(t['result']=='header-read' for t in read(out/'反例.json')['readerTrials'])
    mixed=out/'mixed';ma={Path(x['originalName']).parts[0]:x for x in lines(mixed/'assets.jsonl')};mo={x['id']:x for x in lines(mixed/'整理结果/资源清单.jsonl')};assert len(ma)==len(mo)==len(cases)
    rows=[]
    for c in cases:
        key=c['id'];p=out/key;expected=root/c['expected'];ref=refs[key];scan=read(out/(key+'.json'))
        assert Path(scan['selectedFolder']).resolve()==(root/c['selected']).resolve() and any(t['reader']==c['owner'] and t['result']=='header-read' and Path(t['source']).name==Path(c['source']).name for t in scan['readerTrials']),(c,scan['readerTrials'])
        assert ref.get('owner')==c['owner'],(key,ref)
        a,=lines(p/'assets.jsonl');reg,=lines(p/'整理结果/资源清单.jsonl')
        for asset,org,base in [(a,reg,p),(ma[key],mo[ma[key]['id']],mixed)]:
            assert asset.get('payloadReader')==c['owner'] and asset['kind']=='script' and not asset['error'],(key,asset)
            assert digest(Path(asset['rawPath']))==c['sourceSha256']
            dest=base/'整理结果'/org['output'];assert org['category']=='脚本与配置' and dest.suffix==expected.suffix,(key,org)
            if c['tag'] in ('SCR/AMI','GSC'):
                content=read(dest);assert content==read(expected) and ref['rows']==[{'id':v['id'],'text':v['text']} for v in content['rows']]
            else:assert digest(dest)==digest(expected)==ref['sha256']
        assert read(p/'运行结果.json')['unexportedEntries']==0 and not read(p/'整理结果/整理报告.json').get('issues')
        rows.append({**c,'implementation':'ScriptPayloads.cs','scope':{'GSC':'读取脚本字符串索引、重复引用及目录顺序，CP932 文本导出为 JSON。','SCR/AMI':'保留原条目 ID、目录顺序和 CP932 文本，导出 JSON。','ISD':'TPW 字面量、重复与回引，导出解码字节。','NScripter':'nscript.dat 的 XOR 版本，复核 CP932 和定义段、开始标签后导出原编码文本。','QDO':'QDO_SHO 标志 0、1，导出规范化脚本。','DSM/UTAGE':'data.dsm 加密载荷，区分 UTF-8 文本与二进制输出。'}[c['tag']],'reference':ref.get('reference','GARbro 脚本输出或逐条文本一致'),'referenceMode':ref.get('referenceMode','original'),'category':reg['category'],'packaged':True})
    assert {r['tag'] for r in rows}==set(read(root.parent/'脚本类型.json'))
    dump(out/'脚本验收明细.json',rows);print(len(set(r['tag'] for r in rows)),'types;',len(rows),'folders;',len(ma),'nested')
if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
