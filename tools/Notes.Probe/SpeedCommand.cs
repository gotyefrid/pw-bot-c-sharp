using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Замер скоростей перса: позиция 10 раз в секунду (только чтение памяти), раз в секунду — скорость по земле, вверх/вниз и
/// в полёте ли; в конце — средние по участкам «одинакового» движения. Перс двигает владелец.
/// </summary>
internal static class SpeedCommand
{
    public const string Usage =
        "  speed [секунд]  замер скоростей: двигайте перса (бег, полёт прямо, вверх, вниз, с ускорением) — раз в секунду\n"
        + "            скорость по земле и по высоте, в конце — средние по участкам (60 с); только чтение памяти;\n"
        + "            --target — ещё каждые 0,1 с расстояние до цели перса (замер дальности удара и скиллов);\n"
        + "            --resource — то же до ближайшего ресурса (замер дальности копания);\n"
        + "            --jump — каждые 0,1 с строка, пока перс движется или меняются счётчик прыжков, HP, поза: высота, скорость вверх";

    private readonly record struct Sample(double T, Position P, bool? Flying);

    public static int Run(ServerProfile profile, GameProcess game, string[] args)
    {
        var seconds = args.Select(a => int.TryParse(a, out var n) && n is > 0 and <= 600 ? n : 0).FirstOrDefault(n => n > 0);
        if (seconds == 0)
            seconds = 60;
        var target = args.Contains("--target");
        var resource = args.Contains("--resource");
        var jump = args.Contains("--jump");
        (int? Jumps, int Hp, bool? Flying, Position At)? last = null;
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var reader = new WorldReader(game, roots, profile.Data, _ => null);
        var samples = new List<Sample>();
        var clock = Stopwatch.StartNew();
        Console.WriteLine($"Пишу {seconds} с. Время  по земле  по высоте  итого  поза");
        var nextPrint = 1.0;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var world = reader.Read();
            var host = world.Host;
            samples.Add(new Sample(clock.Elapsed.TotalSeconds, host.Position, host.Flying));
            // --target: каждые 0,1 с — до цели (прямо и по карте), цель жива ли, кастуем ли, копаем ли
            if (resource && world.GroundItems.Where(i => i.Kind == GroundItemKind.Resource).OrderBy(i => i.Offset.Direct).FirstOrDefault() is { } r)
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} с  до {r.Name} {r.Offset.Direct,5:0.00} м (по карте {r.Offset.Horizontal,5:0.00})"
                                  + $"{(host.Gather is { Active: true } ? "  копаю" : "")}");
            if (target && (world.Target is { } t))
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} с  до цели {t.Offset.Direct,5:0.00} м (по карте {t.Offset.Horizontal,5:0.00})"
                                  + $"  HP {t.Hp}{(host.IsCasting ? "  каст" : "")}{(host.Gather is { Active: true } ? "  копаю" : "")}");
            // --jump: только перемены и ход — иначе 10 строк в секунду стоя
            if (jump && (last is not { } was || (was.Jumps, was.Hp, was.Flying) != (host.Jumps, host.Hp, host.Flying)
                         || was.At.DistanceTo(host.Position) > 0.05f))
            {
                Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} с  прыжков {host.Jumps?.ToString() ?? "?"}  HP {host.Hp}/{host.MaxHp}  "
                                  + $"h {host.Position.Height:0.00}  вверх {host.JumpSpeed:+0.0;-0.0;0.0} м/с  ({host.Position.X:0.0}; {host.Position.Y:0.0})"
                                  + (host.Flying == true ? "  полёт" : ""));
                last = (host.Jumps, host.Hp, host.Flying, host.Position);
            }
            if (clock.Elapsed.TotalSeconds >= nextPrint)
            {
                var from = samples.Where(s => s.T <= nextPrint - 1).DefaultIfEmpty(samples[0]).Last();
                var to = samples[samples.Count - 1];
                if (samples.Count > 1)
                    Console.WriteLine(Line($"{nextPrint,4:0} с", from, to));
                nextPrint += 1;
            }
            Thread.Sleep(100);
        }

        // Участки: подряд идущие секунды с похожей скоростью и одной позой
        Console.WriteLine();
        Console.WriteLine("Участки (больше 2 с одинакового движения):");
        var seconds1 = new List<(Sample From, Sample To)>();
        for (var t = 1; t < seconds; t++)
        {
            var a = samples.Where(s => s.T <= t - 1).DefaultIfEmpty(samples[0]).Last();
            var b = samples.Where(s => s.T <= t).DefaultIfEmpty(samples[0]).Last();
            if (b.T > a.T)
                seconds1.Add((a, b));
        }

        var start = 0;
        for (var i = 1; i <= seconds1.Count; i++)
        {
            if (i < seconds1.Count && Similar(seconds1[i - 1], seconds1[i]))
                continue;
            if (i - start >= 3)
                Console.WriteLine(Line($"{seconds1[start].From.T,4:0}–{seconds1[i - 1].To.T:0} с", seconds1[start].From, seconds1[i - 1].To));
            start = i;
        }
        return 0;
    }

    private static (double Flat, double Up) Speed(Sample a, Sample b)
    {
        var dt = b.T - a.T;
        double dx = b.P.X - a.P.X, dy = b.P.Y - a.P.Y;
        return (Math.Sqrt(dx * dx + dy * dy) / dt, (b.P.Height - a.P.Height) / dt);
    }

    private static bool Similar((Sample From, Sample To) a, (Sample From, Sample To) b)
    {
        var (f1, u1) = Speed(a.From, a.To);
        var (f2, u2) = Speed(b.From, b.To);
        return a.To.Flying == b.To.Flying && Math.Abs(f1 - f2) < 0.4 && Math.Abs(u1 - u2) < 0.4 && (f1 + Math.Abs(u1)) > 0.3;
    }

    private static string Line(string when, Sample a, Sample b)
    {
        var (flat, up) = Speed(a, b);
        var total = Math.Sqrt(flat * flat + up * up);
        var pose = b.Flying switch { true => "полёт", false => "земля", _ => "?" };
        return string.Format(CultureInfo.InvariantCulture, "{0,-10} {1,6:0.00} {2,8:+0.00;-0.00; 0.00} {3,7:0.00}  {4}  м/с", when, flat, up, total, pose);
    }
}
