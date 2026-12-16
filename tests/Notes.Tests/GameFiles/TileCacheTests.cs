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
    public void FailedReadIsNotRememberedNextAskReadsAgain()
    {
        // Файл на миг занят: первый вопрос бросил — следующий читает заново и получает значение; запись в счёт не попала
        var reads = 0;
        var cache = new TileCache<int>(4);
        int Read(int t) => ++reads == 1 ? throw new System.IO.IOException("занят") : t * 10;

        Assert.Throws<System.IO.IOException>(() => cache.GetOrAdd(5, Read));
        Assert.Equal(0, cache.Count);
        Assert.False(cache.Contains(5));
        Assert.Equal(50, cache.GetOrAdd(5, Read));
        Assert.Equal(2, reads);
        Assert.Equal(1, cache.Count);
        Assert.Equal(50, cache.GetOrAdd(5, Read));
        Assert.Equal(2, reads);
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
