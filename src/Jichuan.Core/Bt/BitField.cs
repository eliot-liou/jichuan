namespace Jichuan.Core.Bt;

/// <summary>分片位图（MSB 优先，符合 BEP-3）。</summary>
public sealed class BitField
{
    public byte[] Bytes { get; }
    public int Length { get; }

    public BitField(int length)
    {
        Length = length;
        Bytes = new byte[(length + 7) / 8];
    }

    public BitField(byte[] bytes, int length)
    {
        Length = length;
        Bytes = bytes;
    }

    public bool this[int i]
    {
        get => i >= 0 && i < Length && (Bytes[i >> 3] & (1 << (7 - (i & 7)))) != 0;
        set
        {
            if (i < 0 || i >= Length) return;
            if (value) Bytes[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            else Bytes[i >> 3] &= (byte)~(1 << (7 - (i & 7)));
        }
    }

    public int HaveCount
    {
        get
        {
            int c = 0;
            for (int i = 0; i < Length; i++) if (this[i]) c++;
            return c;
        }
    }

    public bool Complete => HaveCount == Length;

    /// <summary>可发送的字节：正好 (Length+7)/8 字节。</summary>
    public byte[] ToBytes()
    {
        var b = new byte[(Length + 7) / 8];
        Array.Copy(Bytes, b, Math.Min(b.Length, Bytes.Length));
        return b;
    }

    public static BitField FromBytes(byte[] bytes, int length)
    {
        var bf = new BitField(length);
        Array.Copy(bytes, bf.Bytes, Math.Min(bytes.Length, bf.Bytes.Length));
        return bf;
    }
}
