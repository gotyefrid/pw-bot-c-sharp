using System;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.GameFiles;
using Notes.Core.Profiles;
using Xunit;

namespace Notes.Tests.GameFiles;

public class SceneObstaclesTests
{
    // Тест на файлах настоящего клиента: папка element — в переменной окружения. Нет переменной — тест пропускается
    private const string ComebackVariable = "NOTES_COMEBACK146_DIR";
    private static readonly string ComebackDirectory = Environment.GetEnvironmentVariable(ComebackVariable) ?? "";

    // Модель .bmd: один меш-треугольник и один кирпич — куб от (10, 0, 20) до (12, 3, 24) (x, высота, y)
    internal static byte[] Model(bool withPrefix = true)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(Encoding.ASCII.GetBytes("MOXB"));
        if (withPrefix)
        {
            w.Write(unchecked((int)0x80000001));
            w.Write((byte)0);
        }

        w.Write(0x10000002);
        for (var i = 0; i < 12; i++)
            w.Write(1f);
        w.Write(1); // мешей
        w.Write(0x10000005);
        w.Write(new byte[64 + 256]);
        w.Write(3); // вершин
        w.Write(1); // треугольников
        w.Write(new byte[3 * 24 + 6 + 3 * 12 + 3 * 8 + 0x30]);
        w.Write(Encoding.ASCII.GetBytes("MATERIAL: \0"));
        w.Write(new byte[69]);

        w.Write(1); // кирпичей
        w.Write(2); // список из двух int
        w.Write(7);
        w.Write(8);
        foreach (var f in new[] { 11f, 1.5f, 22f, 1f, 1.5f, 2f, 10f, 0f, 20f, 12f, 3f, 24f })
            w.Write(f);
        w.Write(0);
        var planes = new[]
        {
            (-1f, 0f, 0f, -10f), (1f, 0f, 0f, 12f), (0f, -1f, 0f, 0f), (0f, 1f, 0f, 3f), (0f, 0f, -1f, -20f), (0f, 0f, 1f, 24f),
        };
        w.Write(planes.Length);
        foreach (var (x, h, y, d) in planes)
        {
            w.Write(x);
            w.Write(h);
            w.Write(y);
            w.Write(d);
            w.Write((byte)0);
        }

