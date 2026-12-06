using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Navigation;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Копать ресурсы: что и где — <see cref="IGatherScope"/> (фарм — в радиусе фарма по списку лута, обход — у точки по своему
/// списку). Стоит перед боем: пока рядом есть ресурсы из списка — копаем их подряд, потом мобы.
/// Бой и лут не перебиваем; напали на перса или пета — бросаем копание, бой убивает нападающего, потом копаем дальше.
/// Без инструмента (кирки) в сумке к ресурсам не подходим. Сумка полна — копаем только то, чья добыча (по справочнику игры,
/// <see cref="GroundItem.Mine"/>) целиком ляжет в начатые стопки. Ресурс выше уровня персонажа (по справочнику) не копаем. «Нересурсы» (<see cref="GroundItem.Special"/>: квестовые,
/// особые) — только если их название явно в списке, и тогда без всяких условий: просто пробуем копать.
/// Ресурс в зоне опасного моба (<see cref="IGatherScope.Guard"/>, у обхода) не копаем — проверяем каждый раз заново: моб мог уйти.
/// <para>
/// Обход в полёте (<see cref="IGatherScope.FromAbove"/>): к ресурсу ниже перса сначала летим сами на своей высоте точно над ним,
/// потом «копать» — игра ведёт к ресурсу по прямой, то есть вертикально вниз, мимо мобов вокруг. Путь (к точке над ресурсом и вниз)
/// тоже проверяем на зоны опасных мобов. Не долетели над ресурсом дважды (упёрлись) — копаем как раньше, путь выберет игра.
/// Над ресурсом вниз — тоже сами, полётом до <see cref="DescentStop"/> м над ним (игра при «копать» ведёт медленнее), потом «копать»;
/// не спустились (упёрлись) — «копать» сразу.
/// Выкопали ресурс, у точки есть ещё — сначала вертикально вверх на высоту точки (<see cref="IGatherScope.FlightHeight"/>), оттуда
/// над следующим и вниз; ресурс в <see cref="NoClimbWithin"/> м — копаем сразу, без подъёма.
/// </para>
/// <para>
/// Пет заранее (<paramref name="petAhead"/>, обход): ресурс в зоне агра агрессивного моба или наш путь к нему (уже с обходом агра)
/// всё равно заходит в зону — значит, обойти нельзя. Тогда идём как обычно, а в <see cref="SummonNear"/> м от края такой зоны
/// встаём и зовём пета (<see cref="BrainContext.PetAheadUntil"/>: пет зовётся и без боя и не отзывается до конца ресурса): в полёте —
/// летающего прямо в воздухе; есть только наземный — садимся, если под нами не достанут и не вода, иначе — сначала летим к ближайшему
/// месту вне зон агра и не над водой (не дальше <see cref="LandSearch"/> м, в любую сторону), и идём к ресурсу уже с петом. Перед
/// посадкой — остановиться в воздухе (<see cref="LandingStop"/>): слезть на ходу — по инерции упадём дальше, в зону. Уже в зоне,
/// сесть негде или пет не появился за <see cref="PetWait"/> (считаем только время, пока ждём его сами) — к ресурсу без пета, как раньше.
/// Пет уже призван (остался после боя), а у ресурса такие мобы — он нужен так же: не отзываем до конца ресурса.
/// </para>
/// <para>
/// Обход (<paramref name="petAhead"/>): больше <see cref="MaxCrowd"/> агрессивных мобов, чей агр достаёт до ресурса или до места, где
/// перс будет копать (шар агр + запас + <see cref="ApproachWalk.PickupReach"/> вокруг моба накрывает ресурс), — ресурс пропускаем:
/// с толпой не справиться и с петом. Мобы рядом, но с агром не до ресурса, — не толпа.
/// </para>
/// </summary>
public sealed class GatherBehavior(IReadOnlyCollection<uint> tools, IGatherScope? scope = null, bool petAhead = false) : IBehavior
{
    private readonly IGatherScope _scope = scope ?? FarmAreaScope.Instance;

    // Не вышло (не дошли, копание не началось, сбили N раз подряд) — ресурс бросаем на время
    private static readonly TimeSpan SkipFor = TimeSpan.FromMinutes(1);
    private const int KnockdownsToSkip = 3;
    // Копание не началось (дошли и стоим) — пробуем снова; столько раз подряд — бросаем
    private const int StartsToSkip = 3;

    // Над ресурсом — ближе этого по горизонтали; ресурс ниже перса меньше чем на столько — подлетать сверху незачем
    private const float AboveTolerance = 2f;
    private const float MinDrop = 3f;
    // Ниже высоты полёта больше чем на столько — сначала вверх; ресурс ближе этого по карте — подниматься незачем, копаем сразу
    private const float ClimbFirst = 3f;
    private const float NoClimbWithin = 5f;
    // Столько раз не долетели над ресурсом — копаем без подлёта
    private const int AboveFailuresToGiveUp = 2;
    // Над ресурсом: спускаемся полётом (быстрее, чем ведёт игра при «копать») до этой высоты над ним, дальше — «копать»
    private const float DescentStop = 2f;

    private readonly Dictionary<uint, DateTime> _skipped = [];

    // Пет заранее: держим «нужен» столько после последней работы с ресурсом; ждём пета не дольше
    private static readonly TimeSpan PetHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PetWait = TimeSpan.FromSeconds(20);
    // Ради какого ресурса зовём пета, с каких пор, и что уже сказали в лог
    private uint? _petFor;
    private DateTime? _petSince;
    // Когда последний раз ждали пета сами; ход был у других дольше PetPaused (бой, банки, пет отходил от воды) — это время не считаем
    private DateTime _petLast;
    private static readonly TimeSpan PetPaused = TimeSpan.FromSeconds(1);
    // Зовём пета, когда до края зоны агра осталось столько, м
    private const float SummonNear = 8f;
    private bool _petAsked;
    private bool _petGaveUp;
    // Под нами зона агра — летим сюда (место вне зон), там сядем
    private Position? _landAt;
    // Перед посадкой ради пета — остановиться в воздухе; садимся ли на этом ходу
    private readonly LandingStop _landStop = new();
    private bool _landing;
    // Ищем, где сесть, не дальше этого, м; от края зоны — с этим запасом, м
    private const float LandSearch = DryLand.Search;
    private const float LandSpare = 2f;
    // Агр больше стольких агрессивных мобов достаёт до ресурса — пропускаем (обход)
    private const int MaxCrowd = DangerZones.MaxCrowd;

    // Какой шаг копания уже записан в лог — пишем каждый шаг один раз
    private GatherAction? _logged;
    private GatherPhase _loggedPhase;
    private readonly Dictionary<uint, int> _knockdowns = [];
    private readonly Dictionary<uint, int> _notStarted = [];

    // Подлёт сверху: к какому ресурсу летим сейчас и сколько раз не долетели над каждым
    private GroundItem? _above;
    private readonly Dictionary<uint, int> _aboveFailures = [];
    // Спуск к ресурсу: идёт ли сейчас, и к каким ресурсам не вышло (упёрлись) — к ним «копать» сразу, путь выберет игра
    private bool _descending;
    private readonly HashSet<uint> _descentFailed = [];

    public string Name => "сбор";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (!_scope.Enabled(c))
            return false;

        var w = c.World;
        var pending = c.Mine.OfType<GatherAction>().FirstOrDefault();

        // Копаем или летим над ресурсом, ради которого звали пета заранее, — пет нужен до конца
        if (_petAsked && _petFor is { } petFor && (pending?.Item.Id == petFor || _above?.Id == petFor))
            c.PetAheadUntil = c.Now + PetHold;

        // Напали — ход бою; копание фоновое, его прервёт первое же действие боя (решает исполнитель)
        if (TargetSelector.Aggressor(w) is { } aggressor)
        {
            _landStop.Cancel(c);
            if (pending is not null)
                c.Say($"gather-attacked-{pending.Item.Id:X8}", $"{aggressor.Name} напал — бросаю копать {pending.Item.Name}", seconds: 600);
            return false;
        }

        if (pending is not null)
        {
            // Игра ведёт к ресурсу, а не подходим — та же страховка, что у нашего пути
            if (pending.Phase == GatherPhase.Approach && Unstick(c, pending.Item))
                return true;
            if (_skipped.ContainsKey(pending.Item.Id))
                return false;
            LogStep(c, pending);
            Status = Step(w, pending);
            return true;
        }

        // Летим над ресурсом: пока он на месте и путь чист — ждём; пропал (выкопали другие) или путь закрыл моб — бросаем
        if (c.Mine.OfType<MoveAction>().FirstOrDefault() is { } above && _above is { } target)
        {
            var now = w.GroundItems.FirstOrDefault(i => i.Id == target.Id);
            if (now is not null && Safe(c, now) && !Unstick(c, now) && !_skipped.ContainsKey(now.Id))
            {
                if (PetFirst(c, now))
                    return true;
                Status = _descending
                    ? $"спускаюсь к {target.Name}, {w.Host.Position.Height - target.Position.Height:0} м"
                    : $"лечу над {target.Name}, {w.Host.Position.HorizontalDistanceTo(target.Position):0} м";
                return true;
            }

            c.Forget(above);
            _above = null;
            _descending = false;
            if (now is null)
                c.Log.Info($"{target.Name} пропал, пока летел над ним");
        }

        // Идёт бой или лут — не перебиваем
        if (c.Fight.Busy)
            return false;

        foreach (var expired in _skipped.Where(s => s.Value <= c.Now).Select(s => s.Key).ToList())
            _skipped.Remove(expired);

        var near = w.GroundItems
            .Where(i => i.Kind == GroundItemKind.Resource && !_skipped.ContainsKey(i.Id) && _scope.InArea(c, i.Position))
            .ToList();
        // Нересурс (квестовый, особый) — только если явно в списке, и тогда без условий: ни инструмент, ни сумку, ни квест не проверяем
        var special = near.Where(i => i.Special && _scope.Listed(c, i.Name));
        var resource = special.Concat(Regular(c, near.Where(i => !i.Special)))
            .OrderBy(i => i.Offset.Direct)
            .FirstOrDefault(i => Safe(c, i));
        if (resource is null)
        {
            // Шли к ресурсу, а его выкопали другие (или стал не нужен) — шаг к нему не долетать: обход сразу идёт дальше
            if (_walk.Active)
                c.Log.Info("Ресурс, к которому шёл, пропал — дальше");
            _walk.Stop(c);
            return false;
        }

        if (!resource.Special && w.BagFull)
            c.Say($"gather-into-stack-{resource.Id:X8}", $"Сумка полна, но добыча {resource.Name} ляжет в начатую стопку — копаю", seconds: 600);

        if (Unstick(c, resource))
            return true;

        if (PetFirst(c, resource))
            return true;

        if (Over(c, resource) is { } over)
        {
            var host = w.Host.Position;
            var climb = host.HorizontalDistanceTo(over) <= AboveTolerance;
            Status = climb ? $"поднимаюсь на высоту точки, потом над {resource.Name}" : $"лечу над {resource.Name}, {resource.Offset.Horizontal:0} м";
            var move = new MoveAction(over, AboveTolerance, fly: true) { Priority = ActionPriority.Background };
            var flown = c.Send(move);
            if (flown == SubmitStatus.Sent)
            {
                _above = resource;
                c.Log.Info(climb
                    ? $"Поднимаюсь на высоту точки (+{over.Height - host.Height:0} м), потом над {resource.Name}{_scope.Where(c)}, {resource.Offset}"
                    : $"Лечу над {resource.Name}{_scope.Where(c)}, {resource.Offset}");
            }
            return flown is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
        }

        // Уже над ресурсом, а он далеко внизу — вниз полётом, «копать» — у самого ресурса
        if (Descent(c, resource) is { } down)
        {
            Status = $"спускаюсь к {resource.Name}, {w.Host.Position.Height - resource.Position.Height:0} м";
            var move = new MoveAction(down, AboveTolerance, fly: true) { Priority = ActionPriority.Background };
            var flown = c.Send(move);
            if (flown == SubmitStatus.Sent)
            {
                (_above, _descending) = (resource, true);
                c.Log.Info($"Спускаюсь к {resource.Name}{_scope.Where(c)}, {resource.Offset}");
            }
            if (flown is SubmitStatus.Sent or SubmitStatus.AlreadyPending)
                return true;
            // Спуск не отправился — копаем сразу, путь выберет игра
            _descentFailed.Add(resource.Id);
            c.Log.Info($"Не спустился к {resource.Name} (полёт не отправился) — копаю, путь выберет игра");
        }

        if (TakeOff(c, resource))
            return true;

        // Сначала подходим (подлетаем) нашим путём на 2,5 м в обход агра, потом копаем. Шаги фоновые, как сам бег к ресурсу:
        // нападут — бой их перебьёт
        if (_walk.Step(c, resource.Position, resource.Name, ApproachWalk.PickupReach, ActionPriority.Background, avoidAggro: true))
        {
            Status = $"иду к {resource.Name}, {resource.Offset.Direct:0} м";
            return true;
        }

        Status = $"иду к {resource.Name}, {resource.Offset.Direct:0} м";
        var gather = new GatherAction(resource);
        var sent = c.Send(gather);
        if (sent == SubmitStatus.Sent)
        {
            c.Log.Info($"Бегу к {resource.Name}{_scope.Where(c)}, {resource.Offset}");
            (_logged, _loggedPhase) = (gather, GatherPhase.Approach);
        }
        return sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
    }

    // Новый шаг копания — строка в лог: «Копаю … дошёл за», «Выкопал … жду добычу»
    private void LogStep(BrainContext c, GatherAction gather)
    {
        if (ReferenceEquals(_logged, gather) && _loggedPhase == gather.Phase)
            return;

        (_logged, _loggedPhase) = (gather, gather.Phase);
        var name = gather.Item.Name;
        switch (gather.Phase)
        {
            case GatherPhase.Digging:
                var bar = c.World.Host.Gather is { TotalMs: > 0 } g ? $", полоска {g.TotalMs / 1000.0:0} с" : "";
                c.Log.Info($"Копаю {name}: дошёл за {gather.WalkTime?.TotalSeconds:0.0} с{bar}");
                break;
            case GatherPhase.Dug:
                c.Log.Info($"Выкопал {name} за {gather.DigTime?.TotalSeconds:0.0} с, жду добычу");
                break;
        }
    }

    // Какой шаг копания идёт — для строки состояния
    private static string Step(WorldState w, GatherAction gather)
    {
        var name = gather.Item.Name;
        switch (gather.Phase)
        {
            case GatherPhase.Digging when w.Host.Gather is { TotalMs: > 0 } g:
                return $"копаю {name}, {g.ElapsedMs / 1000.0:0} из {g.TotalMs / 1000.0:0} с";
            case GatherPhase.Digging:
                return $"копаю {name}";
            case GatherPhase.Dug:
                return $"выкопал {name}, жду добычу";
            default:
                var item = w.GroundItems.FirstOrDefault(i => i.Id == gather.Item.Id) ?? gather.Item;
                return $"иду к {name}, {item.Offset.Direct:0} м";
        }
    }

    // Куда лететь сначала: ниже высоты полёта — вертикально вверх на неё; иначе — на этой высоте над ресурсом; null — подлёт сверху
    // не нужен (не обход в полёте, ресурс не ниже, уже над ним, не долетали дважды) — сразу копать
    private Position? Over(BrainContext c, GroundItem item)
    {
        var host = c.World.Host.Position;
        var horizontal = host.HorizontalDistanceTo(item.Position);
        if (!_scope.FromAbove(c) || OurPath(c) || horizontal <= AboveTolerance
            || (_aboveFailures.TryGetValue(item.Id, out var failures) && failures >= AboveFailuresToGiveUp))
            return null;

        var height = Height(c, horizontal);
        if (item.Position.Height > height - MinDrop)
            return null;
        return host.Height < height - ClimbFirst
            ? new Position(host.X, height, host.Y)
            : new Position(item.Position.X, Math.Max(host.Height, height), item.Position.Y);
    }

    // Куда спускаться: обход в полёте, перс над ресурсом (по карте ближе AboveTolerance) и выше него больше чем на MinDrop над
    // точкой остановки; null — спуск не нужен или к этому ресурсу не вышел
    private Position? Descent(BrainContext c, GroundItem item)
    {
        var host = c.World.Host.Position;
        if (!_scope.FromAbove(c) || OurPath(c) || _descentFailed.Contains(item.Id) || host.HorizontalDistanceTo(item.Position) > AboveTolerance
            || host.Height - item.Position.Height < DescentStop + MinDrop)
            return null;
        return new Position(item.Position.X, item.Position.Height + DescentStop, item.Position.Y);
    }

    // Наш путь годится: к ресурсу — одним путём (в воздухе — наискосок, в обход гор и агра), без «вверх — над ним — вниз»; в воде — тоже
    private static bool OurPath(BrainContext c) => c.Planner is not null;

    // Высота подлёта: не ниже высоты полёта точки; ресурс рядом — своя
    private float Height(BrainContext c, float horizontal)
    {
        var host = c.World.Host.Position.Height;
        return horizontal > NoClimbWithin && _scope.FlightHeight(c) is { } flight ? Math.Max(host, flight) : host;
    }

    // Не в зоне опасного моба, и путь к нему (сверху — над ним и вниз) не через зону; иначе — говорим (раз в 5 мин на ресурс) и не летим
    private bool Safe(BrainContext c, GroundItem item)
    {
        if (_scope.Guard(c, item.Position) is { } guard)
        {
            c.Say($"gather-danger-{item.Id:X8}",
                $"Не копаю {item.Name}: рядом опасный {guard.Name} (ур. {guard.Level}, агро {guard.AggroRadius} м) — " +
                $"{guard.Position.HorizontalDistanceTo(item.Position):0} м от ресурса", seconds: 300);
            return false;
        }

        if (petAhead && Crowd(c.World, item.Position, c.Settings.Walk.AggroMargin) is { Count: > MaxCrowd } crowd)
        {
            c.Say($"gather-crowd-{item.Id:X8}",
                $"Не копаю {item.Name}: рядом {crowd.Count} агрессивных моба ({Names(crowd)}), их агр достаёт до ресурса — пропускаю", seconds: 300);
            return false;
        }

        // Нашим путём агр по дороге обойдём (или пройдём краем, если обхода нет) — пропускать ресурс незачем
        if (!_scope.FromAbove(c) || OurPath(c))
            return true;

        // Сверху путь — (вертикально вверх на высоту полёта,) к точке над ресурсом и вертикально вниз; без подлёта (уже над ним,
        // не долетали) — прямо к нему
        var host = c.World.Host.Position;
        NpcInfo? onPath;
        if (Over(c, item) is { } first)
        {
            var top = new Position(item.Position.X, first.Height, item.Position.Y);
            onPath = _scope.GuardOnPath(c, host, first) ?? _scope.GuardOnPath(c, first, top) ?? _scope.GuardOnPath(c, top, item.Position);
        }
        else
            onPath = _scope.GuardOnPath(c, host, item.Position);
        if (onPath is null)
            return true;

        c.Say($"gather-danger-path-{item.Id:X8}",
            $"Не копаю {item.Name}: по пути к нему опасный {onPath.Name} (ур. {onPath.Level}, агро {onPath.AggroRadius} м)", seconds: 300);
        return false;
    }

    // Агрессивные мобы, чей агр достаёт до ресурса или до места, где перс будет копать: шар агр + запас + дальность копания вокруг
    // моба накрывает ресурс. Рядом, но агр не достаёт, — не считаем: пока копаем, такой не нападёт
    private static List<NpcInfo> Crowd(WorldState w, Position point, int margin)
        => w.Mobs.Where(m => DangerZones.Aggressive(m) && m.Position.DistanceTo(point) < m.AggroRadius + margin + ApproachWalk.PickupReach).ToList();

    // Пет заранее: true — ждём пета (зовёт поведение пета, оно раньше нас) или садимся ради наземного; false — идём к ресурсу
    private bool PetFirst(BrainContext c, GroundItem resource)
    {
        _landing = false;
        var busy = PetFirstStep(c, resource);
        // Посадку на этом ходу не продолжили (мобы ушли, летим к другому месту, без пета) — «зависнуть» не держит тело
        if (!_landing)
            _landStop.Cancel(c);
        return busy;
    }

    private bool PetFirstStep(BrainContext c, GroundItem resource)
    {
        var w = c.World;
        var settings = c.Settings.Pet;
        if (!petAhead || !settings.Enabled || w.Pet is not { } pet || w.Host.InWater == true)
            return false;

        if (_petFor != resource.Id)
            (_petFor, _petSince, _petAsked, _petGaveUp, _landAt) = (resource.Id, null, false, false, null);
        // Уже звали ради этого ресурса — пет нужен до конца (пришёл — не отзываем, даже если мобы ушли)
        if (_petAsked)
            c.PetAheadUntil = c.Now + PetHold;
        var margin = c.Settings.Walk.AggroMargin;
        if (pet.IsSummoned)
        {
            (_landAt, _petSince) = (null, null);
            // Пет уже здесь (остался после боя), а у ресурса агрессивные мобы — он нужен: не отзываем до конца ресурса (05.12: отозвали
            // за 3 с без боя, тут же захотели снова — и к волку пошли без пета)
            if (!_petAsked && Guards(c, resource, margin) is { Count: > 0 } held)
            {
                _petAsked = true;
                c.PetAheadUntil = c.Now + PetHold;
                c.Log.Info($"{resource.Name}: {string.Join("; ", held.Select(g => g.Why))} — пет уже призван, не отзываю");
            }
            return false;
        }
        if (_petGaveUp)
        {
            _landAt = null;
            return false;
        }

        var guards = Guards(c, resource, margin);
        // Звали, а пет ещё не пришёл (здесь не призвать — в мелкой воде), и наш путь к ресурсу теперь целиком вне агра — пет не
        // нужен: не ждём его, просто идём
        if (_petAsked && _landAt is null && guards.Count == 0 && PathTo(c, resource))
        {
            (_petAsked, _petSince) = (false, null);
            c.PetAheadUntil = DateTime.MinValue;
            c.Log.Info($"{resource.Name}: наш путь к ресурсу теперь вне агра — пет не нужен, иду без него");
            return false;
        }
        if (guards.Count == 0 && _landAt is null)
            return false;

        // До края зоны ещё далеко — идём дальше; уже в зоне — звать поздно
        var host = w.Host.Position;
        if (w.Mobs.FirstOrDefault(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, host, margin)) is { } inside)
            return GiveUpPet(c, resource, $"уже в зоне агра {inside.Name}");
        // Летим к месту посадки — от края зоны уже отлетели, но решение принято
        if (_landAt is null && !guards.Any(g => host.HorizontalDistanceTo(g.Mob.Position) <= g.Mob.AggroRadius + margin + SummonNear))
            return false;

        var where = PetPicker.Where(w.Host, c.Water);
        // Мобы у ресурса наземные (драться с ними — на земле), а мы в полёте — летающего не зовём: сразу садимся и зовём наземного
        // (03.12: позвали пчелу, оборотни напали — сели уже под ударами и меняли пета после боя). Решили садиться — до посадки так
        var groundFight = w.Host.Flying == true && PetPicker.Pick(pet, settings, Habitat.Ground, out _) is not null
                          && (_landAt is not null || guards.Count > 0 && guards.All(g => g.Mob.Lives(Habitat.Ground) && !g.Mob.Lives(Habitat.Air)));
        var here = groundFight ? null : PetPicker.Pick(pet, settings, where, out _);
        // Стоим в воде (у берега идём по дну) — наземного здесь не призвать (игра: «Здесь невозможно призвать питомца»); водного нет
        if (here is null && c.Water.Wet)
            return GiveUpPet(c, resource, "под ногами вода — пета здесь не призвать");

        c.PetAheadUntil = c.Now + PetHold;
        // Ждём пета только своими ходами: пока ход был у других, время не идёт (05.12: таймер шёл с ожидания до боя с големом — после
        // боя через секунду «пет не появился за 20 с», и к волку пошли без пета)
        if (_petSince is null)
            _petSince = c.Now;
        else if (c.Now - _petLast > PetPaused)
            _petSince += c.Now - _petLast;
        _petLast = c.Now;
        if (c.Now - _petSince > PetWait)
            return GiveUpPet(c, resource, $"пет не появился за {PetWait.TotalSeconds:0} с");

        if (here is { IsAlive: false } && w.Skill(c.Skills.RevivePet) is not { IsReady: true })
            return GiveUpPet(c, resource, "пет мёртв, воскрешение не готово");

        var why = string.Join("; ", guards.Select(g => g.Why));
        if (here is not null)
        {
            StopForPet(c);
            if (!_petAsked)
                c.Log.Info($"{resource.Name}: {why} — зову пета заранее{(w.Host.Flying == true ? ", в полёте" : "")}");
            _petAsked = true;
            Status = "зову пета заранее — у ресурса агрессивные мобы";
            return true;
        }

        // В полёте, а пет только наземный — садимся, если под нами не достанут (по карте вне зон агра) и не вода
        if (w.Host.Flying != true || PetPicker.Pick(pet, settings, Habitat.Ground, out _) is null)
            return false;
        if (w.Mobs.FirstOrDefault(m => DangerZones.Aggressive(m) && m.Position.HorizontalDistanceTo(host) < m.AggroRadius + margin) is { } below)
            return FlyToLand(c, resource, why, $"зона агра {below.Name}", margin);
        if (Wet(c, host.X, host.Y))
            return FlyToLand(c, resource, why, "вода", margin);

        StopForPet(c);
        _petAsked = true;
        Status = "сажусь, чтобы позвать наземного пета";
        if (c.Mine.OfType<FlyAction>().Any())
            return true;
        _landing = true;
        if (!_landStop.Stopped(c))
        {
            Status = "останавливаюсь, потом сяду и позову наземного пета";
            return true;
        }
        var sent = c.Send(new FlyAction(up: false) { Priority = ActionPriority.Normal });
        if (sent == SubmitStatus.Sent)
            c.Log.Info($"{resource.Name}: {why} — сажусь у края зоны, позову наземного пета и пойду с ним");
        if (sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending)
            return true;
        return GiveUpPet(c, resource, "сесть не вышло");
    }

    // Из-за кого нужен пет: моб, в зоне которого ресурс, и моб, в зону которого заходит остаток нашего пути к ресурсу (путь уже
    // с обходом агра — значит, обойти нельзя). Без нашего пути — только у ресурса. Пройденное не смотрим: прямая от перса назад к
    // началу пути срезала обход зоны (04.12: «путь не обходит агр» в 5 м от чистого ресурса — садились и звали пета зря)
    private static List<(NpcInfo Mob, string Why)> Guards(BrainContext c, GroundItem resource, int margin)
    {
        var w = c.World;
        var result = w.Mobs
            .Where(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, resource.Position, margin))
            .Select(m => (m, $"{m.Name} в {m.Position.HorizontalDistanceTo(resource.Position):0} м от ресурса (агр {m.AggroRadius} м)"))
            .ToList();

        if (PathTo(c, resource) && c.Walk!.Path!.Points is var points)
        {
            var from = w.Host.Position;
            foreach (var to in points.Skip(Math.Max(1, c.Walk.Next)))
            {
                foreach (var m in DangerZones.AggressiveAround(w, from, to, margin).Where(m => result.All(r => r.Item1.Wid != m.Wid)))
                    result.Add((m, $"путь к ресурсу не обходит агр {m.Name} (агр {m.AggroRadius} м)"));
                from = to;
            }
        }

        return result;
    }

    // Наш путь ведёт к этому ресурсу: цель пути не дальше этого от него (подход — на 2,5 м)
    private const float GoalNear = 4f;

    // Наш путь построен, и он — к этому ресурсу
    private static bool PathTo(BrainContext c, GroundItem resource)
        => c.Walk is { Path.Points.Count: > 0 } walk && walk.Goal.HorizontalDistanceTo(resource.Position) <= GoalNear;

    // Взлёт на земле у точки «в воздухе» (сели для боя или ради пета): к ресурсу лётом, если так быстрее, чем пешком — сравниваем
    // время обоих наших путей (по скоростям перса) плюс взлёт; разница меньше TakeOffGain — пешком. Решаем один раз на ресурс.
    // Наземный пет, позванный заранее, — пешком: он должен идти рядом. true — взлетаем (ход занят)
    private bool TakeOff(BrainContext c, GroundItem resource)
    {
        var w = c.World;
        if (!_scope.AirPoint(c) || w.Host.Flying != false || w.Host.InWater == true
            || w.HasFlyer == false || !c.Runner.Capabilities.Has(Capability.FlyTo))
            return false;
        if (c.Mine.OfType<FlyAction>().Any())
        {
            Status = $"взлетаю — к {resource.Name} лётом быстрее";
            return true;
        }
        if (_flyTo == resource.Id)
            return Up(c, resource);
        if (_takeOffFor == resource.Id)
            return false;

        var host = w.Host.Position;
        if (c.PetAhead && w.Pet is { ActiveCage: int active } pet && pet.InCage(active) is { Habitat: not null } summoned && !summoned.Lives(Habitat.Air))
        {
            _takeOffFor = resource.Id;
            c.Log.Info($"К {resource.Name} — пешком: с наземным петом");
            return false;
        }
        // Всё лётом — взлетаем, если до ресурса не пара шагов
        if (_scope.AlwaysFly(c))
        {
            _takeOffFor = resource.Id;
            if (host.HorizontalDistanceTo(resource.Position) <= ApproachWalk.PickupReach + 1)
                return false;
            c.Log.Info($"К {resource.Name} — лётом (всё лётом)");
            _flyTo = resource.Id;
            return Up(c, resource);
        }

        // Без нашего пути сравнить не с чем — пешком; место ещё не прочитано — пока идём пешком, решим, когда прочитается
        if (c.Planner is not { } planner || !planner.Ready(host, resource.Position))
            return false;

        var dangers = AirDanger.FromMobs(w.Npcs, c.Settings.Walk.AggroMargin);
        var ground = planner.Plan(host, resource.Position, PathMode.Ground, dangers);
        var air = planner.Plan(host, resource.Position, PathMode.Air, dangers);
        _takeOffFor = resource.Id;
        if (!air.Found)
            return false;
        var flying = air.Seconds + TakeOffSeconds;
        var walkText = ground.Found ? $"пешком {ground.Seconds:0} с" : "пешком пути нет";
        if (ground.Found && ground.Seconds - flying < TakeOffGain)
        {
            c.Log.Info($"К {resource.Name}: {walkText}, лётом {flying:0} с — иду пешком");
            return false;
        }

        c.Log.Info($"К {resource.Name}: {walkText}, лётом {flying:0} с — взлетаю");
        _flyTo = resource.Id;
        return Up(c, resource);
    }

    // К какому ресурсу решили лететь: взлёт может подождать отзыва пета
    private uint? _flyTo;

    // Взлёт решён. Пет «на время боя» призван, а боя нет — сначала отозвать: отзыв через 3 с после взлёта отменил бы полёт
    // (05.12: перс висел 1,5–2 с). «Полёт» не ушёл — пешком
    private bool Up(BrainContext c, GroundItem resource)
    {
        _walk.Stop(c);
        if (PetBehavior.RecallBeforeTakeOff(c))
        {
            Status = $"отзываю пета, потом взлетаю к {resource.Name}";
            return true;
        }
        Status = $"взлетаю — к {resource.Name}";
        var sent = c.Send(new FlyAction(up: true) { Priority = ActionPriority.Normal });
        if (sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending)
            return true;
        _flyTo = null;
        return false;
    }

    // Взлёт — около секунды; лётом должно выйти быстрее хотя бы на столько, иначе пешком (не взлетать ради мелочи)
    private const float TakeOffSeconds = 1.5f;
    private const float TakeOffGain = 2f;
    private uint? _takeOffFor;

    // Под нами зона агра или вода — летим к ближайшему месту вне всех зон и не над водой (любая сторона) на своей высоте; там сядем
    // (PetFirst увидит, что внизу чисто). Нет такого места в LandSearch м — без пета
    private bool FlyToLand(BrainContext c, GroundItem resource, string why, string below, int margin)
    {
        var host = c.World.Host.Position;
        if (_landAt is null)
        {
            if (LandingSpot(c, host, margin) is not { } spot)
                return GiveUpPet(c, resource, $"садиться негде: внизу {below}, свободного места ближе {LandSearch:0} м нет");
            _landAt = new Position(spot.X, host.Height, spot.Y);
            StopForPet(c);
            c.Log.Info($"{resource.Name}: {why} — внизу {below}; лечу к свободному месту в {host.HorizontalDistanceTo(spot):0} м, " +
                       "там сяду, позову наземного пета и пойду с ним");
        }

        _petAsked = true;
        Status = "лечу туда, где можно сесть и позвать пета";
        if (c.Mine.OfType<MoveAction>().Any())
            return true;
        var sent = c.Send(new MoveAction(_landAt.Value, AboveTolerance, fly: true) { Priority = ActionPriority.Normal });
        if (sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending)
            return true;
        return GiveUpPet(c, resource, "к месту посадки не полетел");
    }

    // Ближайшее к персу место, над которым нет зоны агра (по карте, с запасом LandSpare) и воды: кольца через 5 м до LandSearch,
    // на кольце — где дальше всего от края зон
    private static Position? LandingSpot(BrainContext c, Position host, int margin)
    {
        var mobs = c.World.Mobs.Where(DangerZones.Aggressive).ToList();
        float Clearance(float x, float y)
            => mobs.Count == 0 ? float.MaxValue
                : mobs.Min(m => m.Position.HorizontalDistanceTo(new Position(x, host.Height, y)) - m.AggroRadius - margin);
        return DryLand.Nearest(c, host, LandSearch, Clearance, LandSpare);
    }

    private static bool Wet(BrainContext c, float x, float y) => DryLand.Wet(c, x, y);

    private bool GiveUpPet(BrainContext c, GroundItem resource, string why)
    {
        _petGaveUp = true;
        _landAt = null;
        c.PetAheadUntil = DateTime.MinValue;
        c.Log.Info($"Пета заранее не зову ({why}) — к {resource.Name} без него");
        return false;
    }

    // Ждём пета на месте: свой подход и полёт над ресурсом — стоп
    private void StopForPet(BrainContext c)
    {
        _walk.Stop(c);
        foreach (var move in c.Mine.OfType<MoveAction>().ToList())
            c.Forget(move);
        (_above, _descending) = (null, false);
    }

    private static string Names(IReadOnlyCollection<NpcInfo> mobs)
        => string.Join(", ", mobs.GroupBy(m => m.Name).Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key));

    // Обычные ресурсы: нужна кирка в сумке, список лута разрешает, при полной сумке — добыча ляжет в начатые стопки
    private IEnumerable<GroundItem> Regular(BrainContext c, IEnumerable<GroundItem> resources)
    {
        var w = c.World;
        var allowed = resources.Where(i => _scope.Wanted(c, i.Name)).ToList();
        if (allowed.Count == 0)
            return [];

        // Не дорос — игра не даст копать; уровень неизвестен (0) — не проверяем
        var level = w.Host.Level;
        foreach (var low in allowed.Where(i => level > 0 && i.Mine?.LevelRequired > level))
            c.Say($"gather-level-{low.Tid}", $"Копать не буду: {low.Name} — нужен {low.Mine!.LevelRequired} уровень, у персонажа {level}", seconds: 1800);
        allowed = allowed.Where(i => level <= 0 || !(i.Mine?.LevelRequired > level)).ToList();
        if (allowed.Count == 0)
            return [];

        if (tools.Count == 0)
        {
            c.Say("gather-no-tools", "Копать не буду: для этого сервера неизвестно, какой предмет — кирка", LogLevel.Warning, 600);
            return [];
        }

        if (!w.Inventory.Any(i => tools.Contains(i.Tid)))
        {
            c.Say("gather-no-pickaxe", "Копать не буду: нет кирки в сумке", LogLevel.Warning, 300);
            return [];
        }

        var fits = allowed.Where(w.FitsInBag).ToList();
        if (fits.Count == 0)
            c.Say("gather-bag-full", "Копать не буду: сумка полна, а добыча ресурсов рядом не ляжет в начатые стопки", LogLevel.Warning, 300);
        return fits;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (_unsticking)
            _water.OnOutcome(c, outcome);
        if (outcome.Action is MoveAction)
        {
            // Не спустились (упёрлись в дерево, скалу) — к этому ресурсу «копать» сразу, путь выберет игра
            if (_descending && outcome.Status != ActionStatus.Confirmed && _above is { } low)
            {
                if (outcome.Status != ActionStatus.Cancelled)
                {
                    _descentFailed.Add(low.Id);
                    c.Log.Info($"Не спустился к {low.Name} ({outcome.Details}) — копаю, путь выберет игра");
                }
            }
            // Не долетели над ресурсом (упёрлись, сели) — ещё раз; дважды — копаем без подлёта, путь выберет игра
            else if (outcome.Status == ActionStatus.Rejected && _above is { } above)
            {
                var failures = _aboveFailures[above.Id] = _aboveFailures.TryGetValue(above.Id, out var n) ? n + 1 : 1;
                if (failures >= AboveFailuresToGiveUp)
                    c.Log.Warning($"Не долетел над {above.Name} {failures} раза ({outcome.Details}) — копаю без подлёта сверху");
            }
            _above = null;
            _descending = false;
            return;
        }

        if (outcome.Action is not GatherAction gather)
            return;

        var id = gather.Item.Id;
        switch (outcome.Status)
        {
            case ActionStatus.Confirmed:
                _knockdowns.Remove(id);
                _notStarted.Remove(id);
                _aboveFailures.Remove(id);
                _descentFailed.Remove(id);
                c.GatheredAt = c.Now;
                // Выкопали ресурс, ради которого звали пета заранее, — пет больше не нужен (бой — нужен бою, иначе его отзовут)
                if (_petAsked && _petFor == id)
                {
                    (_petAsked, _petSince) = (false, null);
                    c.PetAheadUntil = DateTime.MinValue;
                }
                // Добыча пришла в том же снимке, где кончилась копка, — шага «жду добычу» не было, «выкопал» пишем здесь
                if (gather.DigTime is { } dig && !(ReferenceEquals(_logged, gather) && _loggedPhase == GatherPhase.Dug))
                    c.Log.Info($"Выкопал {gather.Item.Name} за {dig.TotalSeconds:0.0} с");
                break;
            case ActionStatus.Cancelled:
                break;
            case ActionStatus.Rejected when gather.KnockedDown:
                // Сбили — копаем снова (нападающего сначала убьёт бой); сбивают раз за разом — бросаем
                _knockdowns[id] = _knockdowns.TryGetValue(id, out var n) ? n + 1 : 1;
                if (_knockdowns[id] >= KnockdownsToSkip)
                    Skip(c, gather, $"сбили {KnockdownsToSkip} раза подряд");
                break;
            case ActionStatus.Rejected when gather.NotStarted:
                // Копание не началось — ещё раз (бывает, игра не приняла команду); не началось StartsToSkip раза подряд — бросаем
                var tries = _notStarted[id] = _notStarted.TryGetValue(id, out var t) ? t + 1 : 1;
                if (tries >= StartsToSkip)
                    Skip(c, gather, $"{outcome.Details} ({StartsToSkip} раза подряд)");
                else
                    c.Log.Info($"{gather.Item.Name}: {outcome.Details} — пробую ещё раз ({tries + 1}/{StartsToSkip})");
                break;
            default:
                Skip(c, gather, outcome.Details);
                break;
        }
    }

    private void Skip(BrainContext c, GatherAction gather, string why)
    {
        _knockdowns.Remove(gather.Item.Id);
        _notStarted.Remove(gather.Item.Id);
        _skipped[gather.Item.Id] = c.Now + SkipFor;
        c.Log.Warning($"{gather.Item.Name}: {why} — не копаю {SkipFor.TotalMinutes:0} мин");
    }

    // Застревание (03.12: перс час прыгал по колено в пруду в 22 м от ресурса). Пешком StuckFor не стали ближе хотя бы на
    // CloserBy — взлетаем (плывём — сначала всплыть) и к ресурсу лётом, без посадки ради пета; здесь не летаем
    // (IGatherScope.FlyWhenStuck: фарм мобов с центром на земле) — ресурс сразу бросаем на GiveUpFor. GiveUpAfter нет
    // продвижения вообще — ресурс бросаем на GiveUpFor. Пока идёт бой (мы здесь не ходим), время не идёт
    private static readonly TimeSpan StuckFor = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GiveUpFor = TimeSpan.FromMinutes(10);
    private const float CloserBy = 1f;
    private static readonly TimeSpan TickGap = TimeSpan.FromSeconds(2);

    private uint? _progressFor;
    private float _closest;
    private DateTime _closerAt;
    private DateTime _lastTick;
    private bool _unsticking;
    private readonly WaterExit _water = new();

    private bool Unstick(BrainContext c, GroundItem resource)
    {
        var w = c.World;
        var distance = w.Host.Position.HorizontalDistanceTo(resource.Position);
        if (_progressFor != resource.Id)
        {
            (_progressFor, _closest, _closerAt, _unsticking) = (resource.Id, distance, c.Now, false);
            _water.Reset();
        }
        else
        {
            // Время идёт, только пока идём к ресурсу (нашим путём, игра ведёт к нему копанием, летим над ним): ждём пета, дерёмся — нет
            var approaching = _walk.Active || c.Mine.OfType<GatherAction>().Any(g => g.Phase == GatherPhase.Approach)
                              || _above?.Id == resource.Id;
            if (c.Now - _lastTick > TickGap || !approaching && !_unsticking)
                _closerAt += c.Now - _lastTick;
        }
        _lastTick = c.Now;

        // Подошли ближе или уже у ресурса (копаем) — продвижение есть
        if (distance <= _closest - CloserBy || distance <= ApproachWalk.PickupReach + 1)
        {
            _closest = Math.Min(_closest, distance);
            _closerAt = c.Now;
        }

        if (c.Now - _closerAt >= GiveUpAfter)
            return GiveUp(c, resource, $"{GiveUpAfter.TotalSeconds:0} с не подхожу ближе ({distance:0} м)");

        if (_unsticking)
        {
            if (w.Host.Flying == true)
            {
                _unsticking = false;
                _water.Reset();
                c.Log.Info($"Взлетел — к {resource.Name} лётом");
                return false;
            }
            Status = $"застрял — взлетаю, к {resource.Name} лётом";
            if (c.Water.Swimming)
            {
                if (_water.Step(c) == WaterExitStep.Failed)
                    _unsticking = false;
                return true;
            }
            if (!c.Mine.OfType<FlyAction>().Any())
                c.Send(new FlyAction(up: true) { Priority = ActionPriority.Normal });
            return true;
        }

        if (w.Host.Flying != false || c.Now - _closerAt < StuckFor)
            return false;
        if (!_scope.FlyWhenStuck(c))
            return GiveUp(c, resource, $"{StuckFor.TotalSeconds:0} с пешком не подхожу ближе ({distance:0} м), а здесь не летаю");
        if (w.HasFlyer == false || !c.Runner.Capabilities.Has(Capability.FlyTo))
            return false;

        _unsticking = true;
        _closerAt = c.Now;
        foreach (var gather in c.Mine.OfType<GatherAction>().ToList())
            c.Forget(gather);
        // Лётом и без пета: посадка ради пета вернула бы туда же
        (_takeOffFor, _petGaveUp, _landAt) = (resource.Id, true, null);
        _walk.Stop(c);
        c.Log.Warning($"{resource.Name}: {StuckFor.TotalSeconds:0} с пешком не подхожу ближе ({distance:0} м{(c.Water.Wet ? $", {c.Water}" : "")}) — " +
                      $"{(c.Water.Swimming ? "всплываю и " : "")}взлетаю, дальше лётом");
        return true;
    }

    // Ресурс бросаем на GiveUpFor: копание и путь к нему — тоже
    private bool GiveUp(BrainContext c, GroundItem resource, string why)
    {
        _skipped[resource.Id] = c.Now + GiveUpFor;
        foreach (var gather in c.Mine.OfType<GatherAction>().ToList())
            c.Forget(gather);
        c.Log.Warning($"{resource.Name}: {why} — не копаю {GiveUpFor.TotalMinutes:0} мин");
        _walk.Stop(c);
        (_progressFor, _unsticking) = (null, false);
        return false;
    }

    private readonly ApproachWalk _walk = new();

    public void Reset()
    {
        _walk.Reset();
        _skipped.Clear();
        _knockdowns.Clear();
        _notStarted.Clear();
        _above = null;
        _aboveFailures.Clear();
        _descending = false;
        _descentFailed.Clear();
        _petFor = null;
        _petGaveUp = false;
        _landAt = null;
        _landStop.Reset();
        (_takeOffFor, _flyTo) = (null, null);
        (_progressFor, _unsticking) = (null, false);
        _water.Reset();
        Status = null;
    }
}
