using System.Runtime.InteropServices;

namespace BlueBox.Core;

// The Windows cabinet codec works on a read-only stream. Archive names are never passed to it as paths.
internal static class WindowsCabinet
{
    private static readonly IntPtr Abort=new(-1);

    internal static byte[][] Expand(Stream cabinet,long cabinetLength,IReadOnlyList<CabinetItem> items,CancellationToken token)
    {
        byte[][] output=new byte[items.Count][];
        byte[] transfer=new byte[65536];
        var inputPositions=new Dictionary<IntPtr,long>();
        const int firstOutput=65536;
        int nextInput=0,nextItem=0;
        int[] written=new int[items.Count];
        bool[] complete=new bool[items.Count];
        IntPtr error=Marshal.AllocHGlobal(12);
        IntPtr context=IntPtr.Zero;
        Allocate allocate=n=>{
            try{return Marshal.AllocHGlobal(checked((int)n));}
            catch(Exception ex) when(ex is OutOfMemoryException or OverflowException){return IntPtr.Zero;}
        };
        Free free=Marshal.FreeHGlobal;
        Open open=(name,_,_)=>{
            if(token.IsCancellationRequested || Marshal.PtrToStringAnsi(name)!="contents.cab" || nextInput>=firstOutput-1)
                return Abort;
            var handle=new IntPtr(++nextInput);
            inputPositions.Add(handle,0);
            return handle;
        };
        Transfer read=(file,address,bytes)=>{
            if(token.IsCancellationRequested || !inputPositions.TryGetValue(file,out long position) ||
                bytes>transfer.Length)return uint.MaxValue;
            try
            {
                cabinet.Position=position;
                int requested=(int)Math.Min(bytes,Math.Max(0,cabinetLength-position));
                int length=cabinet.Read(transfer,0,requested);
                inputPositions[file]=position+length;
                Marshal.Copy(transfer,0,address,length);
                return (uint)length;
            }
            catch(IOException){return uint.MaxValue;}
        };
        Transfer write=(file,address,bytes)=>{
            long index=file.ToInt64()-firstOutput;
            if(token.IsCancellationRequested || index<0 || index>=output.Length ||
                output[index] is not {} current || complete[index] || bytes>current.Length-written[index])return uint.MaxValue;
            Marshal.Copy(address,current,written[index],(int)bytes);
            written[index]+=(int)bytes;
            return bytes;
        };
        Close close=file=>inputPositions.Remove(file) || file.ToInt64()>=firstOutput?0:-1;
        Seek seek=(file,distance,origin)=>{
            if(token.IsCancellationRequested || !inputPositions.TryGetValue(file,out long position) || (uint)origin>2)
                return -1;
            long destination=(origin==0?0:origin==1?position:cabinetLength)+distance;
            if(destination is <0 or >int.MaxValue)return -1;
            inputPositions[file]=destination;
            return (int)destination;
        };
        Notify notify=(int kind,ref Notice notification)=>{
            if(token.IsCancellationRequested)return Abort;
            if(kind==2)
            {
                int index=nextItem++;
                string? name=(notification.Attributes&0x80)!=0?Marshal.PtrToStringUTF8(notification.Name):
                    Marshal.PtrToStringAnsi(notification.Name);
                if(index>=items.Count || notification.Size!=items[index].Size || name?.Replace('\\','/')!=items[index].Name)
                    return Abort;
                try{output[index]=new byte[notification.Size];}
                catch(OutOfMemoryException){return Abort;}
                return new IntPtr(firstOutput+index);
            }
            if(kind==3)
            {
                long index=notification.Handle.ToInt64()-firstOutput;
                if(index<0 || index>=output.Length || output[index] is not {} data || written[index]!=data.Length)
                    return Abort;
                complete[index]=true;
                return new IntPtr(1);
            }
            if(kind is 1 or 4)return Abort;
            return IntPtr.Zero;
        };
        try
        {
            Marshal.WriteInt32(error,0,0);Marshal.WriteInt32(error,4,0);Marshal.WriteInt32(error,8,0);
            context=FDICreate(allocate,free,open,read,write,close,seek,-1,error);
            if(context==IntPtr.Zero)throw new InvalidDataException("无法初始化 Windows Cabinet 解码器");
            bool ok=FDICopy(context,"contents.cab","",0,notify,IntPtr.Zero,IntPtr.Zero);
            token.ThrowIfCancellationRequested();
            if(!ok || nextItem!=items.Count || complete.Any(finished=>!finished))
                throw new InvalidDataException($"CAB 条目、分卷或解压校验失败（{Marshal.ReadInt32(error)}）");
            return output;
        }
        finally
        {
            if(context!=IntPtr.Zero)FDIDestroy(context);
            Marshal.FreeHGlobal(error);
            GC.KeepAlive(allocate);GC.KeepAlive(free);GC.KeepAlive(open);GC.KeepAlive(read);
            GC.KeepAlive(write);GC.KeepAlive(close);GC.KeepAlive(seek);GC.KeepAlive(notify);
        }
    }

