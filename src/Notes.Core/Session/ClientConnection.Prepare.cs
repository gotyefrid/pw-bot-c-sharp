using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Notes.Core.Brain;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>
/// Карта места заранее (<see cref="NavPrepare"/>): места бота — при «Старт», места мобов и NPC задания — когда оно появилось в журнале,
/// квадрат перса — раз в 30 с, пока бот работает. Очередь ходит раз в секунду своим таймером (до отключения: начатое достраивает
/// и после «Стоп»).
/// </summary>
public sealed partial class ClientConnection
{
    private static readonly TimeSpan PrepareStep = TimeSpan.FromSeconds(1);
    // Квадрат перса — раз в столько ходов очереди (30 с)
    private const int HereEvery = 30;
    // Мест моба задания — ближайших к персу: дальние на другом краю карты строить незачем
    private const int QuestSpots = 3;

    private readonly object _prepareGate = new();
    private readonly HashSet<int> _questsSeen = [];
    private Timer? _prepareTimer;
    private NavPrepare? _prepare;
    private int _prepareTicks;
    private QuestGuide? _prepareQuests;
    private string _prepareMap = MapInfo.MainWorld;
    private string? _mapStatus;

    /// <summary>Строится карта места — «строится карта места, N %»; null — не строится. Из потока таймера.</summary>
    public event Action<string?>? MapStatusChanged;

    // «Старт» и переход на другую карту: места бота — в очередь, таймер очереди — один на подключение
    private void PrepareMap(TravelKit travel, BotMode mode, BotSettings settings, QuestGuide? quests)
    {
        var prepare = travel.Prepare;
        var map = travel.Files?.Map ?? MapInfo.MainWorld;
        lock (_prepareGate)
        {
            // Очередь — карты, на которой бот: другая карта — свой набор пути, места заданий — заново
            (_prepare, _prepareQuests, _prepareTicks, _prepareMap) = (prepare, quests, 0, map);
            _questsSeen.Clear();
        }
        if (prepare is null)
            return;
        // Точки из настроек (маршрут, медитация, ремонт) — в мире; на другой карте — только где перс
        var here = _lastWorld?.Host.Position;
        Queue(prepare, map == MapInfo.MainWorld ? StartPlaces(mode, settings, here) : here is { } h ? [h] : []);
        lock (_lock)
            _prepareTimer ??= new Timer(_ => PrepareTick(), null, PrepareStep, PrepareStep);
    }

    private void PrepareTick()
    {
        if (!Monitor.TryEnter(_prepareGate))
            return;
        try
        {
            if (_prepare is not { } prepare)
                return;
            if (Bot is not null && _lastWorld is { } world)
            {
                if (++_prepareTicks % HereEvery == 0)
                    Queue(prepare, [world.Host.Position]);
                if (_prepareQuests is { } guide && world.Quests is { } quests)
                    foreach (var quest in quests.Where(q => _questsSeen.Add(q.Id)))
                        Queue(prepare, QuestPlaces(guide, quest, world.Host.Position, _prepareMap));
            }
            prepare.Tick();
            var status = prepare.Percent is { } percent ? $"строится карта места, {percent} %" : null;
            if (status != _mapStatus)
            {
                _mapStatus = status;
                MapStatusChanged?.Invoke(status);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Таймер: исключение отсюда закрыло бы программу
            _log.Warning($"Карта места: {e.Message}");
        }
        finally
        {
            Monitor.Exit(_prepareGate);
        }
    }

    private void Queue(NavPrepare prepare, IEnumerable<Position> places)
    {
        if (prepare.Add(places) is { Count: > 0 } quads)
            _logger.For(LogSources.Brain).Info($"Карта места: в очередь квадраты {string.Join(", ", quads)}");
    }

    // Где бот будет ходить: перс, центр фарма (только «Бить мобов»: в заданиях и обходе центра нет), точки маршрута, медитация, NPC ремонта,
    // точка смертей слива
    internal static IEnumerable<Position> StartPlaces(BotMode mode, BotSettings s, Position? here)
    {
        if (here is { } h)
            yield return h;
        if (mode is BotMode.Clicker or BotMode.Follow)
            yield break;
        if (mode == BotMode.GatherResources)
            foreach (var point in s.Route.Points)
                yield return point.Position;
        if (mode == BotMode.FarmMobs && s.Target.SelectedFarmPoint is { } farm)
            yield return farm.Position;
        if (s.Meditation.Enabled && s.Meditation.FindPoint() is { } sit)
            yield return sit.Position;
        if (s.Repair is { Enabled: true, FromBag: false, Npc: { } npc })
            yield return npc.Position;
        if (s.ExpDrain.Enabled && s.ExpDrain.FindDeathPoint() is { } death)
            yield return death.Position;
    }

    // Задание: ближайшие места мобов цели и NPC, которому сдавать, — те, что на этой карте
    private static IEnumerable<Position> QuestPlaces(QuestGuide guide, QuestInfo quest, Position here, string map)
    {
        IEnumerable<Position> Nearest(uint tid, int count) => guide.Points.Find((int)tid, map) is var (on, points) && on == map
            ? points.OrderBy(p => p.HorizontalDistanceTo(here)).Take(count)
            : [];
        foreach (var mob in quest.Monsters)
            foreach (var spot in Nearest(mob.Tid, QuestSpots))
                yield return spot;
        if (quest.AwardNpc != 0)
            foreach (var npc in Nearest(quest.AwardNpc, 1))
                yield return npc;
    }
}
