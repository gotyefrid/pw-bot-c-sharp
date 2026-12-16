using System;
using System.IO;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Xunit;

namespace Notes.Tests.GameFiles;

/// <summary>
/// Признак «сбой доступа» (занят, нет доступа: при повторе прочитается) отличается от «файла нет» и «формат не разобран» (файл не
/// изменится): только сбой доступа не даёт считать построенное готовым.
/// </summary>
public sealed class ReadFailedFlagTests : IDisposable
{
    private readonly string _game = Path.Combine(Path.GetTempPath(), "notes-readfailed-" + Guid.NewGuid().ToString("N"));

    public ReadFailedFlagTests() => Directory.CreateDirectory(Path.Combine(_game, "maps", "world"));

    public void Dispose() => Directory.Delete(_game, recursive: true);

    private string Path_(string relative) => Path.Combine(_game, relative);

    private void Write(string relative, byte[] data) => File.WriteAllBytes(Path_(relative), data);

    private string SceneFile => Path.Combine("maps", "world", "world.ecwld");

    // Файл держит другой процесс (клиент): читать нельзя
    private FileStream Lock(string relative) => new(Path_(relative), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public void Trees_MissingOrUnparsableIsNotAFailureBusyIs()
    {
        var none = SceneTrees.LoadFromGameDirectory(_game, "world", 0, 0, 100, 100, PckFormat.Standard, out var problem);
        Assert.NotNull(problem);
        Assert.False(none.ReadFailed);

        Write("trees.pck", [1, 2, 3]);
        Write(SceneFile, [1, 2, 3, 4]);
        var unparsable = SceneTrees.LoadFromGameDirectory(_game, "world", 0, 0, 100, 100, PckFormat.Standard, out problem);
        Assert.NotNull(problem);
        Assert.False(unparsable.ReadFailed);

        using (Lock(SceneFile))
        {
            var busy = SceneTrees.LoadFromGameDirectory(_game, "world", 0, 0, 100, 100, PckFormat.Standard, out problem);
            Assert.NotNull(problem);
            Assert.True(busy.ReadFailed);
        }
    }

    [Fact]
    public void Water_MissingOrUnparsableIsNotAFailureBusyIs()
    {
        var none = SceneWater.Load(_game, "world", out var problem);
        Assert.NotNull(problem);
        Assert.False(none.ReadFailed);

        Write(SceneFile, [1, 2, 3, 4]);
        Write(Path.Combine("maps", "world", "world.ecbsd"), [1, 2, 3, 4]);
        var unparsable = SceneWater.Load(_game, "world", out problem);
        Assert.NotNull(problem);
        Assert.False(unparsable.ReadFailed);

        using (Lock(Path.Combine("maps", "world", "world.ecbsd")))
        {
            var busy = SceneWater.Load(_game, "world", out problem);
            Assert.NotNull(problem);
            Assert.True(busy.ReadFailed);
        }
    }

    [Fact]
    public void Models_UnparsableAmongGoodIsNotAFailure()
    {
        SceneFiles.Pck(Path_("litmodels.pck"), (@"litmodels\world\1\good.bmd", SceneObstaclesTests.Model()), (@"litmodels\world\1\bad.bmd", [1, 2, 3]));

        var models = SceneObstacles.LoadFromGameDirectory(_game, "world", [1], PckFormat.Standard, out var problem);

        Assert.False(models.ReadFailed);
        Assert.NotEmpty(models.Brushes);
        Assert.Contains("Не разобрано моделей: 1 из 2", problem);
    }

    // Квадрат карты 1024 м одним блоком: описание рельефа .trn2 — метка, размеры карты, блок и клетки
    private MapFiles OpenMap()
    {
        using var trn = new MemoryStream();
        using (var w = new BinaryWriter(trn))
        {
            w.Write(0x54524E32);
            w.Write(1);
            w.Write(1024f);
            w.Write(1024f);
            w.Write(64f);
            w.Write(32);
            w.Write(new byte[0x48 - 0x18]);
        }
        Write(Path.Combine("maps", "world", "world.trn2"), trn.ToArray());
        return MapFiles.Open(_game, "world", PckFormat.Standard, out _) ?? throw new InvalidOperationException("карта не открылась");
    }

    [Fact]
    public void MapFiles_UnparsableModelIsRememberedAndNotAProblem()
    {
        SceneFiles.Pck(Path_("litmodels.pck"), (@"litmodels\world\1\good.bmd", SceneObstaclesTests.Model()), (@"litmodels\world\1\bad.bmd", [1, 2, 3]));
        var files = OpenMap();

        var first = files.Bodies(1);
        Assert.NotEmpty(first);
        Assert.Empty(files.ReadProblems);
        // Файл не изменится — тела запомнены, заново не читаются
        Assert.Same(first, files.Bodies(1));
    }

    [Fact]
    public void MapFiles_BusyTreesAreAProblemAndNotRemembered()
    {
        Write("trees.pck", [1, 2, 3]);
        Write(SceneFile, [1, 2, 3, 4]);
        var files = OpenMap();

        using (Lock(SceneFile))
        {
            var first = files.Bodies(1);
            Assert.Single(files.ReadProblems);
            Assert.NotSame(first, files.Bodies(1));
        }
    }
}