    internal static System.Text.Encoding AnsiEncoding()=>
        System.Text.Encoding.GetEncoding((int)GetACP(),System.Text.EncoderFallback.ExceptionFallback,
            System.Text.DecoderFallback.ExceptionFallback);

    [DllImport("kernel32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetACP();

    internal sealed record CabinetItem(string Name,int Size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Notice
    {
        public int Size;
        public IntPtr Name,Disk,Path,Context,Handle;
        public ushort Date,Time,Attributes,SetId,Volume,Folder;
        public int Error;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Allocate(uint bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Free(IntPtr address);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Open(IntPtr name,int flags,int mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint Transfer(IntPtr file,IntPtr address,uint bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Close(IntPtr file);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Seek(IntPtr file,int distance,int origin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Notify(int kind,ref Notice notice);

    [DllImport("cabinet.dll",CallingConvention=CallingConvention.Cdecl,ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr FDICreate(Allocate alloc,Free free,Open open,Transfer read,Transfer write,Close close,Seek seek,int cpu,IntPtr error);
    [DllImport("cabinet.dll",CallingConvention=CallingConvention.Cdecl,ExactSpelling=true,CharSet=CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool FDICopy(IntPtr context,string cabinet,string folder,int flags,Notify notify,IntPtr decrypt,IntPtr state);
    [DllImport("cabinet.dll",CallingConvention=CallingConvention.Cdecl,ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool FDIDestroy(IntPtr context);
}

internal static partial class LegacyArchives
{
    private static void CabinetIndex(DirectoryReader r)
    {
        var header=r.Read(0,36);
        long total=U32(header.AsSpan(8));
        long index=U32(header.AsSpan(16));
        int folds=U16(header.AsSpan(26)),files=Count(U16(header.AsSpan(28))),flags=U16(header.AsSpan(30));
        Check(total<=r.Length && total<=int.MaxValue && index>=36 && index<total &&
            header[24]==3 && header[25]==1 && folds>0 && (flags&~4)==0);
        long folder=36;
        int extra=0;
        if((flags&4)!=0)
        {
            byte[] reserve=r.Read(36,4);
            folder=40+U16(reserve);extra=reserve[2];
        }
        Check(folder+folds*(8L+extra)<=index);
        long dataStart=r.Length;
        for(int i=0;i<folds;i++)
        {
            long head=folder+(8L+extra)*i,position=r.Dword(head);
            Check(position>=index && position<=total-8 && (r.Word(head+6)&15)<=3);
            dataStart=Math.Min(dataStart,position);
        }
        long expanded=0;
        var ansi=WindowsCabinet.AnsiEncoding();
        for(int i=0;i<files;i++)
        {
            Check(index+17<=dataStart);
            byte[] row=r.Read(index,16);
            int size=checked((int)U32(row)),ordinal=U16(row.AsSpan(8)),attrs=U16(row.AsSpan(14));
            Check(ordinal<folds && (expanded+=size)<=LegacyCompression.MaxOutput);
            byte[] raw=r.Read(index+16,(int)Math.Min(1025,dataStart-index-16));
            int length=Array.IndexOf(raw,(byte)0);
            Check(length>0);
            string name=((attrs&0x80)!=0?Utf8:ansi).GetString(raw,0,length);
            r.Add(name,index,16+length+1,Storage.CabinetEntry,size);
            index+=16+length+1;
        }
    }
}
