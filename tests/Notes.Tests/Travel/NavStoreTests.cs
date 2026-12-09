using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.Travel;

public sealed class NavStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "notes-navstore-" + Guid.NewGuid().ToString("N"));
    private readonly NavSettings _settings = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static NavPart Part(byte fill)
        => new(7, 3, [new NavTile(10, 20, [[fill, 1, 2], [fill, 3]]), new NavTile(11, 20, [])],
            [new NavLink(NavLinkKind.Descent, 1, 2, 3, 4, 5, 6, 0.5f)]);

    [Fact]
    public void PartIsWrittenAtomicallyAndReadBack()
    {
        var store = new NavStore(_root);
        store.WritePart("s", "world", Part(9), _settings, "abc");
        var path = store.PartPath("s", "world", 7, 3);

        // Читатель держит файл — строитель всё равно подменяет его целиком
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            store.WritePart("s", "world", Part(5), _settings, "abc");

        var read = store.ReadPart("s", "world", 7, 3, _settings, "abc");
        Assert.NotNull(read);
        Assert.Equal(2, read!.Tiles.Count);
        Assert.Equal(new byte[] { 5, 1, 2 }, read.Tiles[0].Layers[0]);
        Assert.Equal((10, 20), (read.Tiles[0].X, read.Tiles[0].Y));
        Assert.Empty(read.Tiles[1].Layers);
        Assert.Equal(Part(5).Links, read.Links);
        Assert.True(store.IsBuilt("s", "world", 7, 3, _settings, "abc"));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void MismatchMeansNotBuilt()
    {
        var store = new NavStore(_root);
        store.WritePart("s", "world", Part(1), _settings, "abc");
        var path = store.PartPath("s", "world", 7, 3);

        Assert.Null(store.ReadPart("s", "world", 7, 3, _settings, "другой отпечаток"));
        Assert.False(store.IsBuilt("s", "world", 7, 3, _settings with { AgentRadius = 0.5f }, "abc"));
        Assert.False(store.IsBuilt("s", "world", 8, 3, _settings, "abc"));

        // Другая версия формата (int сразу за «NNAV»)
        var bytes = File.ReadAllBytes(path);
        bytes[4] = (byte)(NavStore.FormatVersion + 1);
        File.WriteAllBytes(path, bytes);
        Assert.False(store.IsBuilt("s", "world", 7, 3, _settings, "abc"));

        // Оборванный файл
        File.WriteAllBytes(path, bytes.Take(bytes.Length / 2).ToArray());
        Assert.Null(store.ReadPart("s", "world", 7, 3, _settings, "abc"));
    }

    [Fact]
    public void IndexListsBuiltParts()
    {
        var store = new NavStore(_root);
        var part = Part(1);
        store.MarkBuilt("s", "world", part, _settings, "abc", 123);
        store.MarkBuilt("s", "world", part with { Part = 4 }, _settings, "abc", 45);

        var quad = store.ReadIndex("s", "world").Quads["7"];
        Assert.Equal("abc", quad.Fingerprint);
        Assert.Equal(new[] { "3", "4" }, quad.Parts.Keys.OrderBy(k => k));
        Assert.Equal(123, quad.Parts["3"].Bytes);
        Assert.Equal(NavStore.FormatVersion, quad.Parts["3"].Version);
        Assert.Equal(2, quad.Parts["3"].MaxLayers);

        // Новый отпечаток — квадрат заново
        store.MarkBuilt("s", "world", part, _settings, "new", 1);
        Assert.Equal(["3"], store.ReadIndex("s", "world").Quads["7"].Parts.Keys);
        Assert.Empty(store.ReadIndex("s", "other").Quads);
    }

    [Fact]
    public void LockOfDeadOrStaleProcessIsTaken()
    {
        var path = Path.Combine(_root, "q.lock");
        Directory.CreateDirectory(_root);

        using (var first = NavLock.TryTake(path, TimeSpan.FromMinutes(10)))
        {
            Assert.NotNull(first);
            // Живой свежий замок (наш процесс) — занят
            Assert.Null(NavLock.TryTake(path, TimeSpan.FromMinutes(10)));
        }
        Assert.False(File.Exists(path));

        // Процесса нет
        File.WriteAllText(path, $"{int.MaxValue}\n{DateTime.UtcNow:o}");
        using (var taken = NavLock.TryTake(path, TimeSpan.FromMinutes(10)))
            Assert.NotNull(taken);

        // Процесс жив, но замок давно не освежали
        File.WriteAllText(path, $"{Process.GetCurrentProcess().Id}\n{DateTime.UtcNow.AddHours(-1):o}");
        using (var taken = NavLock.TryTake(path, TimeSpan.FromMinutes(10)))
            Assert.NotNull(taken);
    }

    [Fact]
    public void BuildSkipsReadyPartsAndRespectsLock()
    {
        // Крупная клетка и часть — быстрый квадрат; квадрат 2 — x 0…1024, y 0…1024
        var job = new NavBuildJob { Server = "s", StoreRoot = _root, Threads = 4, NearX = 900, NearY = 900, Settings = new NavSettings { Cell = 1, PartSize = 512 } };
        var map = new FakeMap((_, _) => 0, null, Bricks.Box(950, 950, -1, 960, 960, 2));
        var log = new List<string>();

        Assert.Equal(NavBuildJob.Ok, job.Build(map, "abc", 2, log.Add));
        var store = new NavStore(_root);
        Assert.Equal(4, store.ReadIndex("s", "world").Quads["2"].Parts.Count);
        // Ближняя к точке часть — первой: правая верхняя (номер 1)
        Assert.StartsWith("  часть  1 ", log[1]);

        log.Clear();
        Assert.Equal(NavBuildJob.Ok, job.Build(map, "abc", 2, log.Add));
        Assert.Contains(log, l => l.Contains("построено частей 0") && l.Contains("уже были готовы 4"));

        using (store.LockQuad("s", "world", 2))
            Assert.Equal(NavBuildJob.Busy, job.Build(map, "other", 2, log.Add));
    }
}
