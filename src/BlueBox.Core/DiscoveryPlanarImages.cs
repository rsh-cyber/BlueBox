using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadDiscoveryPlanes(byte[] bytes,bool animate,CancellationToken token)
    {
        Need(bytes.Length>60);
        int cells=U(bytes,8),h=U(bytes,10),w=8*cells,samples=PixelCount(w,h)/8;
        bool horizontal=(bytes[0]&1)!=0;
        Span<byte> palette=stackalloc byte[64];
        for(int i=0;i<16;i++)
        {
            palette[4*i]=(byte)(17*bytes[14+3*i]);
            palette[4*i+1]=(byte)(17*bytes[12+3*i]);
            palette[4*i+2]=(byte)(17*bytes[13+3*i]);
            palette[4*i+3]=255;
        }
        var planes=new uint[samples];
        var bank=new uint[4*260];
        Span<int> heads=stackalloc int[4];
        heads.Clear();
        for(int read=60,outAt=0;outAt<samples;)
        {
            token.ThrowIfCancellationRequested();
            Need(read<bytes.Length);
            int command=bytes[read++],group=command>>6;
            int count=(command&31)+1,bankPos=260*group;
            Need(count<=samples-outAt);
            int pattern=group==0?1:1<<(group-1);
            if((command&32)==0)
            {
                if(group==0)
                {
                    for(int n=0;n<count;n++)
                    {
                        Need(read<=bytes.Length-4);
                        uint word=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(read));
                        read+=4;
                        bank[heads[0]]=word;
                        heads[0]=(heads[0]+1)&255;
                        Add(word);
                    }
                }
                else
                {
                    int start=bankPos+heads[group],initial=Math.Min(pattern,count);
                    for(int n=0;n<initial;n++)
                    {
                        Need(read<=bytes.Length-4);
                        uint word=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(read));
                        read+=4;
                        bank[start+n]=word;
                        Add(word);
                    }
                    for(int n=initial;n<count;n++)Add(bank[start+n%pattern]);
                    heads[group]=(heads[group]+pattern)&255;
                }
            }
            else if(group==0)
            {
                for(int n=0;n<count;n++)
                {
                    Need(read<bytes.Length);
                    Add(bank[bytes[read++]]);
                }
            }
            else
            {
                Need(read<bytes.Length);
                int first=bytes[read++],index=first;
                for(int n=0;n<count;n++)
                {
                    Add(bank[bankPos+index++]);
                    if(n%pattern==pattern-1)index=first;
                    else if((index&(pattern-1))==0)index-=pattern;
                }
            }

            void Add(uint pixels)
            {
                int destination=horizontal?outAt:(outAt%h)*cells+outAt/h;
                planes[destination]=pixels;
                outAt++;
            }
        }
        int offset=0,limit=samples;
        if(animate)
        {
            Need(samples>=4);
            int frames=((int)planes[2]&255)|(((int)planes[3]&255)<<8);
            Need(frames is >0 and <=1024);
            w=32;h=32*frames;
            offset=6+22*frames;
            limit=PixelCount(w,h)/8;
            Need(limit<=samples && offset<=limit);
        }
        var indices=new byte[8*limit];
        for(int i=0;i<limit-offset;i++)
        {
            uint p=planes[offset+i];
            for(int bit=0;bit<8;bit++)
            {
                uint m=p>>(7-bit);
                indices[8*i+bit]=(byte)((m&1)|((m>>7)&2)|((m>>14)&4)|((m>>21)&8));
            }
        }
        return IndexedColors(w,h,indices,palette,token);
    }
}
