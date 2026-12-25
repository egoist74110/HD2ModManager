using System.Buffers.Binary;
using System.Text;

namespace HD2SourceMigration.IasConversion;

/// <summary>Offers just the world pass used by the anime materials. No changes to UI,
/// transparency, global textures, or any original layer definition.</summary>
public static class AnimeWorldLayer
{
    public const string Pass = "lhd2_073_e13_opaque_world";

    private sealed class Config(byte[] source)
    {
        private int Word(int p)
        {
            if (p<0 || p>source.Length-4) throw new InvalidDataException("Invalid config offset");
            return BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(p));
        }

        private string Text(int p)
        {
            if (p<0 || p>=source.Length) throw new InvalidDataException("Invalid string offset");
            int end=Array.IndexOf(source,(byte)0,p);
            if (end<0) throw new InvalidDataException("Unterminated config string");
            return Encoding.UTF8.GetString(source,p,end-p);
        }

        private int[] Items(int start,int count,int stride)
        {
            if (start<0 || count<0 || start>source.Length || count>(source.Length-start)/stride)
                throw new InvalidDataException("Invalid config array");
            return Enumerable.Range(0,count).Select(i=>start+stride*i).ToArray();
        }

        private int Field(int obj,string name,int kind,bool optional=false)
        {
            int match=-1;
            foreach (int field in Items(obj+4,Word(obj),12))
            {
                if (Text(Word(field))!=name) continue;
                if (match!=-1 || Word(field+4)!=kind) throw new InvalidDataException("Ambiguous config field "+name);
                match=field+8;
            }
            return match<0 && !optional ? throw new InvalidDataException("Missing config field "+name) : match;
        }

        public string? Label(int obj,string name)
        {
            int field=Field(obj,name,4,true);
            return field<0 ? null : Text(Word(field));
        }

        public (int Reference,List<int> Layers) Default()
        {
            int reference=Field(Word(Field(8,"layer_configs",6)),"default",5);
            int array=Word(reference);
            if (Word(array)!=6) throw new InvalidDataException("Unexpected layer array type");
            return (reference,Items(array+8,Word(array+4),4).Select(Word).ToList());
        }
    }

    public static byte[] Create(byte[] original)
    {
        var config=new Config(original);
        var (reference,layers)=config.Default();
        int[] anchors=Enumerable.Range(0,layers.Count)
            .Where(i=>config.Label(layers[i],"resource_generator")=="post_low_pass").ToArray();
        if (anchors.Length!=1 || layers.Any(o=>config.Label(o,"name")==Pass))
            throw new InvalidDataException("无法唯一定位后处理入口，或世界通道已存在。");
        foreach (var key in new[]{"hdr0_fullres","depth_stencil_buffer","current_exposure","hdr0_div4_fullres"})
            if (original.AsSpan().IndexOf(Encoding.UTF8.GetBytes(key+"\0"))<0)
                throw new InvalidDataException("Missing world input "+key);

        using var stream=new MemoryStream();
        stream.Write(original);
        using var writer=new BinaryWriter(stream,Encoding.UTF8,true);
        int Words(params int[] values)
        {
            int pos=checked((int)stream.Position);
            foreach (int value in values) writer.Write(value);
            return pos;
        }
        int String(string value)
        {
            int pos=checked((int)stream.Position);
            writer.Write(Encoding.UTF8.GetBytes(value+"\0"));
            while (stream.Position%4!=0) writer.Write((byte)0);
            return pos;
        }
        int name=String(Pass);
        int layer=Words(7,
            String("name"),4,name,
            String("profiling_scope"),4,name,
            String("sort"),4,String("BACK_FRONT"),
            String("max_resolve_count"),2,1,
            String("render_targets"),5,Words(4,1,String("hdr0_fullres")),
            String("depth_stencil_target"),4,String("depth_stencil_buffer"),
            String("input_resources"),5,Words(4,2,String("current_exposure"),String("hdr0_div4_fullres")));
        layers.Insert(anchors[0],layer);
        int replacement=Words([6,layers.Count,..layers]);
        stream.Position=reference;
        writer.Write(replacement);
        var result=stream.ToArray();
        var check=new Config(result);
        if (!check.Default().Layers.SequenceEqual(layers) || check.Label(layer,"name")!=Pass)
            throw new InvalidDataException("World pass round trip failed");
        return result;
    }
}
