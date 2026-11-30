using System.Security.Cryptography;
using System.Text;

// Reframes existing upstream RAR5 ciphertext into real volume headers using the
// public RAR5 format description. No compressor or UnRAR code is used. The
// original encrypted bytes and final plaintext checksum are unchanged.
internal static class Rar5VolumeFixture
{
    internal static string Build(string source, string destination, string password, int split = 9973, bool tamperFinalChecksum = false)
    {
        Directory.CreateDirectory(destination);
        byte[] input = File.ReadAllBytes(source);
        int position = 8;
        while (position < input.Length)
        {
            position += 4;
            int headerSize = (int)Vint(input, ref position), headerStart = position;
            int headerEnd = checked(headerStart + headerSize);
            ulong type = Vint(input, ref position), flags = Vint(input, ref position);
            int extraSize = (flags & 1) != 0 ? (int)Vint(input, ref position) : 0;
            int packedSize = (flags & 2) != 0 ? (int)Vint(input, ref position) : 0;
            if (type == 2 && packedSize > split)
            {
                byte[] fields = input[position..headerEnd];
                int cursor = 0;
                ulong fileFlags = Vint(fields, ref cursor);
                Vint(fields, ref cursor); Vint(fields, ref cursor);
                if ((fileFlags & 2) != 0) cursor += 4;
                int crcOffset = (fileFlags & 4) != 0 ? cursor : -1;
                byte[]? hashKey = null;
                int extra = fields.Length - extraSize;
                while (extra < fields.Length)
                {
                    int size = (int)Vint(fields, ref extra), end = extra + size;
                    ulong extraType = Vint(fields, ref extra);
                    if (extraType == 1)
                    {
                        Vint(fields, ref extra);
                        ulong cryptFlags = Vint(fields, ref extra);
                        int lg2 = fields[extra++];
                        byte[] salt = fields[extra..(extra + 16)];
                        if ((cryptFlags & 2) != 0) hashKey = HashKey(password, salt, lg2);
                    }
                    extra = end;
                }
                byte[] cipher = input[headerEnd..(headerEnd + packedSize)];
                int parts = (cipher.Length + split - 1) / split;
                for (int i = 0; i < parts; i++)
                {
                    using var output = File.Create(Path.Combine(destination, $"rar5-encrypted.part{i + 1:00}.rar"));
                    output.Write(input, 0, 8);
                    var main = new List<byte>(); Put(main, 1); Put(main, 0); Put(main, i == 0 ? 1u : 3u); if (i > 0) Put(main, (ulong)i);
                    Header(output, main.ToArray());
                    byte[] segment = cipher[(i * split)..Math.Min(cipher.Length, (i + 1) * split)];
                    byte[] localFields = (byte[])fields.Clone();
                    if (i + 1 < parts && crcOffset >= 0)
                    {
                        byte[] crc = BitConverter.GetBytes(Crc(segment));
                        if (hashKey != null)
                        {
                            byte[] digest = HMACSHA256.HashData(hashKey, crc); Array.Clear(crc);
                            for (int b = 0; b < digest.Length; b++) crc[b % 4] ^= digest[b];
                        }
                        crc.CopyTo(localFields, crcOffset);
                    }
                    if (tamperFinalChecksum && i + 1 == parts && crcOffset >= 0) localFields[crcOffset] ^= 1;
                    var header = new List<byte>(); Put(header, 2); Put(header, flags | (i > 0 ? 8u : 0u) | (i + 1 < parts ? 16u : 0u));
                    if ((flags & 1) != 0) Put(header, (ulong)extraSize);
                    Put(header, (ulong)segment.Length); header.AddRange(localFields);
                    Header(output, header.ToArray()); output.Write(segment);
                    Header(output, new byte[] { 5, 0, (byte)(i + 1 < parts ? 1 : 0) });
                }
                return Path.Combine(destination, "rar5-encrypted.part01.rar");
            }
            position = checked(headerEnd + packedSize);
        }
        throw new Exception("No suitable encrypted RAR5 payload.");
    }
    private static byte[] HashKey(string password, byte[] salt, int lg2)
    {
        // RAR5 takes the PBKDF2-SHA256 accumulator at N+16 for the hash key.
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, checked((1 << lg2) + 16), HashAlgorithmName.SHA256, 32);
    }
    private static ulong Vint(byte[] data, ref int index)
    {
        ulong value = 0; int shift = 0;
        while (true) { byte b = data[index++]; value |= (ulong)(b & 127) << shift; if ((b & 128) == 0) return value; shift += 7; if (shift >= 64) throw new Exception("Invalid vint"); }
    }
    private static void Put(List<byte> data, ulong value)
    {
        while (value >= 128) { data.Add((byte)((value & 127) | 128)); value >>= 7; }
        data.Add((byte)value);
    }
    private static void Header(Stream output, byte[] body)
    {
        var data = new List<byte>(); Put(data, (ulong)body.Length); data.AddRange(body);
        output.Write(BitConverter.GetBytes(Crc(data.ToArray()))); output.Write(data.ToArray());
    }
    private static uint Crc(byte[] bytes)
    {
        uint crc = 0xffffffff;
        foreach (byte b in bytes) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320); }
        return ~crc;
    }
}
