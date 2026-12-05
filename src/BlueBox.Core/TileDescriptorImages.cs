using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private sealed record TilePixels(int Width,int Height,byte[] Bgra);

    internal static (byte[] Body,string Ext) ReadMalieDzi(byte[] source,string origin,CancellationToken token)
    {
        using var text=new StringReader(new UTF8Encoding(false,true).GetString(source));
        Need(text.ReadLine()=="DZI");
        var (width,height)=Pair(text.ReadLine());
        int pixels=PixelCount(width,height);
        Need(int.TryParse(text.ReadLine(),NumberStyles.None,CultureInfo.InvariantCulture,out int levels) && levels is >0 and <=64);
        string texture=SafeFiles.Child(origin,"tex");
        Need(Directory.Exists(texture) && !File.GetAttributes(texture).HasFlag(FileAttributes.ReparsePoint));
        byte[] canvas=new byte[4*pixels];
        int right=0,bottom=0;
        for(int level=0;level<levels;level++)
        {
            var (columns,rows)=Pair(text.ReadLine());
            Need((long)columns*rows<=16384);
            for(int y=0;y<rows;y++)
            {
                token.ThrowIfCancellationRequested();
                string? line=text.ReadLine();
                Need(line!=null);
                var tiles=line!.TrimEnd().Split(',');
                Need(tiles.Length<=columns || tiles.Skip(columns).All(string.IsNullOrEmpty));
                if(level!=0)continue;
                for(int x=0;x<Math.Min(columns,tiles.Length);x++)
                {
                    if(tiles[x].Length==0)continue;
                    int tx=256*x,ty=256*y;
                    Need(tx<width && ty<height);
                    string partial=SafeFiles.Child(texture,tiles[x]);
                    string parent=Path.GetDirectoryName(partial)!;
                    NeedDirectoryChain(texture,parent);
                    var found=Directory.EnumerateFiles(parent).Where(path=>
                        Path.GetFileNameWithoutExtension(path).Equals(Path.GetFileName(partial),StringComparison.OrdinalIgnoreCase) &&
                        !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)).Take(2).ToArray();
                    if(found.Length!=1)throw new InvalidDataException("DZI 图块缺失或有多个同名文件："+tiles[x]);
                    var tile=ReadTile(found[0],token);
                    var (w,h)=PlaceTile(canvas,width,height,tx,ty,tile,0,0,tile.Width,tile.Height,token);
                    right=Math.Max(right,tx+w);bottom=Math.Max(bottom,ty+h);
                }
            }
        }
        Need(right>0 && bottom>0);
        if(right==width && bottom==height)return Encode(width,height,canvas,token);
        byte[] cropped=new byte[right*bottom*4];
        for(int y=0;y<bottom;y++)
        {
            token.ThrowIfCancellationRequested();
            canvas.AsSpan(y*width*4,right*4).CopyTo(cropped.AsSpan(y*right*4));
        }
        return Encode(right,bottom,cropped,token);

        static (int,int) Pair(string? line)
        {
            Need(line!=null);
            var fields=line!.Split(',');
            Need(fields.Length>=2);
            Need(int.TryParse(fields[0],NumberStyles.None,CultureInfo.InvariantCulture,out int a) && a is >0 and <=65535);
            Need(int.TryParse(fields[1],NumberStyles.None,CultureInfo.InvariantCulture,out int b) && b is >0 and <=65535);
            return (a,b);
        }
    }

    internal static (byte[] Body,string Ext) ReadJamDividedPicture(byte[] input,string origin,CancellationToken token)
    {
        Need(input.Length>=48 && input.AsSpan().StartsWith("Divided Picture"u8) && I(input,16)==1);
        int version=I(input,20),info=I(input,24),infoBytes=I(input,28),list=I(input,32),namesBytes=I(input,36),layout=I(input,40);
        Need(version is 1 or 2 && info>=48 && infoBytes>=4 && info<=input.Length-infoBytes &&
            list>=48 && namesBytes>=34 && list<=input.Length-namesBytes && layout>=48 && layout<=input.Length-8);
        int w=U(input,info),h=U(input,info+2),pixels=PixelCount(w,h),names=U(input,list);
        Need(names>0 && namesBytes==2+32*names);
        int count=I(input,layout),tileSize=I(input,layout+4),record=version==1?38:42;
        Need(count is >0 and <=16384 && tileSize is >0 and <=4096 && (long)count*record<=input.Length-layout-8);
        var references=new string[names];
        for(int i=0;i<names;i++)
        {
            var field=input.AsSpan(list+2+32*i,32);
            int end=field.IndexOf((byte)0);
            string value=DataJson.Japanese.GetString(end<0?field:field[..end]);
            if(value.StartsWith(".\\",StringComparison.Ordinal))value=value[2..];
            references[i]=SafeFiles.Child(origin,value);
        }
        byte[] canvas=new byte[4*pixels];
        int last=-1;
        TilePixels? previous=null;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            int at=layout+8+record*i;
            var tile=input.AsSpan(at,record);
            int file=U(tile,32),x=U(tile,34),y=U(tile,36);
            int tileW=record==38?tileSize:U(tile,38),tileH=record==38?tileSize:U(tile,40);
            Need(file<references.Length && x<w && y<h && tileW>0 && tileH>0 && tileW<=tileSize && tileH<=tileSize);
            if(file!=last)
            {
                NeedDirectoryChain(origin,Path.GetDirectoryName(references[file])!);
                previous=ReadTile(references[file],token);
                last=file;
            }
            var loaded=previous!;
            float u=BinaryPrimitives.ReadSingleLittleEndian(tile),v=BinaryPrimitives.ReadSingleLittleEndian(tile[16..]);
            Need(float.IsFinite(u) && float.IsFinite(v) && u is >=0 and <1 && v is >=0 and <1);
            int sourceX=(int)(u*loaded.Width),sourceY=(int)(v*loaded.Height);
            PlaceTile(canvas,w,h,x,y,loaded,sourceX,sourceY,tileW,tileH,token);
        }
        return Encode(w,h,canvas,token);
    }

    private static (int,int) PlaceTile(byte[] output,int width,int height,int x,int y,TilePixels src,int sx,int sy,int w,int h,CancellationToken token)
    {
        Need(sx>=0 && sy>=0 && w<=src.Width-sx && h<=src.Height-sy);
        w=Math.Min(w,width-x);h=Math.Min(h,height-y);
        for(int row=0;row<h;row++)
        {
            token.ThrowIfCancellationRequested();
            src.Bgra.AsSpan(((sy+row)*src.Width+sx)*4,4*w)
                .CopyTo(output.AsSpan(((y+row)*width+x)*4,4*w));
        }
        return (w,h);
    }

    private static void NeedDirectoryChain(string root,string directory)
    {
        var at=Path.GetFullPath(directory);
        var top=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        while(!at.Equals(top,StringComparison.OrdinalIgnoreCase))
        {
            Need(SafeFiles.Within(at,top)&&Directory.Exists(at) && !File.GetAttributes(at).HasFlag(FileAttributes.ReparsePoint));
            at=Path.GetDirectoryName(at)!;
        }
    }

    private static TilePixels ReadTile(string file,CancellationToken token)
    {
        var info=new FileInfo(file);
        Need(info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length is >=14 and <=MaxBytes);
        using var input=File.OpenRead(file);
        byte[] header=new byte[(int)Math.Min(96,input.Length)];
        input.ReadExactly(header);
        string ext=Path.GetExtension(file).ToLowerInvariant();
        if(ext==".tga")
        {
            input.Position=0;
            byte[] bytes=new byte[(int)input.Length];input.ReadExactly(bytes);
            var decoded=TargaImage.Decode(bytes,token);
            return new(decoded.Width,decoded.Height,decoded.Bgra);
        }
        string? tag=WrappedPictures.Candidate(header,ext,input.Length);
        Need(tag is "PNG" or "JPEG" or "BMP" or "MGF");
        var picture=WrappedPictures.Decode(file,tag!,token);
        return new(picture.Width,picture.Height,picture.Pixels);
    }
}
