using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void QlieFrameDirectory(DirectoryReader reader)
    {
        long at=16;
        int unnamed=0;
        while(at<=reader.Length-16)
        {
            var group=reader.Read(at,16);
            at+=16;
            if(At(group,"abdata"u8))
            {
                AddEntry(AssetOrdinal(reader.Stem,unnamed++,1)+".dat");
            }
            else if(At(group,"abimage10\0"u8) || At(group,"absound10\0"u8))
            {
                int count=reader.Byte(at++);
                string role=At(group,"abimage10\0"u8)?"image":"audio";
                for(int i=0;i<count;i++)AddMember(role);
            }
            else
            {
                int end=Array.IndexOf(group,(byte)0);
                if(end<0)end=group.Length;
                var bytes=group.AsSpan(0,end);
                string marker="unknown";
                bool printable=true;
                foreach(byte value in bytes)printable&=value is >=32 and <127;
                if(printable)marker=Encoding.ASCII.GetString(bytes).Trim();
                reader.Add(AssetOrdinal(reader.Stem,unnamed++,1)+"#"+SafeQlieName(marker),at,reader.Length-at,role:"unparsed");
                return;
            }
        }

        void AddMember(string role)
        {
            var id=reader.Read(at,16);
            at+=16;
            string tag=CString(id,encoding:Encoding.ASCII);
            string name;
            if(tag=="abimgdat15")
            {
                uint version=reader.Dword(at);at+=4;
                name=ReadName(wide:true);
                string fallback=ReadName(wide:false,decode:name.Length==0);
                if(name.Length==0)name=fallback;
                at+=version==2?30:18;
            }
            else if(tag=="absnddat12")
            {
                at+=4;
                name=ReadName(wide:true);
                at+=7;
            }
            else
            {
                name=ReadName(wide:false);
                if(tag is not ("abimgdat10" or "absnddat10"))
                {
                    int extra=reader.Word(at);
                    at+=2L+extra;
                    if(tag=="abimgdat13")at+=12;
                    else if(tag=="abimgdat14")at+=76;
                }
                at++;
            }
            AddEntry(name.Length==0?AssetOrdinal(reader.Stem,unnamed++,1):SafeQlieName(name),true,role);
        }

        string ReadName(bool wide,bool decode=true)
        {
            int size=reader.Word(at)*(wide?2:1);
            at+=2;
            Check(size<=2048 && at<=reader.Length-size);
            if(size==0)return "";
            var bytes=reader.Read(at,size);
            at+=size;
            if(!decode)return "";
            var value=wide?Unicode.GetString(bytes):Japanese.GetString(bytes,0,TerminatedLength(bytes));
            return value.TrimEnd('\0');
        }

        void AddEntry(string name,bool identify=false,string role="")
        {
            long size=reader.Dword(at);
            at+=4;
            Check(size<=reader.Length-at);
            if(size==0 && identify)return;
            var header=reader.Read(at,(int)Math.Min(size,12));
            bool packed=At(header,"1PC"u8) && header.Length>=4 && header[3]==255;
            if(identify && !packed)name=reader.Auto(name,at,size);
            reader.Add(name,at,size,packed?Storage.QliePairs:Storage.Plain,role:role);
            at+=size;
        }
    }

    private static int TerminatedLength(byte[] bytes)
    {
        int length=Array.IndexOf(bytes,(byte)0);
        return length<0?bytes.Length:length;
    }

    private static string SafeQlieName(string name)
    {
        return string.Concat(name.Select(c=>c is ':' or '/' or '\\' or '*' or '?' or '<' or '>' or '"' or '|' || char.IsControl(c)?'_':c));
    }

    private static byte[] RestoreQliePairs(byte[] data,CancellationToken token)
    {
        Check(data.Length>=12);
        int width=(data[4]&1)!=0?2:4;
        int outputLength=OutputLength(U32(data.AsSpan(8)));
        byte[] output=new byte[outputLength];
        Span<byte> left=stackalloc byte[256],right=stackalloc byte[256],stack=stackalloc byte[256];
        int read=12,write=0;
        while(read<data.Length)
        {
            token.ThrowIfCancellationRequested();
            for(int i=0;i<256;i++)left[i]=(byte)i;
            for(int symbol=0;symbol<256;)
            {
                int total=Read()+1;
                if(total>128)
                {
                    symbol+=total-128;
                    if(symbol>=256)break;
                    total=1;
                }
                Check(total<=256-symbol);
                for(int n=0;n<total;n++,symbol++)
                {
                    left[symbol]=(byte)Read();
                    if(left[symbol]!=symbol)right[symbol]=(byte)Read();
                }
            }
            Check(read<=data.Length-width);
            uint roots=width==2?(uint)U16(data.AsSpan(read)):U32(data.AsSpan(read));
            read+=width;
            Check(roots<=data.Length-read);
            for(int i=0;i<(int)roots;i++)
            {
                int pending=0;
                stack[pending++]=(byte)Read();
                while(pending>0)
                {
                    int next=stack[--pending];
                    if(left[next]==next)
                    {
                        Check(write<outputLength);
                        if((write&0xffff)==0)token.ThrowIfCancellationRequested();
                        output[write++]=(byte)next;
                    }
                    else
                    {
                        Check(pending<=stack.Length-2);
                        stack[pending++]=right[next];
                        stack[pending++]=left[next];
                    }
                }
            }
        }
        Check(write==outputLength);
        return output;

        int Read()
        {
            Check(read<data.Length);
            return data[read++];
        }
    }
}
