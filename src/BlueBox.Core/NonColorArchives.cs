using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const uint NonColorStamp=0x26aca46e,AcvStamp=0x8b6a4e5f;
    private static readonly Lazy<NonColorCatalog> NonColorNames=new(NonColorCatalog.Load);
    private readonly record struct NcSlot(ulong Hash,byte Flags,uint Offset,uint Stored,uint Expanded);
    private sealed record NcPlan(List<Entry> Entries,int ValidPacks,int Named,int RawNamed);

    internal static bool IsNonColor(string tag)=>tag is "ACV" or "ARC/noncolor" or "DAT/MINATO";

    private static long NonColorCount(ReadOnlySpan<byte> head,string tag)
    {
        if(tag=="ACV")return head.Length>=8?U32(head[4..])^AcvStamp:0;
        return (tag=="DAT/MINATO"?BinaryPrimitives.ReadUInt32BigEndian(head):U32(head))^NonColorStamp;
    }

    private static void ReadNonColor(DirectoryReader reader,string tag)
    {
        bool minato=tag=="DAT/MINATO",acv=tag=="ACV";
        int rowSize=minato?17:21,start=acv?8:4;
        int count=Count(NonColorCount(reader.Read(0,start),tag));
        long end=start+rowSize*(long)count;
        var directory=reader.Read(start,count*rowSize);
        var slots=new NcSlot[count];
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row=directory.AsSpan(i*rowSize,rowSize);
            int shift=minato?4:8;
            ulong hash=minato?BinaryPrimitives.ReadUInt32BigEndian(row):BinaryPrimitives.ReadUInt64LittleEndian(row);
            uint key=(uint)hash;
            uint pos=ReadNcWord(row[(shift+1)..],minato)^key^(acv?AcvStamp:0);
            slots[i]=new(hash,(byte)(row[shift]^key),pos,ReadNcWord(row[(shift+5)..],minato)^key,
                ReadNcWord(row[(shift+9)..],minato)^key);
        }
        Check(end<=reader.Length && slots.Any(s=>s.Flags is 0 or 1 or 2 or 6));
        var library=NonColorNames.Value;
        var survey=slots.Where(s=>s.Flags is 0 or 1 or 2 or 6).Select(s=>s.Hash).Distinct().ToArray();
        if(survey.Length>96)survey=Enumerable.Range(0,96).Select(i=>survey[i*(survey.Length-1)/95]).ToArray();

        var options=library.Profiles.Where(p=>p.Minato==minato && survey.Any(h=>!library.Lookup(p,h).IsEmpty))
            .Cast<NonColorCatalog.Profile?>().Append(null);
        NcPlan? best=null;
        bool tied=false;
        foreach(var profile in options)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var plan=NonColorPlan(reader,library,profile,slots,end,minato);
            if(plan.ValidPacks==0 && plan.RawNamed==0)continue;
            if(best==null || plan.ValidPacks>best.ValidPacks ||
                plan.ValidPacks==best.ValidPacks && plan.Named>best.Named)
            {
                best=plan;
                tied=false;
            }
            else if(plan.ValidPacks==best.ValidPacks && plan.Named==best.Named && !SameNcEntries(best.Entries,plan.Entries))
                tied=true;
        }
        if(best==null)throw new InvalidDataException("NonColor 目录未找到能核实的名称范围或完整压缩条目。");
        if(tied)throw new InvalidDataException("NonColor 有多个同分名表方案，条目布局仍待核。");
        reader.Rows.AddRange(best.Entries);
    }

    private static uint ReadNcWord(ReadOnlySpan<byte> bytes,bool bigEndian)=>
        bigEndian?BinaryPrimitives.ReadUInt32BigEndian(bytes):U32(bytes);

    private static NcPlan NonColorPlan(DirectoryReader reader,NonColorCatalog table,NonColorCatalog.Profile? profile,
        NcSlot[] slots,long end,bool minato)
    {
        List<Entry> entries=new(slots.Length);
        int named=0,rawNamed=0,validPacks=0,probe=0;
        for(int i=0;i<slots.Length;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var slot=slots[i];
            var label=profile==null?ReadOnlySpan<byte>.Empty:table.Lookup(profile,slot.Hash);
            bool packed=(slot.Flags&2)!=0;
            string identifier=$"{i:D5}#{slot.Hash:X8}";
            long at=slot.Offset,length=slot.Stored,expanded=slot.Expanded;
            if(!packed && !label.IsEmpty)
            {
                at=(uint)at^NcExtend(label[label.Length>>1],minato);
                length=(uint)length^NcExtend(label[label.Length>>2],minato);
                expanded=(uint)expanded^NcExtend(label[label.Length>>3],minato);
            }
            if(slot.Flags is not (0 or 1 or 2 or 6) || !packed && label.IsEmpty ||
                at<end || at>reader.Length || length>reader.Length-at ||
                (packed && (length<=0 || expanded<=0 || expanded>LegacyCompression.MaxOutput)))
            {
                entries.Add(new(identifier,0,0,Storage.Unsupported));
                continue;
            }

            string name;
            try{name=label.IsEmpty?identifier:CatalogArchives.SafeName(Japanese.GetString(label));}
            catch(Exception ex) when(ex is InvalidDataException or ArgumentException)
            {
                entries.Add(new(identifier,0,0,Storage.Unsupported));
                continue;
            }
            if(!packed)
            {
                named++;
                rawNamed++;
                entries.Add(slot.Flags==0?new(name,at,length):new(name,at,length,Storage.NcName,Buffer:label.ToArray()));
                continue;
            }

            uint key=profile is {Key:>0}?(uint)(slot.Hash^profile.Key):slot.Flags==6?(uint)slot.Hash:0;
            byte[] mask=new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(mask,key);
            var row=new Entry(name,at,length,Storage.NcZlib,(int)expanded,Buffer:mask);
            if(probe<4 && length<=8*1024*1024 && expanded<=8*1024*1024)
            {
                probe++;
                try
                {
                    _=DecodeNc(reader.Read(at,(int)length,LegacyCompression.MaxOutput),row,reader.Cancellation);
                    validPacks++;
                }
                catch(InvalidDataException)
                {
                    entries.Add(row with{Method=Storage.Unsupported});
                    continue;
                }
            }
            if(!label.IsEmpty)named++;
            entries.Add(row);
        }
        return new(entries,validPacks,named,rawNamed);
    }

    private static bool SameNcEntries(List<Entry> left,List<Entry> right)
    {
        for(int i=0;i<left.Count;i++)
        {
            var a=left[i];var b=right[i];
            if((a with {Buffer=null})!=(b with {Buffer=null}) || !a.Buffer.AsSpan().SequenceEqual(b.Buffer))
                return false;
        }
        return true;
    }

    private static uint NcExtend(byte value,bool signed)=>signed?unchecked((uint)(sbyte)value):value;

    private static byte[] DecodeNc(byte[] data,Entry row,CancellationToken token)
    {
        var mask=row.Buffer!;
        if(row.Method==Storage.NcName)
        {
            int chunk=data.Length/mask.Length;
            for(int i=0;i<mask.Length-1;i++)
            {
                token.ThrowIfCancellationRequested();
                var dataPart=data.AsSpan(i*chunk,chunk);
                for(int j=0;j<dataPart.Length;j++)dataPart[j]^=mask[i];
            }
            return data;
        }
        int aligned=data.Length&~3;
        for(int i=0;i<aligned;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]^=mask[i&3];
        }
        Check(data.Length>=6);
        byte[] output=LegacyCompression.Inflate(data,token,row.Expanded);
        Check(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(data.Length-4))==MappedPayload.Adler(output));
        return output;
    }
}