        return stream.ToArray();
    }

    [Fact]
    public void ReadsBrushAfterMeshes()
    {
        foreach (var data in new[] { Model(), Model(withPrefix: false) })
        {
            var brush = Assert.Single(SceneObstacles.ReadModel(data));

            Assert.Equal(10f, brush.MinX);
            Assert.Equal(24f, brush.MaxY);
            Assert.Equal(6, brush.Planes.Count);
            Assert.Equal(BrushKind.Model, brush.Kind);
        }
    }

    [Fact]
    public void BlocksOnlyInsideAndAtHeightOfBody()
    {
        var obstacles = new SceneObstacles(SceneObstacles.ReadModel(Model()));

        Assert.True(obstacles.Blocks(11, 22, 1, 2));
        Assert.True(obstacles.Blocks(11, 22, -2, 0.5f));
        Assert.False(obstacles.Blocks(13, 22, 0, 3));
        Assert.False(obstacles.Blocks(11, 22, 3.5f, 5));
    }

    [Fact]
    public void SlopedPlaneLimitsHeight()
    {
        // Клин: крыша с наклоном h ≤ x (плоскость −x + h ≤ 0) над квадратом 0…4
        var wedge = new ConvexBrush(0, 0, 0, 4, 4, 4,
        [
            new ConvexBrush.Plane(-1, 1, 0, 0), new ConvexBrush.Plane(0, -1, 0, 0),
            new ConvexBrush.Plane(-1, 0, 0, 0), new ConvexBrush.Plane(1, 0, 0, 4),
            new ConvexBrush.Plane(0, 0, -1, 0), new ConvexBrush.Plane(0, 0, 1, 4),
        ]);

        Assert.Equal((0f, 1f), wedge.VerticalSpan(1, 2));
        Assert.Equal((0f, 3f), wedge.VerticalSpan(3, 2));
        Assert.Null(wedge.VerticalSpan(5, 2));
    }

    [Fact]
    public void BevelsDoNotEraseThinBody()
    {
        // Перила 0,1 м со скосами-парами без зазора и с разным d: тело — по плоскостям без скосов, раздутое — со скосами
        var railing = Notes.Tests.Travel.Bricks.Railing(510, 530, 1);

        Assert.True(railing.Contains(520, 0.5f, 520));
        Assert.False(railing.Contains(520.2f, 0.5f, 520));
        Assert.True(railing.Contains(520.2f, 0.5f, 520, 0.3f));
        Assert.Equal((-1f, 1f), railing.VerticalSpan(520, 520));
        Assert.Equal(8, railing.Corners().Count);
        Assert.False(railing.Wire);
    }

    [Fact]
    public void BodyTestsMatchPlaneByPlaneCount()
    {
        // Тело — числа плоскостей посчитаны заранее: ответ тот же, что прямой счёт по плоскостям (нормали не единичные, со скосами)
        var rnd = new Random(5);
        float R(float a, float b) => a + (float)rnd.NextDouble() * (b - a);
        for (var n = 0; n < 200; n++)
        {
            var planes = Enumerable.Range(0, 4 + rnd.Next(8)).Select(_ =>
            {
                float nx = R(-2, 2), nh = R(-2, 2), ny = R(-2, 2);
                return new ConvexBrush.Plane(nx, nh, ny, nx * 10 + nh * 200 + ny * 20 + R(0.5f, 6), rnd.Next(4) == 0);
            }).ToList();
            var body = new ConvexBrush(0, 190, 10, 20, 210, 30, planes, wire: false);
            for (var k = 0; k < 200; k++)
            {
                float x = R(-2, 22), h = R(188, 212), y = R(8, 32), half = R(0, 2), tall = R(0, 3), grow = rnd.Next(3) == 0 ? 0 : R(0, 1.5f);
                Assert.Equal(Overlap(body, x, h, y, half, tall, grow), body.Overlap(x, h, y, half, tall, grow));
                Assert.Equal(Contains(body, x, h, y, grow), body.Contains(x, h, y, grow));
            }
        }

        static int Overlap(ConvexBrush b, float x, float h, float y, float half, float tall, float grow)
        {
            if (x + half < b.MinX - grow || x - half > b.MaxX + grow || y + half < b.MinY - grow || y - half > b.MaxY + grow
                || h + tall < b.MinHeight - grow || h - tall > b.MaxHeight + grow)
                return -1;
            var inside = true;
            foreach (var p in b.Planes)
            {
                var length = (float)Math.Sqrt(p.NX * p.NX + p.NH * p.NH + p.NY * p.NY);
                var v = p.NX * x + p.NH * h + p.NY * y - p.D - grow * length;
                var e = half * (Math.Abs(p.NX) + Math.Abs(p.NY)) + tall * Math.Abs(p.NH);
                if (v - e > 0)
                    return -1;
                if (v + e > 0)
                    inside = false;
            }
            return inside ? 1 : 0;
        }

        static bool Contains(ConvexBrush b, float x, float h, float y, float grow)
        {
            if (x < b.MinX - grow || x > b.MaxX + grow || y < b.MinY - grow || y > b.MaxY + grow || h < b.MinHeight - grow || h > b.MaxHeight + grow)
                return false;
            foreach (var p in grow > 0 ? b.Planes : b.Hull)
                if (p.NX * x + p.NH * h + p.NY * y > p.D + grow * (float)Math.Sqrt(p.NX * p.NX + p.NH * p.NH + p.NY * p.NY))
                    return false;
            return true;
        }
    }

    [Fact]
    public void RejectsUnknownFormat()
    {
        var data = Model();
        data[9] = 7; // версия модели 0x10000007

        Assert.Throws<InvalidDataException>(() => SceneObstacles.ReadModel(data));
        Assert.Throws<EndOfStreamException>(() => SceneObstacles.ReadModel(Model().Take(500).ToArray()));
    }

    [Fact]
    public void NumbersTilesFromNorthWest()
    {
        // Мир 8×11: северо-западный квадрат — 1, юго-восточный — 88; перс у камней (проверено 09.11) — 62
        Assert.Equal(1, SceneObstacles.TileNumber(-4000, 5600, 11, 8));
        Assert.Equal(88, SceneObstacles.TileNumber(4000, -5600, 11, 8));
        Assert.Equal(62, SceneObstacles.TileNumber(1634.9f, -1895.8f, 11, 8));
        Assert.Null(SceneObstacles.TileNumber(5000, 0, 11, 8));
    }

    [Fact]
    public void ModelListGivesArchivePathsOfOrnaments()
    {
        // Три записи в .ecbsd, на сцене — только две: третья (лишняя) в список не попадает
        var (models, records) = SceneFiles.ModelList("38\\litmodel_1.bmd", "39/litmodel_2.bmd", "38\\litmodel_3.bmd");
        var scene = SceneFiles.Scene(new SceneFiles.Block(1, 0, (5, records[0])), null, new SceneFiles.Block(0, 0, (6, records[1])), null);

        var list = SceneObstacles.ReadModelList("world", scene, models);

        Assert.Equal(2, list.Count);
        Assert.Contains("litmodels\\world\\38\\LitModel_1.bmd", list);
        Assert.Contains("litmodels\\world\\39\\litmodel_2.bmd", list);
        models[4] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => SceneObstacles.ReadModelList("world", scene, models));
    }

    [Fact]
    public void TakesOnlyModelsFromGameList()
    {
        var directory = Path.Combine(Path.GetTempPath(), "notes-tests-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Path.Combine(directory, "maps", "world"));
        try
        {
            // В папке квадрата 38 три модели, игра ставит две (и одну в квадрате 39 — её не просили)
            SceneFiles.Pck(Path.Combine(directory, "litmodels.pck"),
                ("litmodels\\world\\38\\litmodel_1.bmd", Model()), ("litmodels\\world\\38\\litmodel_2.bmd", Model()),
                ("litmodels\\world\\38\\litmodel_3.bmd", Model()), ("litmodels\\world\\39\\litmodel_4.bmd", Model()));
            var (models, records) = SceneFiles.ModelList("38\\litmodel_1.bmd", "38\\litmodel_3.bmd", "39\\litmodel_4.bmd");
            File.WriteAllBytes(Path.Combine(directory, "maps", "world", "world.ecwld"),
                SceneFiles.Scene(new SceneFiles.Block(0, 0, (1, records[0]), (2, records[1]), (3, records[2])), null, null, null));
            File.WriteAllBytes(Path.Combine(directory, "maps", "world", "world.ecbsd"), models);

            var listed = SceneObstacles.LoadFromGameDirectory(directory, "world", [38], PckFormat.Standard, out var problem);

            Assert.Null(problem);
            Assert.True(listed.FromGameList);
            Assert.Equal(2, listed.ModelCount);
            Assert.Equal(1, listed.SkippedModels);
            Assert.Equal(2, listed.Brushes.Count);

            // Нет файла моделей сцены — как раньше, все файлы папки, и причина в problem
            File.Delete(Path.Combine(directory, "maps", "world", "world.ecbsd"));
            var all = SceneObstacles.LoadFromGameDirectory(directory, "world", [38], PckFormat.Standard, out problem);

            Assert.False(all.FromGameList);
            Assert.Equal(3, all.ModelCount);
            Assert.Equal(0, all.SkippedModels);
            Assert.Equal(3, all.Brushes.Count);
            Assert.Contains("world.ecbsd", problem);
        }
        finally
        {
            System.IO.Directory.Delete(directory, true);
        }
    }

    // На файлах настоящих клиентов (папка element — в переменной окружения, нет — пропуск): сколько моделей в списке игры по
    // всей карте и в квадрате с лишними файлами (у 1.4.6 в квадрате 1 списка нет вовсе — все 72 файла лишние)
    [Theory]
    [InlineData("comeback136", "NOTES_COMEBACK136_DIR", 13738, 38, 547, 62)]
    [InlineData("comeback146", "NOTES_COMEBACK146_DIR", 22985, 1, 0, 72)]
    [InlineData("pwclassic136", "NOTES_PWCLASSIC136_DIR", 13736, 11, 58, 1)]
    public void RealClientTakesModelsFromGameList(string server, string variable, int listed, int tile, int models, int skipped)
    {
        var directory = Environment.GetEnvironmentVariable(variable) ?? "";
        Assert.SkipUnless(Directory.Exists(directory), $"Не задана {variable} — папка element клиента {server}");

        var list = SceneObstacles.LoadModelList(directory, "world", out var listProblem);
        var obstacles = SceneObstacles.LoadFromGameDirectory(directory, "world", [tile], new ProfileCatalog().Load(server).Data.GameFiles.Pck,
            out _);

        Assert.Null(listProblem);
        Assert.Equal(listed, list!.Count);
        Assert.True(obstacles.FromGameList);
        Assert.Equal(models, obstacles.ModelCount);
        Assert.Equal(skipped, obstacles.SkippedModels);
    }

    [Fact]
    public void RealClientHasRocksNearFarmSpot()
    {
        Assert.SkipUnless(Directory.Exists(ComebackDirectory), $"Не задана {ComebackVariable} — папка element клиента Comeback 1.4.6");

        var format = new ProfileCatalog().Load("comeback146").Data.GameFiles.Pck;
        var obstacles = SceneObstacles.LoadFromGameDirectory(ComebackDirectory, "world", [62], format, out var problem);

        Assert.Null(problem);
        Assert.True(obstacles.Brushes.Count > 1000);
        // Камень в 6 м к северо-западу от места перса (1634,9; −1895,8; ноги 220,9) — сверено со скриншотом владельца
        Assert.True(obstacles.Blocks(1631.5f, -1886.8f, 218.9f, 223.4f));
        Assert.False(obstacles.Blocks(1634.9f, -1895.8f, 218.9f, 223.4f));
    }
}
