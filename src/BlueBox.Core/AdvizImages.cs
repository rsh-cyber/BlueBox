using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static readonly Regex AdvizFace = new(@"^(T[^._]+_)[2-9][^.]*\.GIZ$",RegexOptions.CultureInvariant);
    private static readonly Lazy<Dictionary<string,int>> AdvizNamedPalettes=new(()=>
    {
        using var table=typeof(LegacyPictures).Assembly.GetManifestResourceStream("BlueBox.AdvizNamedPalettes")
            ??throw new InvalidDataException("ADVIZ 调色板索引缺失。");
        return JsonSerializer.Deserialize<Dictionary<string,int>>(table)
            ??throw new InvalidDataException("ADVIZ 调色板索引无效。");
    });

    private static string? AdvizRasterCandidate(ReadOnlySpan<byte> head,string ext,long length)
    {
        if(head.Length>=16 && U(head,6) is >0 and <=256 && U(head,8) is >0 and <=512)
        {
            if(head.StartsWith("GIZ3"u8))return "GIZ";
            if(head.StartsWith("GIZ2"u8))return "GIZ/2";
        }
        if(ext==".biz" && U(head,0)>0 && U(head,2)>0 &&
            (long)U(head,0)*U(head,2)+4==length)return "BIZ";
        return null;
    }

    internal static string? AdvizPaletteRoot(string? imageDirectory,string? selectedRoot)
    {
        if(imageDirectory==null || selectedRoot==null)return null;
        string? parent=Path.GetDirectoryName(imageDirectory);
        if(parent==null || !ScanInventory.Same(parent,selectedRoot) && !SafeFiles.Within(parent,selectedRoot) ||
            (File.GetAttributes(parent)&FileAttributes.ReparsePoint)!=0)return null;
        return AdvizTable(parent,"GRP_TBL.SYS")!=null && AdvizTable(parent,"PLT_TBL.SYS")!=null?parent:null;
    }

    private static FileInfo? AdvizTable(string directory,string file)
    {
        var table=new FileInfo(Path.Combine(directory,file));
        return table.Exists && table.Length is >0 and <=8*1024*1024 &&
            (table.Attributes&FileAttributes.ReparsePoint)==0?table:null;
    }

    internal static (byte[] Body,string Ext) ReadAdvizBiz(byte[] file,string? directory,string? name,string? selected,CancellationToken token)
    {
        Need(file.Length>=4);
        int w=U(file,0),h=U(file,2),count=PixelCount(w,h);
        Need(count==file.Length-4);
        byte[] palette=ReadAdvizPalette(directory,name,selected,256);
        byte[] indices=file[4..];
        int state=57;
        for(int i=0;i<indices.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            indices[i]^=(byte)state;
            state=(state+indices[i])&255;
        }
        return FromPalette(w,h,indices,palette,w,token);
    }

    internal static (byte[] Body,string Ext) ReadAdvizGiz(byte[] file,bool huffman,
        string? directory,string? name,string? selected,CancellationToken token,out int x,out int y)
    {
        Need(file.Length>=16 && file.AsSpan().StartsWith(huffman?"GIZ3"u8:"GIZ2"u8));
        int position=U(file,4),stride=U(file,6),h=U(file,8),w=stride*8,masked=file[14];
        x=(position%80)*8;
        y=position/80;
        Need(stride is >0 and <=256 && h is >0 and <=512);
        var indices=new byte[PixelCount(w,h)];
        byte[] palette;
        if(!huffman)
        {
            palette=ReadAdvizPalette(directory,name,selected,16);
            ReadGizRuns(file.AsSpan(16),indices,stride,h,masked,file[12],token);
        }
        else
        {
            int table=16;
            palette=new byte[64];
            if(file[12]!=0)
            {
                Need(file.Length>=64);
                CopyAdvizPalette(file.AsSpan(16,48),palette,16);
                table+=48;
            }
            else
            {
                for(int i=0;i<16;i++)palette.AsSpan(i*4,3).Fill((byte)(i*17));
            }
            ReadGizTree(file.AsSpan(table),indices,stride,h,masked,token);
        }
        return FromPalette(w,h,indices,palette,w,token,false);
    }

    private static byte[] ReadAdvizPalette(string? directory,string? name,string? selected,int colors)
    {
        string? parent=AdvizPaletteRoot(directory,selected);
        if(parent==null || string.IsNullOrEmpty(name))
            throw new InvalidDataException("ADVIZ 游戏目录中缺少 GRP_TBL.SYS 或 PLT_TBL.SYS。");
        var index=File.ReadAllBytes(Path.Combine(parent,"GRP_TBL.SYS"));
        var source=AdvizTable(parent,"PLT_TBL.SYS");
        Need(source!=null && index.Length%12==0);
        int size=3*colors;
        string leaf=Path.GetFileName(name).ToUpperInvariant();
        string extension=Path.GetExtension(leaf).TrimStart('.');
        var face=AdvizFace.Match(leaf);
        string stem=face.Success?face.Groups[1].Value+"1":Path.GetFileNameWithoutExtension(leaf);
        int found=-1;
        for(int i=0;i<index.Length;i+=12)
        {
            string code=Encoding.ASCII.GetString(index,i,8).TrimEnd(' ','\0');
            string ext=Encoding.ASCII.GetString(index,i+8,4).TrimEnd(' ','\0');
            if(!code.Equals(stem,StringComparison.OrdinalIgnoreCase) || !ext.Equals(extension,StringComparison.OrdinalIgnoreCase))continue;
            if(found>=0)throw new InvalidDataException("ADVIZ 图像在调色板索引中有多个同名条目。");
            found=i/12;
        }
        if(found<0)throw new InvalidDataException("ADVIZ 图像未在同作调色板索引登记。");
        long paletteLength=source!.Length;
        if(index.Length==1584 && paletteLength==139008)found+=52;
        else if(index.Length==2160 && paletteLength==12288)found=AdvizNamedPalettes.Value.GetValueOrDefault(leaf,found);
        int count=(int)(paletteLength/size);
        Need(count>0);
        found=Math.Min(found,count-1);
        byte[] rgb=new byte[size];
        using(var stream=source.OpenRead())
        {
            stream.Position=found*size;
            stream.ReadExactly(rgb);
        }
        byte[] palette=new byte[4*colors];
        CopyAdvizPalette(rgb,palette,colors);
        return palette;
    }

    private static void CopyAdvizPalette(ReadOnlySpan<byte> source,Span<byte> result,int colors)
    {
        for(int i=0;i<colors;i++)
        {
            int at=i*3,p=i*4;
            if(colors==256)
            {
                result[p]=source[at+2];
                result[p+1]=source[at+1];
                result[p+2]=source[at];
            }
            else
            {
                result[p]=unchecked((byte)(source[at]*17));
                result[p+1]=unchecked((byte)(source[at+2]*17));
                result[p+2]=unchecked((byte)(source[at+1]*17));
            }
        }
    }

    private static void ReadGizRuns(ReadOnlySpan<byte> data,Span<byte> result,int stride,int h,int masked,int key,CancellationToken token)
    {
        byte[] columns=new byte[4*h];
        int cursor=0,w=stride*8;
        for(int x=0;x<stride;x++)
        {
            token.ThrowIfCancellationRequested();
            for(int plane=0;plane<4;plane++)
            {
                if((masked&(1<<plane))!=0)continue;
                var planeData=columns.AsSpan(plane*h,h);
                for(int y=0;y<h;)
                {
                    int value=ReadByte(data,ref cursor),kind=(value-key)&255,count=1;
                    int second=value;
                    switch(kind)
                    {
                        case 0:
                        case 1:
                        case 3:
                            value=kind==0?0:kind==1?255:ReadByte(data,ref cursor);
                            second=value;
                            count=((ReadByte(data,ref cursor)-1)&255)+1;
                            break;
                        case 2:
                            second=value=ReadByte(data,ref cursor);
                            break;
                        case 4:
                        case 5:
                            value=ReadByte(data,ref cursor);
                            int flags=ReadByte(data,ref cursor);
                            count=((flags-1)&127)+1;
                            int amount=kind==4?1:2;
                            if(flags>=128)amount=8-amount;
                            second=((value<<amount)|(value>>(8-amount)))&255;
                            break;
                        case 6:
                            value=ReadByte(data,ref cursor);
                            second=ReadByte(data,ref cursor);
                            count=2*(((ReadByte(data,ref cursor)-1)&255)+1);
                            break;
                    }
                    Need(count<=h-y);
                    for(int n=0;n<count;n++)planeData[y++]=(byte)((n&1)==0?value:second);
                }
            }
            for(int y=0;y<h;y++)WriteGizOctet(result.Slice(y*w+8*x,8),columns[y],columns[h+y],columns[2*h+y],columns[3*h+y]);
        }
    }

    private static void ReadGizTree(ReadOnlySpan<byte> data,Span<byte> result,int stride,int h,int masked,CancellationToken token)
    {
        Need(data.Length>=5);
        int table=U(data,0);
        Need(table>=5 && (table-2)%3==0 && table<=data.Length);
        int[] branches=new int[(table-2)*2/3];
        for(int i=0,pos=2;i<branches.Length;i+=2,pos+=3)
        {
            int group=U(data,pos)|(data[pos+2]<<16);
            for(int n=0;n<2;n++)
            {
                int code=(group>>(12*n))&0xFFF;
                if(code<2048)
                {
                    Need(code>=2 && (code&1)==0 && (code-2)/2<branches.Length-1);
                    code=(code-2)/2;
                }
                branches[i+n]=code;
            }
        }
        var encoded=new GizWords(data[table..],branches);
        byte[] values=new byte[8192];
        int w=stride*8;
        for(int x=0;x<stride;x++)
        {
            token.ThrowIfCancellationRequested();
            int left=(2*x)&3,right=(left+1)&3;
            for(int half=0;half<2;half++)
            {
                int bank=left+half;
                for(int c=0;c<4;c++)
                {
                    if((masked&(1<<c))!=0)continue;
                    int start=c*2048+bank*512;
                    for(int y=0;y<h;)
                    {
                        int op=encoded.Symbol();
                        int dst=start+y;
                        if(op<16)
                        {
                            values[dst]=(byte)op;
                            y++;
                            continue;
                        }
                        int run=encoded.Symbol()+2;
                        Need(op<=24 && run<=h-y);
                        if(op<18)values.AsSpan(dst,run).Fill(op==16?(byte)0:(byte)15);
                        else
                        {
                            int source=op switch {
                                18 or 19=>dst-(op-17),
                                >=20 and <=22=>dst-2048*(op-19),
                                _=>c*2048+((bank-(op-22))&3)*512+y
                            };
                            Need(source>=0 && source<=values.Length-run);
                            for(int i=0;i<run;i++)values[dst+i]=values[source+i];
                        }
                        y+=run;
                    }
                }
            }
            for(int y=0;y<h;y++)
            {
                int a=left*512+y,b=right*512+y;
                WriteGizOctet(result.Slice(y*w+8*x,8),
                    values[a]*16+values[b],values[a+2048]*16+values[b+2048],
                    values[a+4096]*16+values[b+4096],values[a+6144]*16+values[b+6144]);
            }
        }
    }

    private static void WriteGizOctet(Span<byte> output,int a,int b,int c,int d)
    {
        for(int i=0;i<8;i++)
        {
            int shift=7-i;
            output[i]=(byte)(((a>>shift)&1)|(((b>>shift)&1)<<1)|(((c>>shift)&1)<<2)|(((d>>shift)&1)<<3));
        }
    }

    private ref struct GizWords(ReadOnlySpan<byte> data,ReadOnlySpan<int> nodes)
    {
        private readonly ReadOnlySpan<byte> input=data;
        private readonly ReadOnlySpan<int> tree=nodes;
        private int at,residue,word;

        internal int Symbol()
        {
            int node=tree.Length-2;
            for(int depth=0;depth<64;depth++)
            {
                if(residue==0)
                {
                    word=ReadWord(input,ref at);
                    residue=16;
                }
                int child=tree[node+((word>>--residue)&1)];
                if(child>=2048)return child&255;
                node=child;
            }
            throw new InvalidDataException("ADVIZ 位树含无效循环。");
        }
    }
}
