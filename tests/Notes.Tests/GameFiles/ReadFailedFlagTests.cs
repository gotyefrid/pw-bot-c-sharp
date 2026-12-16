using System;
using System.IO;
using Notes.Core.GameFiles;
using Xunit;

namespace Notes.Tests.GameFiles;

/// <summary>Признак «файл был, но не прочитался» (ошибка) отличается от «файла нет» (так и должно быть).</summary>
public sealed class ReadFailedFlagTests : IDisposable
{
    private readonly string _game = Path.Combine(Path.GetTempPath(), "notes-readfailed-" + Guid.NewGuid().ToString("N"));

    public ReadFailedFlagTests() => Directory.CreateDirectory(Path.Combine(_game, "maps", "world"));

    public void Dispose() => Directory.Delete(_game, recursive: true);

    private void Write(string relative, byte[] data) => File.WriteAllBytes(Path.Combine(_game, relative), data);

    [Fact]
    public void MissingTreeFilesAreNotAFailureButBrokenSceneIs()
    {
        var none = SceneTrees.LoadFromGameDirectory(_game, "world", 0, 0, 100, 100, PckFormat.Standard, out var problem);
        Assert.NotNull(problem);
        Assert.False(none.ReadFailed);

        Write("trees.pck", [1, 2, 3]);
        Write(Path.Combine("maps", "world", "world.ecwld"), [1, 2, 3, 4]);
        var broken = SceneTrees.LoadFromGameDirectory(_game, "world", 0, 0, 100, 100, PckFormat.Standard, out problem);
        Assert.NotNull(problem);
        Assert.True(broken.ReadFailed);
    }

    [Fact]
    public void MissingWaterFilesAreNotAFailureButBrokenOnesAre()
    {
        var none = SceneWater.Load(_game, "world", out var problem);
        Assert.NotNull(problem);
        Assert.False(none.ReadFailed);

        Write(Path.Combine("maps", "world", "world.ecwld"), [1, 2, 3, 4]);
        Write(Path.Combine("maps", "world", "world.ecbsd"), [1, 2, 3, 4]);
        var broken = SceneWater.Load(_game, "world", out problem);
        Assert.NotNull(problem);
        Assert.True(broken.ReadFailed);
    }
}
