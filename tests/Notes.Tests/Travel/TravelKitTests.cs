using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

public sealed class TravelKitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "notes-travel-kit-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];
    private readonly List<TravelKit> _kits = [];

    public void Dispose()
    {
        foreach (var kit in _kits)
            kit.Dispose();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    // Папка игры, где есть только описание рельефа мира: 2048×2048 м, блоки по 64 м (квадраты рельефа читаются по мере надобности)
    private string Game(string name)
    {
        var folder = Path.Combine(_dir, name, "maps", "world");
        Directory.CreateDirectory(folder);
        var trn = new byte[0x48];
        BitConverter.GetBytes(0x54524E32).CopyTo(trn, 0); // «2NRT»
        BitConverter.GetBytes(2048f).CopyTo(trn, 8);
        BitConverter.GetBytes(2048f).CopyTo(trn, 12);
        BitConverter.GetBytes(64f).CopyTo(trn, 0x10);
        BitConverter.GetBytes(16).CopyTo(trn, 0x14);
        File.WriteAllBytes(Path.Combine(folder, "world.trn2"), trn);
        return Path.Combine(_dir, name);
    }

    private TravelKit Open(string game)
    {
        var kit = TravelKit.Open(new NavBuildJob { Server = "test", GameDirectory = game, StoreRoot = Path.Combine(_dir, "store") },
            PckFormat.Standard, null, Log);
        _kits.Add(kit);
        return kit;
    }

    private void Log(string line)
    {
        lock (_log)
            _log.Add(line);
    }

    private string[] Lines()
    {
        lock (_log)
            return _log.ToArray();
    }

    private sealed class Control : IDriveControl
    {
        private readonly List<string> _sent = [];

        public string[] Sent
        {
            get
            {
                lock (_sent)
                    return _sent.ToArray();
            }
        }

        private void Add(string command)
        {
            lock (_sent)
                _sent.Add(command);
        }

        public void RunTo(Position point) => Add($"бежать {point}");
        public void SwimTo(Position point) => Add($"плыть {point}");
        public void Stand(Position at) => Add($"стоять {at}");
        public void FlyTo(Position point) => Add($"лететь {point}");
        public void ToggleFly() => Add("полёт");
        public void Jump() => Add("прыжок");
    }

    [Fact]
    public void LandIsOnePerProcessAndNavMapOwnPerConnection()
    {
        // Две вкладки на один клиент: тела и воздух читаются один раз, а сетка (NPC, агр у каждого перса свои) — своя
        var game = Game("клиент");
        var first = Open(game);
        var second = Open(game);
        var other = Open(Game("другой клиент"));

        Assert.Null(first.Problem);
        Assert.Same(first.Land, second.Land);
        Assert.Same(first.Air, second.Air);
        Assert.Same(first.Files, second.Files);
        Assert.NotNull(first.Nav);
        Assert.NotSame(first.Nav, second.Nav);
        Assert.NotSame(first.Land, other.Land);
    }

    [Fact]
    public void WithoutMapFilesDriverGoesStraightWithOneLogLine()
    {
        // Не та папка игры (или подземелье без карты): водитель есть, идёт напрямик; в лог — строка при открытии и одна за поход
        var kit = Open(Path.Combine(_dir, "нет игры"));
        var control = new Control();
        var goal = new Position(50, 0, 0);
        using var driver = kit.Open(control, () => new DriveHost(new Position(0, 0, 0)), () => null);
        driver.Log += Log;

        driver.Go(goal, new DriveOptions { What = "точке" });
        var clock = Stopwatch.StartNew();
        while (!control.Sent.Contains($"бежать {goal}") && clock.Elapsed < TimeSpan.FromSeconds(5))
            Thread.Sleep(20);
        Thread.Sleep(600); // ещё шаги водителя: строка «нет карты» не повторяется

        Assert.NotNull(kit.Problem);
        Assert.Null(kit.Files);
        Assert.Null(kit.Nav);
        Assert.Contains($"бежать {goal}", control.Sent);
        Assert.Equal(DriveStatus.Direct, driver.State.Status);
        Assert.Single(Lines(), l => l.StartsWith("Новый путь — только напрямик"));
        Assert.Single(Lines(), l => l.Contains("нет карты места"));
    }
}
