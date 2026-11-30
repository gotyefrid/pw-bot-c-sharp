using System.Linq;
using System.Threading.Tasks;
using Notes.Core.GameFiles;
using Xunit;

namespace Notes.Tests.GameFiles;

public class TileCacheTests
{
    [Fact]
    public void KeepsOnlyRecentTiles()
    {
        var reads = 0;
        var cache = new TileCache<int>(2);
        int Read(int t) { reads++; return t * 10; }

        cache.GetOrAdd(1, Read);
        cache.GetOrAdd(2, Read);
        cache.GetOrAdd(1, Read); // 1 — снова нужен, 2 — давнее
        cache.GetOrAdd(3, Read); // 2 вытеснен

        Assert.Equal(2, cache.Count);
        Assert.True(cache.Contains(1));
        Assert.False(cache.Contains(2));
        Assert.Equal(3, reads);
        Assert.Equal(20, cache.GetOrAdd(2, Read)); // понадобился снова — прочитан заново
        Assert.Equal(4, reads);
    }

    [Fact]
    public void ReadsTileOnceFromManyThreads()
    {
        var reads = 0;
        var cache = new TileCache<int>(4);
        Parallel.For(0, 50, _ => cache.GetOrAdd(7, t => { System.Threading.Interlocked.Increment(ref reads); System.Threading.Thread.Sleep(20); return t; }));
        Assert.Equal(1, reads);
    }
}
