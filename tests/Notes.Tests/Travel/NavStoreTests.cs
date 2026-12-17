using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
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
            [new NavLink(NavLinkKind.Descent, 1, 2, 3, 4, 5, 6, 0.5f), new NavLink(NavLinkKind.Jump2, 7, 8, 9, 10, 11, 12, 0.5f, NavLinkFlags.OntoModel)]);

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
        Assert.False(store.IsBuilt("s", "world", 7, 3, _settings with { AgentHalfWidth = 0.6f }, "abc"));
        Assert.False(store.IsBuilt("s", "world", 8, 3, _settings, "abc"));

        // Другая версия формата (int сразу за «NNAV»)
        var bytes = File.ReadAllBytes(path);
        bytes[4] = (byte)(NavStore.FormatVersion + 1);
        File.WriteAllBytes(path, bytes);
        Assert.False(store.IsBuilt("s", "world", 7, 3, _settings, "abc"));

        // Части версий 2 (до переходов), 3 (формат переходов без их поиска), 4 (без прыжков по склону), 7 (без прыжков через воду и
        // подъёма вдоль склона) и 9 (диагональ клетки рельефа юго-запад → северо-восток, рост 1,8) — не построены: перестроятся
        foreach (var old in new byte[] { 2, 3, 4, 7, 9 })
        {
            bytes[4] = old;
            File.WriteAllBytes(path, bytes);
            Assert.False(store.IsBuilt("s", "world", 7, 3, _settings, "abc"));
            Assert.Null(store.ReadPart("s", "world", 7, 3, _settings, "abc"));
        }

        // Оборванный файл
        File.WriteAllBytes(path, bytes.Take(bytes.Length / 2).ToArray());
        Assert.Null(store.ReadPart("s", "world", 7, 3, _settings, "abc"));
    }

    [Fact]
    public void PartOfVersion10IsKeptOnlyWithoutErrors()
    {
        var store = new NavStore(_root);
        var clean = Part(1);
        var broken = Part(2) with { Part = 4, Tiles = [new NavTile(10, 20, [], "слой 0: перепад 31,7 м больше 25,5 м")] };
        foreach (var part in new[] { clean, broken })
        {
            store.WritePart("s", "world", part, _settings, "abc");
            store.MarkBuilt("s", "world", part, _settings, "abc", 1);
        }
        // Файлы и записи index.json — как у склада версии 10
        foreach (var part in new[] { 3, 4 })
        {
            var path = store.PartPath("s", "world", 7, part);
            var bytes = File.ReadAllBytes(path);
            bytes[4] = 10;
            File.WriteAllBytes(path, bytes);
        }
        var indexPath = Path.Combine(store.MapFolder("s", "world"), "index.json");
        File.WriteAllText(indexPath, File.ReadAllText(indexPath).Replace($"\"version\": {NavStore.FormatVersion}", "\"version\": 10"));

        Assert.True(store.IsBuilt("s", "world", 7, 3, _settings, "abc"));
        Assert.NotNull(store.ReadPart("s", "world", 7, 3, _settings, "abc"));
        Assert.False(store.IsBuilt("s", "world", 7, 4, _settings, "abc"));
        Assert.Null(store.ReadPart("s", "world", 7, 4, _settings, "abc"));

        // Записи в index.json нет — не знаем, ошибок не было, перестроить
        File.Delete(indexPath);
        Assert.False(store.IsBuilt("s", "world", 7, 3, _settings, "abc"));
    }

    [Fact]
    public void BodiesAreWrittenAndReadBackExactly()
    {
        var store = new NavStore(_root);
        ConvexBrush[] bodies =
        [
            Bricks.Box(1, 2, -1, 3, 4, 2.5f),
            Bricks.Ramp(10, 0, 0, 20, 4, 0, 3),
            Bricks.Wire(0, 30, 5, 2),
            Bricks.Box(40, 40, 0, 41, 41, 9, BrushKind.Tree),
            Bricks.Railing(510, 530, 1),
        ];
        store.WriteBodies("s", "world", 7, bodies, "abc");

        var read = store.ReadBodies("s", "world", 7, "abc");
        Assert.NotNull(read);
        Assert.Equal(bodies.Length, read!.Count);
        for (var i = 0; i < bodies.Length; i++)
        {
            var (a, b) = (bodies[i], read[i]);
            Assert.Equal((a.MinX, a.MinHeight, a.MinY, a.MaxX, a.MaxHeight, a.MaxY), (b.MinX, b.MinHeight, b.MinY, b.MaxX, b.MaxHeight, b.MaxY));
            Assert.Equal(a.Planes, b.Planes);
            Assert.Equal((a.Kind, a.Wire), (b.Kind, b.Wire));
        }
        Assert.True(read[2].Wire);

        // Другой отпечаток или квадрат, оборванный файл — нет тел (читать из файлов игры)
        Assert.Null(store.ReadBodies("s", "world", 7, "другой"));
        Assert.Null(store.ReadBodies("s", "world", 8, "abc"));
        var path = store.BodiesPath("s", "world", 7);
        File.WriteAllBytes(path, File.ReadAllBytes(path).Take(60).ToArray());
        Assert.Null(store.ReadBodies("s", "world", 7, "abc"));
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
        // Тела квадрата для Местности — в складе с тем же отпечатком
        Assert.Single(store.ReadBodies("s", "world", 2, "abc")!);

        log.Clear();
        Assert.Equal(NavBuildJob.Ok, job.Build(map, "abc", 2, log.Add));
        Assert.Contains(log, l => l.Contains("построено частей 0") && l.Contains("уже были готовы 4") && l.Contains("тела уже были"));

        // Сетка готова, тел нет (склад до тел) — строитель пишет только тела
        File.Delete(store.BodiesPath("s", "world", 2));
        log.Clear();
        Assert.Equal(NavBuildJob.Ok, job.Build(map, "abc", 2, log.Add));
        Assert.Contains(log, l => l.Contains("построено частей 0") && l.Contains("тел 1"));
        Assert.Single(store.ReadBodies("s", "world", 2, "abc")!);

        using (store.LockQuad("s", "world", 2))
            Assert.Equal(NavBuildJob.Busy, job.Build(map, "other", 2, log.Add));
    }

    // Карта, которая «читает деревья с ошибкой» при первом вопросе о телах — как MapFiles, у которой не прочиталось дерево или вода
    private sealed class ReadingMap(FakeMap inner, bool fail) : IMapGeometry, IMapReadProblems
    {
        private readonly List<string> _problems = [];

        public IReadOnlyList<string> ReadProblems => _problems;
        public float Width => inner.Width;
        public float Height => inner.Height;
        public float GroundStep => inner.GroundStep;
        public float? GroundAt(float x, float y) => inner.GroundAt(x, y);
        public float? WaterSurfaceAt(float x, float y) => inner.WaterSurfaceAt(x, y);

        public IReadOnlyList<ConvexBrush> BodiesIn(float minX, float minY, float maxX, float maxY)
        {
            if (fail && _problems.Count == 0)
                _problems.Add("деревья: занят");
            return inner.BodiesIn(minX, minY, maxX, maxY);
        }
    }

    [Fact]
    public void PartReadWithErrorIsNotWrittenAndBuildFails()
    {
        var job = new NavBuildJob { Server = "s", StoreRoot = _root, Threads = 4, NearX = 900, NearY = 900, Settings = new NavSettings { Cell = 1, PartSize = 512 } };
        var log = new List<string>();
        var store = new NavStore(_root);

        var bad = new ReadingMap(new FakeMap((_, _) => 0, null, Bricks.Box(950, 950, -1, 960, 960, 2)), fail: true);
        Assert.Equal(NavBuildJob.Failed, job.Build(bad, "abc", 2, log.Add));
        Assert.Contains(log, l => l.Contains("прочитаны с ошибкой (деревья: занят)") && l.Contains("не помечена готовой"));
        Assert.False(store.IsBuilt("s", "world", 2, 1, job.Settings, "abc"));
        Assert.Null(store.ReadBodies("s", "world", 2, "abc"));

        // Прочиталось без ошибок (нет деревьев в квадрате — не ошибка): части помечены готовыми
        var good = new ReadingMap(new FakeMap((_, _) => 0, null, Bricks.Box(950, 950, -1, 960, 960, 2)), fail: false);
        Assert.Equal(NavBuildJob.Ok, job.Build(good, "abc", 2, log.Add));
        Assert.True(store.IsBuilt("s", "world", 2, 1, job.Settings, "abc"));
        Assert.Equal(4, store.ReadIndex("s", "world").Quads["2"].Parts.Count);
    }
}
