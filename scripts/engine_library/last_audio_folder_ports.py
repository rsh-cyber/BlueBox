"""Verify the last legacy sound paths with locally generated PCM."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from audio_folder_fixtures import wav
from legacy_audio_folder_ports import verify
from verify_audio_folder_ports import dump,read


def make_mebius(root,tables):
    owner=read(root.parent/"音频第六批类型.json")["KOE/MEBIUS"]
    cases=[]
    table=tables.read_bytes()
    for i,(ext,role,frequency,channels,depth) in enumerate((
            ("koe","语音",22050,1,16),("mse","音效",32000,1,8),("bgm","音乐",44100,2,16))):
        count=1290
        if depth==8:
            samples=bytes((50+(j*7)%150) for j in range(count*channels))
        else:
            samples=struct.pack(f"<{count*channels}h",*(((j*377)%15500)-7500 for j in range(count*channels)))
        stride=channels*(depth//8)
        fmt=struct.pack("<HHIIHH",1,channels,frequency,frequency*stride,stride,depth)
        if i==2:fmt+=bytes(2)
        plain=wav(fmt,samples)
        offset=plain.index(b"data",20)+8
        body=plain[offset:]
        raw=plain[:offset]+bytes(c^table[256*i+j%256] for j,c in enumerate(body))
        key=f"mebius_{ext}";folder=Path("选择游戏目录")/key
        leaf=folder/("sample."+ext);expected=Path("对照音轨")/(key+".wav")
        for path,sample in ((leaf,raw),(expected,plain)):
            f=root/path;f.parent.mkdir(parents=True,exist_ok=True);f.write_bytes(sample)
        cases.append(dict(id=key,tag="KOE/MEBIUS",owner=owner,category=role,sample="构造文件",selected=folder.as_posix(),
                          source=leaf.as_posix(),expected=expected.as_posix(),sourceSha256=hashlib.sha256(raw).hexdigest(),
                          extension=".wav",entries=1,variant=f"{ext.upper()}，{depth} 位，{channels} 声道，跨掩码周期"))
    archive=root/"混合输入";archive.mkdir(exist_ok=True,parents=True)
    with zipfile.ZipFile(archive/"audio.zip","w",zipfile.ZIP_DEFLATED) as z:
        for c in cases:z.write(root/c["source"],"tracks/"+c["id"]+"/"+Path(c["source"]).name)
    dump(root/"本轮样本.json",cases)

class EriEncoder:
    """An encoder for small witness streams with an order-one code tree."""
    def __init__(self):
        self.trees={}
        self.previous=0

    def bits(self,data):
        result=[]
        def write(value,alphabet):
            nodes=self.trees.get(alphabet)
            def leaf(v):return ~v
            escaped=2147483647
            path=[]
            if nodes:
                left=min(nodes)
                hit=next((i for i,node in nodes.items() if node[2]==leaf(value)),None)
                index=hit if hit is not None else next(i for i,node in nodes.items() if node[2]==leaf(escaped))
                current=index
                while current!=512:
                    parent=nodes[current][1]
                    path.append(str(current-nodes[parent][2]))
                    current=parent
                result.append("".join(reversed(path)))
                nodes[index][0]+=1
                self.move(nodes,index)
                assert nodes[512][0]<0x4000
                if hit is not None:return
            else:
                left=512
                nodes={}
                self.trees[alphabet]=nodes
            if alphabet==256:
                digits=f"{value:b}"[1:]
                result.append("".join("1"+d for d in digits)+"0")
            else:
                result.append(f"{value:08b}")

            new=left-2
            if left==512:
                nodes[512]=[2,None,new]
                nodes[new]=[1,512,leaf(value)]
                nodes[new+1]=[1,512,leaf(escaped)]
            else:
                weight,ancestor,payload=nodes[left]
                nodes[new]=[1,left,leaf(value)]
                nodes[new+1]=[weight,left,payload]
                if payload>=0:
                    nodes[payload][1]=nodes[payload+1][1]=new+1
                nodes[left]=[weight+1,ancestor,new]
                self.move(nodes,left)

        at=0
        while at<len(data):
            symbol=data[at]
            write(symbol,self.previous)
            self.previous=symbol
            if symbol==0:
                run=1
                while at+run<len(data) and not data[at+run]:run+=1
                write(run,256)
            else:
                run=1
            at+=run
        return "".join(result)

    @staticmethod
    def move(nodes,at):
        while at!=512:
            other=at
            while other+1<512 and nodes[other+1][0]<nodes[at][0]:
                other+=1
            if other!=at:
                a,b=nodes[at],nodes[other]
                nodes[at]=[b[0],a[1],b[2]]
                nodes[other]=[a[0],b[1],a[2]]
                for slot,node in ((at,nodes[at]),(other,nodes[other])):
                    if node[2]>=0:
                        nodes[node[2]][1]=nodes[node[2]+1][1]=slot
            at=nodes[other][1]
            child=nodes[at][2]
            nodes[at][0]=nodes[child][0]+nodes[child+1][0]


def make_entis(root):
    owner=read(root.parent/"音频第七批类型.json")["MIO"]
    cases=[]
    def section(name,data):
        assert len(name)==8
        return name+struct.pack("<Q",len(data))+data
    def payload(bits):
        n=(len(bits)+31)//32*32
        return int(bits.ljust(n,"0"),2).to_bytes(n//8,"big")
    def create_chunk(count,reset,coded):
        return section(b"SoundStm",bytes((1,reset,0,0))+struct.pack("<I",count)+payload(coded))
    def wrap(rate,channels,depth,count,chunks):
        head=bytearray(64)
        head[:6]=b"Entis\x1a"
        struct.pack_into("<I",head,8,0x03000100)
        head[16:33]=b"Music Interleaved"
        fields=struct.pack("<10I",1,0x03020000,0xffff_fffc,channels,rate,len(chunks),0,count,0,depth)
        return bytes(head)+section(b"Header  ",section(b"SoundInf",fields))+section(b"Stream  ",b"".join(chunks))
    def emit(raw,samples,channels,rate,depth,variant):
        key=f"entis{len(cases)+1}"
        folder=Path("选择游戏目录")/key
        src=folder/"voice_001.mio";target=Path("对照音轨")/(key+".wav")
        stride=channels*(depth//8)
        plain=wav(struct.pack("<HHIIHH",1,channels,rate,rate*stride,stride,depth),samples)
        for path,content in ((src,raw),(target,plain)):
            dest=root/path;dest.parent.mkdir(exist_ok=True,parents=True);dest.write_bytes(content)
        cases.append(dict(id=key,tag="MIO",owner=owner,sample="构造文件",selected=folder.as_posix(),source=src.as_posix(),
                          expected=target.as_posix(),sourceSha256=hashlib.sha256(raw).hexdigest(),
                          extension=".wav",entries=1,variant=variant))

    count=17050
    sequence="00000001"*2+"0"+"1"*(count-3)
    raw=wrap(22050,1,8,count,[create_chunk(count,1,sequence)])
    emit(raw,bytes((i+1)&255 for i in range(count)),1,22050,8,"长单声道序列跨 0x4000 自适应重建阈值")

    for channels,depth,rate in ((1,16,22050),(2,8,32000),(2,16,44100)):
        enc=EriEncoder()
        out=bytearray();chunks=[]
        total=0
        for number,count in enumerate((35,63,32)):
            reset=number!=1
            if reset:enc=EriEncoder()
            arranged=bytearray()
            rows=[[] for _ in range(channels)]
            for c in range(channels):
                changes=[(((i+number+c)*17)%37-18) if i%9<5 else 0 for i in range(count)]
                if depth==8:
                    level=0
                    for v in changes:
                        level=(level+v)&255
                        rows[c].append(level)
                    arranged+=bytes(v&255 for v in changes)
                else:
                    values=[(v*(65+2*c))&65535 for v in changes]
                    lows=[v&255 for v in values]
                    arranged+=bytes((v>>8)^(255 if l>=128 else 0) for v,l in zip(values,lows))
                    arranged+=bytes(lows)
                    prev=level=0
                    for v in values:
                        prev=(prev+v)&65535
                        level=(level+prev)&65535
                        rows[c].append(level)
            for joint in zip(*rows):
                out+=(bytes(joint) if depth==8 else struct.pack("<"+"H"*channels,*joint))
            chunks.append(create_chunk(count,int(reset),enc.bits(arranged)))
            total+=count
        emit(wrap(rate,channels,depth,total,chunks),out,channels,rate,depth,
             f"{depth} 位 {channels} 声道，零游程及跨块继承与重置")

    mix=root/"混合输入";mix.mkdir(exist_ok=True,parents=True)
    with zipfile.ZipFile(mix/"audio.zip","w",zipfile.ZIP_DEFLATED) as z:
        for c in cases:z.write(root/c["source"],"voice/"+c["id"]+"/"+Path(c["source"]).name)
    dump(root/"本轮样本.json",cases)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create-mebius":make_mebius(root,Path(sys.argv[3]))
    elif sys.argv[1]=="create-entis":make_entis(root)
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4],sys.argv[5:]))
