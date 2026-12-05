"""Read-only acceptance checks for a published engine library and the original release."""
import argparse
import gzip
import hashlib
from pathlib import Path
import sqlite3
import struct
from common import digest, read_json, require


def check(folder,raw,acceptance=True):
    manifest=read_json(folder/'建库核验.json')
    for name,sha in manifest['sha256'].items():
        require(digest(folder/name)==sha,name)
    with sqlite3.connect((folder/'引擎库.sqlite3').resolve().as_uri()+'?mode=ro',uri=True) as db:
        require(db.execute('PRAGMA integrity_check').fetchone()==('ok',),'数据库校验')
        require(not db.execute('PRAGMA foreign_key_check').fetchall(),'数据库关联错误')
        for path,sha,n in db.execute('SELECT path,sha256,bytes FROM distribution_file'):
            require((raw/path).stat().st_size==n and digest(raw/path)==sha,path)
        for path,sha,n,body in db.execute('SELECT path,sha256,bytes,content_gzip FROM source_document WHERE content_gzip IS NOT NULL'):
            data=body if path.endswith('.gz') else gzip.decompress(body)
            require(len(data)==n and hashlib.sha256(data).hexdigest()==sha,path)
        names=hashlib.sha256()
        offset=0
        for pos,b in db.execute('SELECT offset,raw FROM nc_name ORDER BY offset'):
            require(offset==pos,'NC 名称范围')
            names.update(b)
            offset+=len(b)
        require(names.hexdigest()==digest(raw/'GameData/NCFileMap.dat'),'NC 字典重建')
        original=(raw/'GameData/NCFileMap.idx').read_bytes()
        checked=16+struct.unpack_from('<I',original)[0]*16
        query='SELECT l.group_token,l.lookup_token,n.offset,length(n.raw) FROM nc_lookup l JOIN nc_name n ON n.offset=l.name_offset ORDER BY l.slot'
        items=iter(db.execute(query))
        for g in range((checked-16)//16):
            token,start,n=struct.unpack_from('<QII',original,16+16*g)
            require(start==checked,'NC 索引组起点')
            for _ in range(n):
                group,key,off,size=next(items)
                require(int(group,16)==token and (int(key,16),off,size)==struct.unpack_from('<QII',original,checked),'NC 索引重建')
                checked+=16
        require(checked==len(original) and next(items,None) is None,'NC 索引尾部')
        for f in (raw/'GameData').glob('*.lst'):
            require([s for s, in db.execute('SELECT name FROM list_line WHERE file=? ORDER BY line',('GameData/'+f.name,))]
                    ==f.read_text('utf-8-sig').splitlines(),f.name)
        hints=read_json(folder/'封包主签名.json')['formats']
        expected=set(db.execute("SELECT owner,tag,signature_hex FROM reader WHERE category='ArchiveFormat' AND tag IS NOT NULL AND signature_hex IS NOT NULL"))
        require(expected=={(x['owner'],x['tag'],x['signatureHex']) for x in hints},'封包候选投影')
        require(db.execute("SELECT readers FROM shared_primary_signature WHERE signature_hex='5041434B'").fetchone()==(14,),'PACK 碰撞')
        require(db.execute("SELECT COUNT(*) FROM work_observation WHERE work='解体插入新书' AND kind='候选'").fetchone()[0]>0,'配音候选')
        require(db.execute("SELECT COUNT(*) FROM observation WHERE kind='待验证' AND json_extract(detail,'$.existingConfirmedTracks')=748").fetchone()==(1,),'planetarian 证据边界')
        require(db.execute("SELECT COUNT(*) FROM catalog_entry WHERE kind='构造样本' AND state='构造对照'").fetchone()[0]>0,'构造对照未分栏')
        require(db.execute("SELECT COUNT(*) FROM work_observation WHERE work='死馆' AND kind IN ('原文件抽核','用户实跑截图')").fetchone()[0]>=3,'截图与原样本来源')
        receipt=folder/'核验清单.json'
        if acceptance and receipt.exists():
            current=read_json(receipt)
            require(current['baseDatabaseSha256']==digest(folder/'引擎库.sqlite3'),'核验账本与基础库版本')
            for name,sha in current['sha256'].items():
                require(digest(folder/name)==sha,name)
            with sqlite3.connect((folder/'核验账本.sqlite3').resolve().as_uri()+'?mode=ro',uri=True) as audit:
                require(audit.execute('pragma integrity_check').fetchone()==('ok',),'核验账本完整性')
                for original, ledger, key in [('reader','reader_audit','owner'),('scheme_case','scheme_audit','id'),('scheme_group','scheme_group_audit','tag')]:
                    require(set(db.execute(f'SELECT {key} FROM {original}'))==set(audit.execute(f'SELECT {key} FROM {ledger}')),original+' 标识覆盖')
                hints=read_json(folder/'封包运行时签名.json')['formats']
                require(set(audit.execute('SELECT owner,tag,hex FROM runtime_signature'))=={(x['owner'],x['tag'],x['signatureHex']) for x in hints},'运行时签名投影')
    print('通过：原始发布包指纹、证据文档、外键、双向 NC 字典与全部逐行字典、封包签名投影、碰撞与作品证据范围。')


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('library',type=Path)
    parser.add_argument('garbro',type=Path)
    args=parser.parse_args()
    check(args.library,args.garbro)
