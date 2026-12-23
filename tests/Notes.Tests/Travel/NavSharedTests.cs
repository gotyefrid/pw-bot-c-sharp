using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Общее у сеток процесса: часть склада и кусок без препятствий — один раз, NPC и переходы — у каждой свои.</summary>
public class NavSharedTests
{
    private static readonly NavSettings Settings = new() { PartSize = 64 };

    [Fact]
    public void PartIsReadOnceForAllAtOnce()
    {
        var reads = 0;
        var key = Guid.NewGuid().ToString();
        var parts = new NavPart?[6];
        Parallel.For(0, parts.Length, i => parts[i] = NavShared.Part(key, () =>
        {
            Interlocked.Increment(ref reads);
            Thread.Sleep(20);
            return new NavPart(1, 2, [], []);
        }));
        Assert.Equal(1, reads);
        Assert.All(parts, p => Assert.Same(parts[0], p));
    }

    [Fact]
    public void MissingPartIsAskedAgain()
    {
        // Строитель ещё не дошёл: «нет» не запоминается
        var key = Guid.NewGuid().ToString();
        Assert.Null(NavShared.Part(key, () => null));
        Assert.NotNull(NavShared.Part(key, () => new NavPart(1, 2, [], [])));
    }

    [Fact]
    public void UnloadedPartIsNotKept()
    {
        var key = Guid.NewGuid().ToString();
        Load(key);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var reads = 0;
        NavShared.Part(key, () =>
        {
            reads++;
            return null;
        });
        Assert.Equal(1, reads);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Load(string key) => Assert.NotNull(NavShared.Part(key, () => new NavPart(1, 2, [], [])));
    }

    [Fact]
    public void TileIsBuiltOnceAndOtherLinksBuildOwn()
    {
        var layer = new byte[4];
        var builds = 0;
        DtMeshData Build()
        {
            Interlocked.Increment(ref builds);
            Thread.Sleep(20);
            return LinkTile();
        }
        var link = new NavLink(NavLinkKind.Descent, 1, 2, 3, 4, 5, 6, 0.5f);
        var copies = new DtMeshData?[6];
        Parallel.For(0, copies.Length, i => copies[i] = NavShared.Mesh(layer, Settings, [link], Build));
        Assert.Equal(1, builds);
        // Связи и концы переходов — свои; сдвинул хозяин конец перехода к своей сетке — в новой копии он снова на месте
        copies[0]!.polys[0].firstLink = 77;
        copies[0]!.verts[0] = 77;
        Assert.All(copies.Skip(1), c => Assert.Equal((0, 1f), (c!.polys[0].firstLink, c.verts[0])));
        foreach (var c in copies)
            c!.verts[4] = 77;
        Assert.Equal([1, 2, 3, 4, 5, 6], NavShared.Mesh(layer, Settings, [link], Build)!.verts);
        Assert.Equal(1, builds);

        NavShared.Mesh(layer, Settings, [], Build);
        NavShared.Mesh(layer, Settings with { AgentHeight = 1 }, [link], Build);
        Assert.Equal(3, builds);
        Assert.Null(NavShared.Mesh(new byte[4], Settings, [], () => null));
        GC.KeepAlive(copies);
    }

    // Кусок с одним переходом (1; 2; 3) → (4; 5; 6)
    private static DtMeshData LinkTile()
    {
        var poly = new DtPoly(0, 6);
        poly.verts[1] = 1;
        return new DtMeshData
        {
            header = new DtMeshHeader { offMeshConCount = 1 },
            polys = [poly],
            verts = [1, 2, 3, 4, 5, 6],
            offMeshCons = [new DtOffMeshConnection { pos = [new RcVec3f(1, 2, 3), new RcVec3f(4, 5, 6)] }],
        };
    }

    [Fact]
    public void OnlyOwnerGetsBuiltTileItselfAndItIsForgottenWithHim()
    {
        // Один в квадрате: собранное — его, без второго экземпляра; выгрузил — не держим, следующему собираем заново
        var layer = new byte[4];
        var builds = 0;
        First(layer);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        NavShared.Mesh(layer, Settings, [], () =>
        {
            builds++;
            return LinkTile();
        });
        Assert.Equal(1, builds);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void First(byte[] layer)
        {
            var built = LinkTile();
            Assert.Same(built, NavShared.Mesh(layer, Settings, [], () => built));
        }
    }

    [Fact]
    public void FailedBuildFreesTile()
    {
        // Кусок не собрался — ошибка у того, кто собирал; следующий не ждёт вечно, а пробует сам
        var layer = new byte[4];
        Assert.Throws<InvalidOperationException>(() => NavShared.Mesh(layer, Settings, [], () => throw new InvalidOperationException()));
        var next = Task.Run(() => NavShared.Mesh(layer, Settings, [], () => null));
        Assert.True(next.Wait(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void NpcOfOneMapDoesNotBlockOther()
    {
        // Две сетки из одних частей: NPC стоит у первой — вторая идёт прямо; убрали — и первая прямо
        var map = new FakeMap((_, _) => 0);
        var grid = new NavGrid(map.Width, map.Height, Settings);
        var tiles = grid.TilesIn(480, 480, 560, 560).ToArray();
        var builder = new NavTileBuilder(map, Settings);
        var part = new Dictionary<(int, int), NavPart>();
        foreach (var g in tiles.Select(t => builder.BuildTile(t.X, t.Y)).GroupBy(t => PartOf(grid, t)))
            part[g.Key] = new NavPart(g.Key.Quad, g.Key.Part, g.ToList(), []);
        NavMap Open() => new(grid, (q, p) => part.TryGetValue((q, p), out var found) ? found : null, new Land((_, _) => 0, []));
        using var first = Open();
        using var second = Open();
        Position from = new(505, 0, 520), to = new(535, 0, 520);
        Assert.True(Task.WaitAll([first.Prepare(from, to), second.Prepare(from, to)], TimeSpan.FromSeconds(30)));

        first.SetNpcs([new NavNpc(1, new Position(520, 0, 520), 1, 2)]);
        var around = first.FindPath(from, to).Result;
        Assert.True(around.Points.Count > 2, $"{around.Status} {around.Reason} {around.Points.Count}");
        Assert.Equal(2, second.FindPath(from, to).Result.Points.Count);
        first.SetNpcs([]);
        Assert.Equal(2, first.FindPath(from, to).Result.Points.Count);
    }

    private static (int Quad, int Part) PartOf(NavGrid grid, NavTile t)
    {
        float x = grid.OriginX + (t.X + 0.5f) * Settings.TileSize, y = grid.OriginY + (t.Y + 0.5f) * Settings.TileSize;
        var quad = grid.QuadAt(x, y)!.Value;
        return (quad, grid.PartAt(quad, x, y));
    }
}
