using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace LibOrbisPkg.Util
{
  /// <summary>AES-XTS-128, one-shot per sector (rewritten for mobile speed). Not thread safe.</summary>
  public sealed class XtsBlockTransform : IDisposable
  {
    private readonly Aes data, tweak;
    private readonly byte[] t = new byte[0x1000], tmp = new byte[0x1000], seed = new byte[16], first = new byte[16];

    public XtsBlockTransform(byte[] dataKey, byte[] tweakKey)
    {
      data = Aes.Create(); data.Key = dataKey;
      tweak = Aes.Create(); tweak.Key = tweakKey;
    }

    public void EncryptSector(Span<byte> sector, ulong sectorNum) => Crypt(sector, sectorNum, true);
    public void DecryptSector(Span<byte> sector, ulong sectorNum) => Crypt(sector, sectorNum, false);

    private void Crypt(Span<byte> sector, ulong sectorNum, bool encrypt)
    {
      BinaryPrimitives.WriteUInt64LittleEndian(seed, sectorNum);
      tweak.EncryptEcb(seed, first, PaddingMode.None);
      var t64 = MemoryMarshal.Cast<byte, ulong>(t.AsSpan(0, sector.Length));
      ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(first);
      ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(first.AsSpan(8));
      for (int i = 0; i < t64.Length; i += 2)
      {
        t64[i] = lo; t64[i + 1] = hi;
        ulong carry = hi >> 63;
        hi = (hi << 1) | (lo >> 63);
        lo = (lo << 1) ^ (carry * 0x87);
      }
      var s64 = MemoryMarshal.Cast<byte, ulong>(sector);
      for (int i = 0; i < s64.Length; i++) s64[i] ^= t64[i];
      var output = tmp.AsSpan(0, sector.Length);
      if (encrypt) data.EncryptEcb(sector, output, PaddingMode.None);
      else data.DecryptEcb(sector, output, PaddingMode.None);
      var o64 = MemoryMarshal.Cast<byte, ulong>(output);
      for (int i = 0; i < s64.Length; i++) s64[i] = o64[i] ^ t64[i];
    }

    public void Dispose() { data.Dispose(); tweak.Dispose(); }
  }
}
