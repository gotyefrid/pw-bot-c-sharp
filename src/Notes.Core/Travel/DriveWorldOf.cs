using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>
/// Препятствия водителю (<see cref="DriveWorld"/>) из снимка мира: NPC — коробки по телу модели, живые мобы, нападающие сами, —
/// шары агра; идущий моб — ещё шары вперёд по ходу (<see cref="MobMotion"/>, не дальше <see cref="MobMotion.MaxAhead"/> с и
/// <see cref="MobMotion.MaxStrip"/> м, от расстояния до перса не зависит). Не препятствие:
/// <list type="bullet">
/// <item>моб в цели перса — к нему и идём;</item>
/// <item>«сторожа» цели — моб, чей настоящий шар (с запасом водителя, там, где моб сейчас) накрывает цель похода или то, к чему
/// идём, — все его шары. Его всё равно не обойти: идём к ресурсу у него, драться будем там. Из пути он убран, но отдельным списком
/// (<see cref="DriveWorld.Guards"/>) остаётся водителю в воздухе: сесть у него нельзя. Иначе каждый путь к цели платит вход
/// в его агр, поиск перебирает сотни метров и выходит крюк, новый при каждом пересчёте (05.12: прямо 11 м — путь 98 м). Шар-прогноз,
/// накрывший цель, убирается один: моб идёт к цели — остальные его шары остаются препятствием.</item>
/// </list>
/// Двери карты (ящики переноса в подземелье и из него, <see cref="Doors"/>) — коробки, как NPC: путь их обходит, чтобы не зайти в
/// портал случайно. Не препятствие — дверь, в которой цель похода или то, к чему идём: в неё идём намеренно.
/// Один на водителя: помнит, куда шли мобы.
/// </summary>
public sealed class DriveWorldOf
{
    // По земле шар агра проверяется на высоте груди перса, как у сетки
    private const float Chest = 1f;

    private readonly MobMotion _motion = new();

    /// <summary>Двери карты водителя (<see cref="GameMaps.DoorsOn"/>); пусто — не знаем.</summary>
    // shortcut: обходит только путь по земле; лётом над дверью не следим — ящик у земли, перелёт выше, садимся по своей проверке
    public IReadOnlyList<MapTransfer> Doors { get; init; } = [];

    /// <param name="goal">Цель похода (<see cref="DriveState.Goal"/>); null — похода нет, сторожей нет.</param>
    /// <param name="margin">Запас к радиусу агра, как его ставит водитель (настройка + <see cref="Driver.AggroExtra"/>), м: им
    /// решается, накрывает ли шар цель, и шагают шары вперёд по ходу.</param>
    /// <param name="near">К чему идём, если <paramref name="goal"/> — место рядом с ним (встать на дальности).</param>
    public DriveWorld Read(WorldState world, Position? goal, float margin, Position? near = null)
    {
        _motion.Observe(world.Time, world.Npcs);
        var host = world.Host;
        var lift = host.Flying == true ? 0 : Chest;

        var npcs = world.Npcs.Where(n => n is { Kind: NpcKind.Npc, IsDead: false })
            .Select(n => new NavNpc(n.Wid, n.Position, n.Body?.Radius ?? 0, n.Body?.Height ?? 0)).ToList();
        // Двери — свои номера (отрицательные: WID не совпадут), по месту в списке: сетка держит препятствия по номеру
        for (var i = 0; i < Doors.Count; i++)
        {
            var door = Doors[i];
            if (goal is { } g && door.Holds(g) || near is { } n && door.Holds(n))
                continue;
            var e = door.Extents;
            npcs.Add(new NavNpc(-1 - i, new Position(door.Center.X, door.Center.Height - e.Height, door.Center.Y), Math.Max(e.X, e.Y), 2 * e.Height));
        }
        var mobs = new List<NavMob>();
        var guards = new List<NavMob>();
        foreach (var m in world.Mobs.Where(m => m is { IsDead: false, Aggressive: true, AggroRadius: > 0 } && m.Wid != host.TargetWid))
        {
            var onGround = m.Habitat is null || m.Lives(Habitat.Ground) && !m.Lives(Habitat.Air);
            var balls = Balls(m, margin);
            // Сторож — только по настоящему шару (первый): шар-прогноз, накрывший цель, убирается один, остальные остаются
            if (Covers(balls[0], m.AggroRadius + margin, goal, lift) || Covers(balls[0], m.AggroRadius + margin, near, lift))
            {
                // Пути он не помеха, но сесть рядом с ним нельзя: отдельный список, шар настоящий
                guards.Add(new NavMob(m.Wid, m.Position, m.AggroRadius, onGround));
                continue;
            }
            balls.RemoveAll(at => Covers(at, m.AggroRadius + margin, goal, lift) || Covers(at, m.AggroRadius + margin, near, lift));
            // Шары одного моба — свои номера: сетка держит препятствия по номеру (WID — младшие 32 бита)
            mobs.AddRange(balls.Select((at, i) => new NavMob((long)i << 32 | m.Wid, at, m.AggroRadius, onGround)));
        }
        return new DriveWorld(npcs, mobs, guards);
    }

    // Где моб сейчас и, если идёт, — где будет по ходу: шаги по полрадиуса, чтобы между шарами не было щелей
    private List<Position> Balls(NpcInfo m, float margin)
    {
        var balls = new List<Position> { m.Position };
        var v = _motion.Velocity(m.Wid);
        if (v is { X: 0, Y: 0, Height: 0 })
            return balls;
        var radius = m.AggroRadius + margin;
        // Полоса постоянной длины, от расстояния до перса не зависит: иначе она сокращается на подходе и обход перекидывается
        // на другую сторону
        var moving = (float)Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Height * v.Height);
        var ahead = Math.Min(MobMotion.MaxAhead, MobMotion.MaxStrip / moving);
        var travel = moving * ahead;
        var steps = (int)Math.Ceiling(travel / (radius / 2));
        for (var i = 1; i <= steps; i++)
        {
            var t = ahead * i / steps;
            balls.Add(new Position(m.Position.X + v.X * t, m.Position.Height + v.Height * t, m.Position.Y + v.Y * t));
        }
        return balls;
    }

    private static bool Covers(Position ball, float radius, Position? point, float lift)
        => point is { } p && ball.DistanceTo(new Position(p.X, p.Height + lift, p.Y)) <= radius;
}
