using System;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Xunit;

namespace Notes.Tests.GameFiles;

/// <summary>Вода карты из файлов клиента: области, клетки строками с севера, высота поверхности.</summary>
public class SceneWaterTests
{
    private const string ComebackVariable = "NOTES_COMEBACK146_DIR";
    private static readonly string ComebackDirectory = Environment.GetEnvironmentVariable(ComebackVariable) ?? "";

    // Область 2×2 клетки по 10 м с юго-запада (0; 0), поверхность 100: вода — только в северо-западной клетке
    private static readonly SceneWater OneCell = SceneWater.Of([new SceneWater.Area(1, 0, 0, 10, 2, 2, 100, [1, 0, 0, 0])]);

    [Fact]
    public void CellsGoInRowsFromNorth()
    {
        Assert.Equal(100, OneCell.SurfaceAt(5, 15));
        Assert.Null(OneCell.SurfaceAt(5, 5));
        Assert.Null(OneCell.SurfaceAt(15, 15));
        Assert.Null(OneCell.SurfaceAt(-5, 15));
    }

    [Fact]
    public void DepthIsSurfaceAboveGroundAndZeroOnShore()
    {
        Assert.Equal(1.5f, OneCell.Depth(5, 15, 98.5f), 3);
        Assert.Equal(0, OneCell.Depth(5, 15, 101));
        Assert.Equal(0, OneCell.Depth(5, 5, 50));
    }

    [Fact]
    public void ShallowWaterWhereCharacterGotStuckIsFoundInWorldMap()
    {
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");
        var water = SceneWater.Load(ComebackDirectory, "world", out var problem);
        var terrain = TerrainHeights.Load(ComebackDirectory, "world", out _)!;

        Assert.Null(problem);
        Assert.Equal(111, water.Areas.Count);
        // 02.12 перс стоял тут по колено в воде (игра: «Здесь невозможно призвать питомца»), поверхность — 216
        var ground = terrain.GroundAt(1441.5f, -219.5f)!.Value;
        Assert.Equal(214.7f, ground, 1);
        Assert.Equal(216, water.SurfaceAt(1441.5f, -219.5f));
        Assert.Equal(1.3f, water.Depth(1441.5f, -219.5f, ground), 1);
    }

    [Fact]
    public void LowGroundInsideWaterAreaIsAlmostAlwaysInWaterCells()
    {
        // Сверка порядка строк: места ниже поверхности воды должны попадать в клетки с водой
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");
        var water = SceneWater.Load(ComebackDirectory, "world", out _);
        var terrain = TerrainHeights.Load(ComebackDirectory, "world", out _)!;
        var area = water.Areas.First(a => a.Covers(1441.5f, -219.5f));

        var low = 0;
        var wet = 0;
        for (var r = 0; r < area.Rows; r++)
        {
            for (var c = 0; c < area.Columns; c++)
            {
                var x = area.MinX + (c + 0.5f) * area.Cell;
                var y = area.MaxY - (r + 0.5f) * area.Cell;
                if (terrain.GroundAt(x, y) is not { } g || g >= area.Surface - 1)
                    continue;
                low++;
                if (area.Covers(x, y))
                    wet++;
            }
        }

        Assert.True(low > 100);
        Assert.True(wet > low * 0.9, $"низких клеток {low}, в воде {wet}");
    }
}
