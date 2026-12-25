using System.Text;

namespace Jichuan.Core.Bt;

/// <summary>Bencode 编解码器。字典按字节序排序编码，保证 info dict 哈希可复现。</summary>
public static class Bencode
{
    public static object Decode(byte[] data, out int consumed)
    {
        int i = 0;
        var v = Parse(data, ref i);
        consumed = i;
        return v;
    }

    private static object Parse(byte[] d, ref int i)
    {
        if (i >= d.Length) throw new FormatException("bencode: unexpected end");
        byte c = d[i];
        if (c == (byte)'i')
        {
            i++;
            int s = i;
            while (i < d.Length && d[i] != (byte)'e') i++;
            var txt = Encoding.ASCII.GetString(d, s, i - s);
            i++;
            return long.Parse(txt);
        }
        if (c == (byte)'l')
        {
            i++;
            var list = new List<object>();
            while (i < d.Length && d[i] != (byte)'e') list.Add(Parse(d, ref i));
            i++;
            return list;
        }
        if (c == (byte)'d')
        {
            i++;
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            while (i < d.Length && d[i] != (byte)'e')
            {
                var key = (byte[])Parse(d, ref i);
                var val = Parse(d, ref i);
                dict[Encoding.Latin1.GetString(key)] = val;
            }
            i++;
            return dict;
        }
        if (c >= (byte)'0' && c <= (byte)'9')
        {
            int s = i;
            while (i < d.Length && d[i] != (byte)':') i++;
            int len = int.Parse(Encoding.ASCII.GetString(d, s, i - s));
            i++;
            if (len < 0 || i + len > d.Length) throw new FormatException("bencode: bad string length");
            var bytes = new byte[len];
            Array.Copy(d, i, bytes, 0, len);
            i += len;
            return bytes;
        }
        throw new FormatException($"bencode: unexpected byte 0x{c:X2} at {i}");
    }

    public static byte[] Encode(object obj)
    {
        using var ms = new MemoryStream();
        Write(obj, ms);
        return ms.ToArray();
    }

    private static void Write(object obj, Stream s)
    {
        switch (obj)
        {
            case long l:
                s.WriteByte((byte)'i');
                s.Write(Encoding.ASCII.GetBytes(l.ToString()));
                s.WriteByte((byte)'e');
                break;
            case int n:
                Write((long)n, s);
                break;
            case byte[] bytes:
                s.Write(Encoding.ASCII.GetBytes(bytes.Length + ":"));
                s.Write(bytes);
                break;
            case string str:
                Write(Encoding.UTF8.GetBytes(str), s);
                break;
            case List<object> list:
                s.WriteByte((byte)'l');
                foreach (var x in list) Write(x, s);
                s.WriteByte((byte)'e');
                break;
            case Dictionary<string, object> dict:
                s.WriteByte((byte)'d');
                foreach (var kv in dict.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    Write(Encoding.Latin1.GetBytes(kv.Key), s);
                    Write(kv.Value, s);
                }
                s.WriteByte((byte)'e');
                break;
            default:
                throw new NotSupportedException($"bencode encode: {obj.GetType().Name}");
        }
    }

    /// <summary>顶层字典中某个 key 的原始字节范围（用于取原始 info dict 算哈希）。</summary>
    public static (int Off, int Len) FindTopLevelRange(byte[] data, string key)
    {
        int i = 0;
        if (data[i] != (byte)'d') throw new FormatException("not a dict");
        i++;
        while (i < data.Length && data[i] != (byte)'e')
        {
            var k = (byte[])Parse(data, ref i);
            var keyStr = Encoding.Latin1.GetString(k);
            int vStart = i;
            Parse(data, ref i);
            if (keyStr == key) return (vStart, i - vStart);
        }
        throw new KeyNotFoundException(key);
    }
}
