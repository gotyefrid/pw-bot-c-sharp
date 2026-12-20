using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>Чем кончился поход к точке: дошёл или нет, почему, где перс.</summary>
public sealed record GoResult(bool Arrived, string Text, Position At);

/// <summary>
/// Телепорт по дороге к дальней цели (<see cref="TeleportPlan"/>): мастера рядом — видимые и по файлу клиента (мастер ли — по
/// справочнику игры, <see cref="WorldReader.TeleportsOf"/>), выбрать, подойти (<paramref name="walk"/> — водителем: поход кончается
/// «стоять», а «стоять» и «привет» игра принимает одним ходом — замер), «привет», дождаться окна мастера, через секунду — просьба,
/// ждать перса у точки, закрыть окно. Не перенёс — точку в <paramref name="refused"/> (больше не просим) и пешком. Агент
/// (<see cref="ClientConnection.Go"/>) и Probe nav go --teleport.
/// </summary>
/// <param name="walk">Дойти до точки за время (водитель: кончает поход «стоять»).</param>
/// <param name="act">Действие в игру с проверкой результата.</param>
/// <param name="info">Лог: почему телепорт или пешком, чем кончилось.</param>
/// <param name="refused">Номера точек (<see cref="TeleportPoint.Id"/>), куда мастер не перенёс.</param>
/// <param name="estimate">Секунды отсюда до цели без телепорта по оценке водителя; null (или вернула null) — по прямой.</param>
public sealed class TeleportWalk(Func<Position, TimeSpan, CancellationToken, GoResult> walk, WorldReader reader, Func<WorldState> read, GuidePoints guide,
    Func<GameAction, AgentResult> act, Action<string> info, Action<string> warning, ICollection<int> refused,
    Func<Position, Position, float?>? estimate = null)
{
    // Подойти к мастеру ближе этого, м (у ведомых так же: дальше «привет» не проходит)
    private const float TalkDistance = 4f;
    private const float NpcStop = 2.5f;
    // Мастер по файлу клиента стоит не точно там: искать его в снимке не дальше этого от места из файла, м
    private const float MasterSearch = 30f;
    // Телепорт вышел, если перс оказался ближе этого к точке, м (как у агента и ведомых)
    private const float AtPoint = 20f;
    private static readonly TimeSpan TeleportWait = TimeSpan.FromSeconds(10);
    // Окно мастера после «привет» — ждать столько; не открылось — «привет» ещё раз, всего HelloTries
    private static readonly TimeSpan WindowWait = TimeSpan.FromSeconds(2);
    private const int HelloTries = 2;

    /// <summary>Точка для лога и ответа агенту: «(x; y; h высота)».</summary>
    public static string Fmt(Position p) => string.Format(CultureInfo.GetCultureInfo("ru-RU"), "({0:0.0}; {1:0.0}; h {2:0.0})", p.X, p.Y, p.Height);

    /// <summary>Телепорт или пешком отсюда до цели (<see cref="TeleportPlan.Choose"/>); <paramref name="why"/> — почему.</summary>
    public TeleportChoice? Choose(Position goal, out string why)
    {
        var world = read();
        var here = world.Host.Position;
        var masters = Masters(world, here);
        // Агент летит, только если уже в воздухе (как и оценка пути без телепорта)
        float? fly = world.Host.Flying == true ? world.Host.FlySpeed ?? new AirCosts().FlySpeed : null;
        return TeleportPlan.Choose(here, goal, masters, world.Host.Money, world.Host.RunSpeed ?? Travel.NavCosts.RunSpeed, refused, out why,
            world.OpenWaypoints, masters.Count > 0 ? estimate?.Invoke(here, goal) : null, fly, map: world.Map?.Id);
    }

    /// <summary>
    /// Телепорт, если он быстрее пешего (иначе ничего не делает). Что вышло или почему пешком — строкой для ответа (и в лог).
    /// </summary>
    public string Run(Position goal, TimeSpan limit, CancellationToken cancel)
    {
        var choice = Choose(goal, out var why);
        info($"Идти в {Fmt(goal)} — {why}");
        if (choice is null)
            return why;
        var world = read();

        var clock = Stopwatch.StartNew();
        var master = choice.Master;
        // К мастеру: сначала к месту из файла (или где видим), рядом — к нему настоящему
        var npc = Visible(world, master);
        for (var leg = 0; leg < 2; leg++)
        {
            var at = npc?.Position ?? master.At;
            if (read().Host.Position.HorizontalDistanceTo(at) <= TalkDistance)
                break;
            var left = limit - clock.Elapsed;
            if (left <= TimeSpan.Zero || cancel.IsCancellationRequested)
                return $"к мастеру {master.Name} не успел";
            var walked = walk(Short(read().Host.Position, at, NpcStop), left, cancel);
            npc = Visible(read(), master);
            if (!walked.Arrived && npc is null)
                return $"к мастеру {master.Name} не дошёл ({walked.Text}) — пешком";
        }
        if (npc is null || read().Host.Position.HorizontalDistanceTo(npc.Position) > TalkDistance + 1)
            return $"мастера {master.Name} у места из файла клиента нет — пешком";

        var point = npc.Teleports?.FirstOrDefault(p => p.Id == choice.Point.Id) ?? choice.Point;
        if (Hello(npc) is { } problem)
            return $"мастер {master.Name}: {problem} — пешком";
        act(new NpcTeleportAction(point.Index, point.Name));
        var wait = Stopwatch.StartNew();
        var moved = false;
        while (wait.Elapsed < TeleportWait && !cancel.IsCancellationRequested)
        {
            Thread.Sleep(250);
            if (read().Host.Position.HorizontalDistanceTo(point.Position) <= AtPoint)
            {
                moved = true;
                break;
            }
        }
        // Окно мастера остаётся открытым — закрыть (и после отказа)
        act(new NpcDialogCloseAction());
        if (!moved)
        {
            refused.Add(point.Id);
            warning($"Телепорт в «{point.Name}» не вышел (точка не открыта, мало денег или уровня?) — больше её не прошу, иду пешком");
            return $"телепорт в «{point.Name}» не вышел — пешком";
        }
        info($"Телепорт в «{point.Name}» ✓ {Fmt(read().Host.Position)}");
        return $"телепорт в «{point.Name}» (цена {point.Fee}) ✓";
    }

    // «Привет» и окно мастера (по снимку; окно на сервере не найдено — просто ждём ответа). null — открыто, можно просить
    private string? Hello(NpcInfo npc)
    {
        for (var attempt = 0; attempt < HelloTries; attempt++)
        {
            var hello = act(new NpcHelloAction(npc.Wid));
            if (!hello.Ok)
                return $"«привет» не прошёл ({hello.Text})";
            var clock = Stopwatch.StartNew();
            bool? open = null;
            do
            {
                Thread.Sleep(100);
                open = read().NpcDialogOpen;
            }
            while (open == false && clock.Elapsed < WindowWait);
            // Просьба до ответа сервера на «привет» — «Служба недоступна» (как у ведомых)
            if (clock.Elapsed < NpcDeal.DialogWait)
                Thread.Sleep(NpcDeal.DialogWait - clock.Elapsed);
            if (open != false)
                return null;
            info($"Окно мастера {npc.Name} не открылось — «привет» ещё раз");
        }
        return "окно не открылось";
    }

    /// <summary>Мастера не дальше <paramref name="radius"/> м от перса (для показа в Probe).</summary>
    public List<TeleportMaster> Nearby(float radius)
    {
        var world = read();
        return Masters(world, world.Host.Position, radius);
    }

    private List<TeleportMaster> Masters(WorldState world, Position here, float radius = TeleportPlan.MaxToMaster)
        => Masters(world, here, guide, reader, radius);

    /// <summary>
    /// Мастера не дальше <paramref name="radius"/>: видимые (точки — из снимка) и по файлу клиента (мастер ли — по справочнику
    /// игры) — и те, кого снимок ещё не видит.
    /// </summary>
    public static List<TeleportMaster> Masters(WorldState world, Position here, GuidePoints guide, WorldReader reader,
        float radius = TeleportPlan.MaxToMaster)
    {
        var masters = new List<TeleportMaster>();
        foreach (var n in world.Npcs)
            if (n.Teleports is { Count: > 0 } points && masters.All(m => m.Tid != n.Tid))
                masters.Add(new TeleportMaster(n.Tid, n.Name, n.Position, points));
        // Вид записи «NPC» — у любого NPC в снимке (нет — не сверяем, см. DestinationsOf)
        var sample = world.Npcs.FirstOrDefault(n => n.Kind == NpcKind.Npc && n.Tid > 0)?.Tid ?? 0;
        foreach (var tid in guide.Within(here, radius).Select(e => e.Tid).Distinct())
        {
            // Место — мира: точка у двери на другую карту (мастер Морая у входа в Морай) — не он
            if (masters.Any(m => m.Tid == tid) || reader.TeleportsOf(tid, sample) is not { Count: > 0 } points
                || guide.WorldPlaces(tid).OrderBy(p => p.HorizontalDistanceTo(here)).Select(p => (Position?)p).FirstOrDefault() is not { } at
                || at.HorizontalDistanceTo(here) > radius)
                continue;
            masters.Add(new TeleportMaster(tid, $"мастер телепортации (tid {tid})", at, points));
        }
        return masters;
    }

    /// <summary>
    /// Мастера всей карты по файлу клиента (каждое место вида; мастер ли — по справочнику игры) — для пересадки: к ним от перса
    /// не идём, только от точки телепорта. <paramref name="sample"/> — tid любого NPC (<see cref="WorldReader.TeleportsOf"/>).
    /// </summary>
    public static List<TeleportMaster> AllMasters(GuidePoints guide, WorldReader reader, int sample)
    {
        var masters = new List<TeleportMaster>();
        foreach (var tid in guide.Tids)
            if (reader.TeleportsOf(tid, sample) is { Count: > 0 } points)
                foreach (var at in guide.WorldPlaces(tid))
                    masters.Add(new TeleportMaster(tid, $"мастер телепортации (tid {tid})", at, points));
        return masters;
    }

    // Мастер в снимке: тот же вид, не дальше MasterSearch от места, где ждём
    private static NpcInfo? Visible(WorldState world, TeleportMaster master)
        => world.Npcs.Where(n => n.Tid == master.Tid && !n.IsDead && n.Position.HorizontalDistanceTo(master.At) <= MasterSearch)
            .OrderBy(n => n.Position.HorizontalDistanceTo(master.At)).FirstOrDefault();

    // Точка на прямой от a к b, не доходя stop м (высота — b)
    private static Position Short(Position a, Position b, float stop)
    {
        var d = a.HorizontalDistanceTo(b);
        var keep = d <= stop ? 0f : (d - stop) / d;
        return new Position(a.X + (b.X - a.X) * keep, b.Height, a.Y + (b.Y - a.Y) * keep);
    }
}
