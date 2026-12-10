using System.Collections.Generic;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public class NavPrepareTests
{
    // Карта 4×4 квадрата по 1024 м, номера с северо-запада; середины квадратов 1, 2, 3 (соседи дальше 200 м)
    private static readonly Position Quad1 = new(-1536, 0, 1536), Quad2 = new(-512, 0, 1536), Quad3 = new(512, 0, 1536);

    // Поддельный строитель: просьбы по порядку; «работает», пока тест не скажет «кончил»; частей в складе — сколько задал тест
    private sealed class FakeBuilder
    {
        public readonly List<int> Requests = [];
        public readonly Dictionary<int, int> Parts = [];
        public bool Busy;
        public bool Locked;

        public NavPrepare Prepare() => new(new NavGrid(4096, 4096, new NavSettings()), q => Parts.TryGetValue(q, out var n) ? n : 0, (q, _, _) =>
        {
            if (Busy || Locked)
                return false;
            Requests.Add(q);
            return Busy = true;
        }, () => Busy);

        public void Finish(int quad)
        {
            Parts[quad] = 16;
            Busy = false;
        }
    }

    [Fact]
    public void BuildsInOrderOneAtATimeAndSkipsReady()
    {
        var builder = new FakeBuilder();
        builder.Parts[2] = 16;
        var prepare = builder.Prepare();

        Assert.Equal([1, 3], prepare.Add(Quad1, Quad2, Quad3));
        prepare.Tick();
        prepare.Tick();
        Assert.Equal([1], builder.Requests);

        builder.Finish(1);
        prepare.Tick();
        Assert.Equal([1, 3], builder.Requests);

        builder.Finish(3);
        prepare.Tick();
        Assert.Null(prepare.Percent);
        Assert.Equal([1, 3], builder.Requests);
    }

    [Fact]
    public void WaitsWhileBuilderBusyWithOtherQuad()
    {
        var builder = new FakeBuilder { Busy = true };
        var prepare = builder.Prepare();
        prepare.Add(Quad1);

        prepare.Tick();
        Assert.Empty(builder.Requests);
        Assert.Equal(0, prepare.Percent);

        builder.Busy = false;
        prepare.Tick();
        Assert.Equal([1], builder.Requests);
    }

    [Fact]
    public void PercentGrowsWhileDriverBuildsQueuedQuad()
    {
        // Квадрат очереди строит водитель (он попросил раньше): процент — по его частям, а не 0 до конца постройки
        var builder = new FakeBuilder { Busy = true };
        var prepare = builder.Prepare();
        prepare.Add(Quad1, Quad3);

        builder.Parts[1] = 8;
        prepare.Tick();
        Assert.Equal(25, prepare.Percent);

        builder.Finish(1);
        prepare.Tick();
        Assert.Equal(50, prepare.Percent);
    }

    [Fact]
    public void QuadLockedByOtherProcessIsSkipped()
    {
        var builder = new FakeBuilder { Locked = true };
        var prepare = builder.Prepare();
        prepare.Add(Quad1, Quad2);

        prepare.Tick();

        Assert.Empty(builder.Requests);
        Assert.Null(prepare.Percent);
    }

    [Fact]
    public void PercentCountsPartsOfWave()
    {
        var builder = new FakeBuilder();
        var prepare = builder.Prepare();
        prepare.Add(Quad1, Quad2);
        prepare.Tick();

        builder.Parts[1] = 8;
        prepare.Tick();

        Assert.Equal(25, prepare.Percent);
    }

    [Fact]
    public void QuadAddedAgainInSameWaveIsNotQueued()
    {
        var builder = new FakeBuilder();
        var prepare = builder.Prepare();
        prepare.Add(Quad1);

        Assert.Empty(prepare.Add(Quad1));
    }

    [Fact]
    public void ReadyQuadIsNotQueuedAgain()
    {
        // Квадрат перса — каждые 30 с: построенный не ставится в очередь (и в лог «в очередь» не попадает)
        var builder = new FakeBuilder();
        var prepare = builder.Prepare();
        prepare.Add(Quad1);
        prepare.Tick();
        builder.Finish(1);
        prepare.Tick();

        Assert.Empty(prepare.Add(Quad1));
        Assert.Null(prepare.Percent);
    }
}
