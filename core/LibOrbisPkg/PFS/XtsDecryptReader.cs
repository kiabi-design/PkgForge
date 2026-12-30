using System;
using System.Threading;
using System.Threading.Tasks;
using LibOrbisPkg.Util;

namespace LibOrbisPkg.PFS
{
  /// <summary>AES-XTS decrypting view over an IMemoryReader, cached in 256 KiB pages.</summary>
  public class XtsDecryptReader : IMemoryReader
  {
    const int Page = 0x40000;
    private readonly uint sectorSize, start;
    private readonly IMemoryReader reader;
    private readonly ThreadLocal<XtsBlockTransform> xts;
    private readonly byte[] cache = new byte[Page];
    private long cached = -1;

    public XtsDecryptReader(IMemoryReader r, byte[] dataKey, byte[] tweakKey, uint startSector = 16, uint sectorSize = 0x1000)
    {
      reader = r; start = startSector; this.sectorSize = sectorSize;
      xts = new ThreadLocal<XtsBlockTransform>(() => new XtsBlockTransform(dataKey, tweakKey));
    }

    public void Read(long position, byte[] buffer, int offset, int count)
    {
      lock (cache)
      {
        while (count > 0)
        {
          long page = position / Page;
          if (page != cached)
          {
            reader.Read(page * Page, cache, 0, Page);
            long firstSector = page * Page / sectorSize;
            Parallel.For(0, (int)(Page / sectorSize), i =>
            {
              if (firstSector + i >= start)
                xts.Value.DecryptSector(cache.AsSpan(i * (int)sectorSize, (int)sectorSize), (ulong)(firstSector + i));
            });
            cached = page;
          }
          int inPage = (int)(position - page * Page);
          int n = Math.Min(Page - inPage, count);
          Buffer.BlockCopy(cache, inPage, buffer, offset, n);
          position += n; offset += n; count -= n;
        }
      }
    }
    public void Dispose() { }
  }
}
