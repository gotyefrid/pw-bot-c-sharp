using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Travel;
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
/// К ресурсу — водитель (<see cref="DriveWalk"/>): одним походом на дальность копания (<see cref="Reach.Gather"/>) в обход агра (в
/// полёте — лётом к самому ресурсу), потом «копать». Пешком не дойти (водитель не дошёл или <see cref="StuckFor"/> не ближе) — к ресурсу
/// лётом (водитель взлетит сам, из воды тоже), здесь не летаем — ресурс бросаем; минуту не ближе — бросаем.
/// Сели у точки «в воздухе» (бой, пет) — к ресурсу лётом, если так быстрее, чем пешком (время обоих путей — у водителя).
/// </para>
/// <para>
/// Пет заранее (<paramref name="petAhead"/>, обход): ресурс в зоне агра агрессивного моба или наш путь к нему (уже с обходом агра)
/// всё равно заходит в зону — значит, обойти нельзя. Тогда идём как обычно, а в <see cref="SummonNear"/> м от края такой зоны
/// встаём и зовём пета (<see cref="BrainContext.PetAheadUntil"/>: пет зовётся и без боя и не отзывается до конца ресурса): в полёте —
/// летающего прямо в воздухе; есть только наземный — садимся водителем (остановиться; под нами агр или вода — к ближайшему месту вне
/// зон агра и не над водой) и идём к ресурсу уже с петом. Уже в зоне, сесть негде или пет не появился за <see cref="PetWait"/>
/// (считаем только время, пока ждём его сами) — к ресурсу без пета, как раньше.
/// Пет уже призван (остался после боя), а у ресурса такие мобы — он нужен так же: не отзываем до конца ресурса. Мы в полёте, а пет и
/// сторожа наземные — у края агра садимся той же посадкой (не в агр, не в воду) и идём к ресурсу пешком (не взлетаем, пока сторож
/// здесь). Сели, пет призван — наземного сторожа сначала убивает бой по просьбе сбора (<see cref="FightState.Prey"/>), а не мы
/// первыми в агре: к ресурсу идём, когда сторожа убиты.
/// </para>
/// <para>
/// Обход (<paramref name="petAhead"/>): больше <see cref="MaxCrowd"/> агрессивных мобов, чей агр достаёт до ресурса или до места, где
/// перс будет копать (шар агр + запас + <see cref="Reach.Gather"/> вокруг моба накрывает ресурс), — ресурс пропускаем:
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
    // Посадка ради наземного пета: водитель садится не в агр и не в воду
    private readonly DriveWalk _land = new();
    // Агр больше стольких агрессивных мобов достаёт до ресурса — пропускаем (обход)
    private const int MaxCrowd = DangerZones.MaxCrowd;

    // Какой шаг копания уже записан в лог — пишем каждый шаг один раз
    private GatherAction? _logged;
    private GatherPhase _loggedPhase;
    private readonly Dictionary<uint, int> _knockdowns = [];
    private readonly Dictionary<uint, int> _notStarted = [];

    public string Name => "сбор";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        if (!_scope.Enabled(c))
        {
            ReleasePrey(c);
            return false;
        }

        var w = c.World;
        var pending = c.Mine.OfType<GatherAction>().FirstOrDefault();

        // Копаем ресурс, ради которого звали пета заранее, — пет нужен до конца
        if (_petAsked && _petFor is { } petFor && pending?.Item.Id == petFor)
            c.PetAheadUntil = c.Now + PetHold;

        // Напали — ход бою; копание фоновое, его прервёт первое же действие боя (решает исполнитель); посадку ради пета бросаем
        if (c.Aggressor is { } aggressor)
        {
            _land.Stop(c);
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

        // Идёт бой или лут — не перебиваем (время просьбы бою — только пока бой стоит без дела)
        if (c.Fight.Busy)
        {
            _preyAt = c.Now;
            return false;
        }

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
            ReleasePrey(c);
            return false;
        }

        if (!resource.Special && w.BagFull)
            c.Say($"gather-into-stack-{resource.Id:X8}", $"Сумка полна, но добыча {resource.Name} ляжет в начатую стопку — копаю", seconds: 600);

        if (Unstick(c, resource))
            return true;

        if (PetFirst(c, resource))
            return true;

        // Просим бой убить сторожа, пока он не ударил нас первым: ход — бою (стоит ниже нас)
        if (AskGuardFight(c, resource))
            return false;

        if (TakeOff(c, resource))
            return true;

        // Сначала подходим (подлетаем) водителем на дальность копания в обход агра, потом копаем. Поход фоновый, как сам бег к
        // ресурсу: нападут — бой его перебьёт. Решили лететь — водитель взлетит сам
        var fly = _flyTo == resource.Id;
        switch (_walk.Approach(c, resource.Position, resource.Name, Reach.Gather, ActionPriority.Background, avoidAggro: true, air: fly, settle: true))
        {
            case DriveStatus.Walking:
                Status = $"{(fly || w.Host.Flying == true ? "лечу" : "иду")} к {resource.Name}, {resource.Offset.Direct:0} м";
                return true;
            case DriveStatus.Failed:
                return NotReached(c, resource, _walk.Failure);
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

    // Не в зоне опасного моба и не в толпе (агр по дороге обходит водитель); иначе — говорим (раз в 5 мин на ресурс) и не идём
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

        return true;
    }

    // Агрессивные мобы, чей агр достаёт до ресурса или до места, где перс будет копать: шар агр + запас + дальность копания вокруг
    // моба накрывает ресурс. Рядом, но агр не достаёт, — не считаем: пока копаем, такой не нападёт
    private static List<NpcInfo> Crowd(WorldState w, Position point, int margin)
        => w.Mobs.Where(m => DangerZones.Aggressive(m) && m.Position.DistanceTo(point) < m.AggroRadius + margin + Reach.Gather).ToList();

    // Пет заранее: true — ждём пета (зовёт поведение пета, оно раньше нас) или садимся ради наземного; false — идём к ресурсу
    private bool PetFirst(BrainContext c, GroundItem resource)
    {
        var w = c.World;
        var settings = c.Settings.Pet;
        if (!petAhead || !settings.Enabled || w.Pet is not { } pet || w.Host.InWater == true)
            return false;

        if (_petFor != resource.Id)
        {
            (_petFor, _petSince, _petAsked, _petGaveUp, _landFor) = (resource.Id, null, false, false, null);
            _land.Stop(c);
        }
        // Сели — посадка кончилась, когда её кончил водитель: слез с полётника — ещё падает, а «стоять» и призыв на лету игра
        // сбивает (пет «не подтвердился за 8 с»)
        if (_land.Active && w.Host.Flying == false && _land.State(c) is not { Done: false })
            _land.Stop(c);
        // Уже звали ради этого ресурса — пет нужен до конца (пришёл — не отзываем, даже если мобы ушли)
        if (_petAsked)
            c.PetAheadUntil = c.Now + PetHold;
        var margin = c.Settings.Walk.AggroMargin;
        if (pet.IsSummoned)
        {
            _petSince = null;
            // Пет уже здесь (остался после боя), а у ресурса агрессивные мобы — он нужен: не отзываем до конца ресурса (05.12: отозвали
            // за 3 с без боя, тут же захотели снова — и к волку пошли без пета)
            var held = Guards(c, resource, margin);
            if (!_petAsked && held.Count > 0)
            {
                _petAsked = true;
                c.PetAheadUntil = c.Now + PetHold;
                c.Log.Info($"{resource.Name}: {string.Join("; ", held.Select(g => g.Why))} — пет уже призван, не отзываю");
            }
            return LandAtAggroEdge(c, resource, pet, held, margin);
        }
        if (_petGaveUp)
            return false;

        var guards = Guards(c, resource, margin);
        // Звали, а пет ещё не пришёл (здесь не призвать — в мелкой воде), а у ресурса и на известном пути к нему агра больше нет — пет
        // не нужен: не ждём его, просто идём
        if (_petAsked && !_land.Active && guards.Count == 0)
        {
            (_petAsked, _petSince) = (false, null);
            c.PetAheadUntil = DateTime.MinValue;
            c.Log.Info($"{resource.Name}: наш путь к ресурсу теперь вне агра — пет не нужен, иду без него");
            return false;
        }
        if (guards.Count == 0 && !_land.Active)
            return false;

        // До края зоны ещё далеко — идём дальше; уже в зоне — звать поздно
        var host = w.Host.Position;
        if (w.Mobs.FirstOrDefault(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, host, margin)) is { } inside)
            return GiveUpPet(c, resource, $"уже в зоне агра {inside.Name}");
        // Садимся (водитель мог увести к месту посадки) — от края зоны уже отлетели, но решение принято
        if (!_land.Active && !guards.Any(g => host.HorizontalDistanceTo(g.Mob.Position) <= g.Mob.AggroRadius + margin + SummonNear))
            return false;

        var where = PetPicker.Where(w.Host, c.Water);
        // Мобы у ресурса наземные (драться с ними — на земле), а мы в полёте — летающего не зовём: сразу садимся и зовём наземного
        // (03.12: позвали пчелу, оборотни напали — сели уже под ударами и меняли пета после боя). Решили садиться — до посадки так
        var groundFight = w.Host.Flying == true && PetPicker.Pick(pet, settings, Habitat.Ground, out _) is not null
                          && (_land.Active || guards.Count > 0 && guards.All(g => g.Mob.Lives(Habitat.Ground) && !g.Mob.Lives(Habitat.Air)));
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

        // В полёте, а пет только наземный — садимся водителем: остановиться; под нами агр или вода — к ближайшему месту вне зон агра
        // и не над водой (в агре нападут раньше пета, в воде его не призвать)
        if (w.Host.Flying != true && !_land.Active || PetPicker.Pick(pet, settings, Habitat.Ground, out _) is null)
            return false;

        _petAsked = true;
        _landFor = resource.Id;
        Status = "сажусь, чтобы позвать наземного пета";
        switch (Land(c, host, margin, out var started))
        {
            case DriveStatus.Walking:
                if (started)
                    c.Log.Info($"{resource.Name}: {why} — сажусь (не в агр и не в воду), позову наземного пета и пойду с ним");
                return true;
            case DriveStatus.Failed:
                return GiveUpPet(c, resource, $"сесть не вышло: {_land.Failure}");
            default:
                // Сел — со следующего хода зовём наземного здесь
                return true;
        }
    }

    // Пет уже призван, мы в полёте, а сторожа ресурса и пет наземные: у края их агра (как при призыве пета, SummonNear) садимся
    // той же посадкой и идём к ресурсу пешком с петом. Уже в зоне агра, сторож летающий, пет летающий или сесть не вышло — как раньше:
    // false, сбор летит к ресурсу
    private bool LandAtAggroEdge(BrainContext c, GroundItem resource, PetState pet, List<(NpcInfo Mob, string Why)> guards, int margin)
    {
        var w = c.World;
        var host = w.Host.Position;
        if (_petGaveUp || !_land.Active && (w.Host.Flying != true || guards.Count == 0
                || !guards.All(g => g.Mob.Lives(Habitat.Ground) && !g.Mob.Lives(Habitat.Air))
                || pet.Summoned is not { Habitat: not null } summoned || summoned.Lives(Habitat.Air)
                || w.Mobs.Any(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, host, margin))
                || !guards.Any(g => host.HorizontalDistanceTo(g.Mob.Position) <= g.Mob.AggroRadius + margin + SummonNear)))
            return false;

        Status = "сажусь у края агра — пет уже призван";
        _landFor = resource.Id;
        switch (Land(c, host, margin, out var started))
        {
            case DriveStatus.Walking:
                if (started)
                    c.Log.Info($"{resource.Name}: {string.Join("; ", guards.Select(g => g.Why))} — сажусь у края агра, пойду с петом");
                return true;
            case DriveStatus.Failed:
                // Пета не трогаем (он нужен и пешком), только не пробуем сесть второй раз на этот ресурс
                _petGaveUp = true;
                _land.Stop(c);
                c.Log.Info($"Сесть у края агра не вышло ({_land.Failure}) — к {resource.Name} лётом");
                return false;
            default:
                return true;
        }
    }

    // Посадка водителем: остановиться; под нами агр или вода — к ближайшему месту вне зон агра и не над водой (в агре нападут раньше
    // пета, в воде его не призвать). started — посадка началась на этом ходу
    private DriveStatus Land(BrainContext c, Position host, int margin, out bool started)
    {
        started = !_land.Active;
        if (started)
            StopForPet(c);
        var options = new DriveOptions
        {
            What = "посадки", Air = new AirCosts(), Land = true, AvoidAggro = true, AggroMargin = margin, Costs = DriveWalk.Costs(c),
        };
        var status = _land.Step(c, _land.Goal ?? host, options);
        started &= _land.Active;
        return status;
    }

    // Из-за кого нужен пет: моб, в зоне которого ресурс, и моб, в зону которого заходит остаток пути водителя к ресурсу (путь уже
    // с обходом агра — значит, обойти нельзя). Путь запоминаем, пока водитель ведёт: ждём пета — поход стоит, а путь тот же. Пути
    // ещё нет — только у ресурса. Пройденное не смотрим: прямая от перса назад к началу пути срезала обход зоны (04.12: «путь не
    // обходит агр» в 5 м от чистого ресурса — садились и звали пета зря)
    private List<(NpcInfo Mob, string Why)> Guards(BrainContext c, GroundItem resource, int margin)
    {
        var w = c.World;
        var result = w.Mobs
            .Where(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, resource.Position, margin))
            .Select(m => (m, $"{m.Name} в {m.Position.HorizontalDistanceTo(resource.Position):0} м от ресурса (агр {m.AggroRadius} м)"))
            .ToList();

        if (_walk.State(c) is { } state && _walk.Goal?.HorizontalDistanceTo(resource.Position) <= GoalNear)
            (_pathFor, _path) = (resource.Id, state.Points.Skip(Math.Max(1, state.Next)).Select(p => p.At).ToList());
        if (_pathFor == resource.Id)
        {
            var from = w.Host.Position;
            foreach (var to in _path)
            {
                foreach (var m in DangerZones.AggressiveAround(w, from, to, margin).Where(m => result.All(r => r.Item1.Wid != m.Wid)))
                    result.Add((m, $"путь к ресурсу не обходит агр {m.Name} (агр {m.AggroRadius} м)"));
                from = to;
            }
        }

        return result;
    }

    // Поход к ресурсу: цель не дальше этого от него
    private const float GoalNear = 4f;

    // Остаток пути водителя к ресурсу (для какого ресурса)
    private uint? _pathFor;
    private List<Position> _path = [];

    // Сели ради наземного сторожа, пет призван — до подхода к ресурсу просим бой убить сторожа (FightState.Prey, как ассист и задания):
    // бьёт бой из «Общего» (подойти, скилл, приказ пету), а не мы, входя в агр первыми. Сторожей по одному, ближайший к ресурсу первым;
    // опасных (уход) и толпу (> MaxCrowd — ресурс пропускает Safe) не просим. Просьба снимается: сторож убит или пропал, ресурс сменился
    // или пропал, бой не взялся за него PreyLimit (бросил — «не нужен»). true — просьба стоит, ход боя
    private bool AskGuardFight(BrainContext c, GroundItem resource)
    {
        var w = c.World;
        if (_prey != 0)
        {
            if (_preyFor != resource.Id || !w.Mobs.Any(m => m.Wid == _prey && !m.IsDead))
            {
                c.Log.Info($"{resource.Name}: сторожа больше нет — к ресурсу");
                ReleasePrey(c);
            }
            else if (c.Now - _preyAt > PreyLimit)
            {
                c.Log.Info($"{resource.Name}: бой не взялся за сторожа за {PreyLimit.TotalSeconds:0} с — к ресурсу как есть");
                _preyDropped.Add(_prey);
                ReleasePrey(c);
            }
            else
            {
                Status = "сторож у ресурса — его бьёт бой с петом";
                return true;
            }
        }

        var margin = c.Settings.Walk.AggroMargin;
        if (_landFor != resource.Id || _petGaveUp || w.Host.Flying != false || w.Host.InWater == true || c.Fight.Prey != 0
            || !c.Settings.Pet.Enabled || w.Pet is not { IsSummoned: true }
            || w.Mobs.Any(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, w.Host.Position, margin)))
            return false;

        var guards = Guards(c, resource, margin);
        if (guards.Count > MaxCrowd)
            return false;
        var guard = guards.Select(g => g.Mob)
            .Where(m => m.Lives(Habitat.Ground) && !m.Lives(Habitat.Air) && !DangerZones.Flee(m, c.Settings.Route) && !_preyDropped.Contains(m.Wid))
            .OrderBy(m => m.Position.HorizontalDistanceTo(resource.Position))
            .FirstOrDefault();
        if (guard is null)
            return false;

        _walk.Stop(c);
        (_prey, _preyFor, _preyAt) = (guard.Wid, resource.Id, c.Now);
        c.Fight.Prey = guard.Wid;
        c.Fight.PetLeads = true;
        c.Log.Info($"{resource.Name}: сторож {guard.Name} в {guard.Position.HorizontalDistanceTo(resource.Position):0} м от ресурса — прошу бой убить его с петом, пока я вне агра");
        Status = "сторож у ресурса — его бьёт бой с петом";
        return true;
    }

    private void ReleasePrey(BrainContext c)
    {
        if (_prey == 0)
            return;
        if (c.Fight.Prey == _prey)
            c.Fight.Prey = 0;
        c.Fight.PetLeads = false;
        _prey = 0;
    }

    // Кого просили убить у ресурса _preyFor, с каких пор бой стоит без дела; кого бой бросил (не просим второй раз)
    private uint _prey;
    private uint? _preyFor;
    private DateTime _preyAt;
    private static readonly TimeSpan PreyLimit = TimeSpan.FromSeconds(60);
    private readonly HashSet<uint> _preyDropped = [];

    // Взлёт на земле у точки «в воздухе» (сели для боя или ради пета): к ресурсу лётом, если так быстрее, чем пешком — время обоих
    // путей у водителя (по скоростям перса) плюс взлёт; разница меньше TakeOffGain — пешком. Пока водитель считает — идём пешком;
    // решаем один раз на ресурс. Наземный пет, позванный заранее, — пешком: он должен идти рядом. Решили лететь — подход лётом (взлетит
    // водитель); true — ход занят (сначала отзываем пета)
    private bool TakeOff(BrainContext c, GroundItem resource)
    {
        var w = c.World;
        if (!_scope.AirPoint(c) || w.Host.Flying != false || w.Host.InWater == true
            || w.HasFlyer == false || !c.Runner.Capabilities.Has(Capability.FlyTo))
            return false;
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
        // Сели ради сторожа этого ресурса, а он ещё здесь — к ресурсу пешком с петом, какой бы ни была среда пета: правило выше
        // берёт только пета, который по справочнику живёт на земле и не в воздухе (у «и там, и там» среды нет — взлетали в агр без пета).
        // Пути пешком нет — решает оценка ниже
        var landed = _landFor == resource.Id && !_petGaveUp && Guards(c, resource, c.Settings.Walk.AggroMargin).Count > 0;
        // Всё лётом — взлетаем, если до ресурса не пара шагов
        if (!landed && _scope.AlwaysFly(c))
        {
            _takeOffFor = resource.Id;
            if (host.HorizontalDistanceTo(resource.Position) <= Reach.Gather + 1)
                return false;
            c.Log.Info($"К {resource.Name} — лётом (всё лётом)");
            _flyTo = resource.Id;
            return Up(c, resource);
        }

        // Время пешком и лётом — у водителя (без хода); пока считает — идём пешком, решим, когда посчитает
        if (_estimateFor != resource.Id)
            (_estimateFor, _estimate) = (resource.Id, c.Executor.Control.Driver?.Estimate(host, resource.Position));
        if (_estimate is not { IsCompleted: true } estimate)
        {
            if (_estimate is null)
                _takeOffFor = resource.Id;
            return false;
        }
        _takeOffFor = resource.Id;
        var (ground, air) = estimate.Status == TaskStatus.RanToCompletion ? estimate.Result : (null, null);
        if (air is not { } airSeconds)
            return false;
        var flying = airSeconds + TakeOffSeconds;
        var walkText = ground is { } g ? $"пешком {g:0} с" : "пешком пути нет";
        if (ground is { } walk && (landed || walk - flying < TakeOffGain))
        {
            c.Log.Info($"К {resource.Name}: {walkText}, лётом {flying:0} с — иду пешком{(landed ? " (сели ради сторожа)" : "")}");
            return false;
        }

        c.Log.Info($"К {resource.Name}: {walkText}, лётом {flying:0} с — взлетаю");
        _flyTo = resource.Id;
        return Up(c, resource);
    }

    // К какому ресурсу решили лететь; время пешком и лётом — для какого ресурса и задача водителя
    private uint? _flyTo;
    private uint? _estimateFor;
    private Task<(float? Ground, float? Air)>? _estimate;

    // Взлёт решён. Пет «на время боя» призван, а боя нет — сначала отозвать: отзыв через 3 с после взлёта отменил бы полёт
    // (05.12: перс висел 1,5–2 с). true — отзываем (ход занят); взлетит водитель на подходе
    private bool Up(BrainContext c, GroundItem resource)
    {
        if (!PetBehavior.RecallBeforeTakeOff(c))
            return false;
        _walk.Stop(c);
        Status = $"отзываю пета, потом взлетаю к {resource.Name}";
        return true;
    }

    // Взлёт — около секунды; лётом должно выйти быстрее хотя бы на столько, иначе пешком (не взлетать ради мелочи)
    private const float TakeOffSeconds = 1.5f;
    private const float TakeOffGain = 2f;
    private uint? _takeOffFor;
    // Ради какого ресурса сели (посадка водителем у края агра сторожа); к нему не взлетаем, пока сторож здесь
    private uint? _landFor;

    private bool GiveUpPet(BrainContext c, GroundItem resource, string why)
    {
        _petGaveUp = true;
        _land.Stop(c);
        c.PetAheadUntil = DateTime.MinValue;
        c.Log.Info($"Пета заранее не зову ({why}) — к {resource.Name} без него");
        return false;
    }

    // Ждём пета на месте: свой подход — стоп
    private void StopForPet(BrainContext c) => _walk.Stop(c);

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
        _walk.OnOutcome(c, outcome);
        _land.OnOutcome(c, outcome);
        if (outcome.Action is not GatherAction gather)
            return;

        var id = gather.Item.Id;
        switch (outcome.Status)
        {
            case ActionStatus.Confirmed:
                _knockdowns.Remove(id);
                _notStarted.Remove(id);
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
    // CloserBy (или водитель не дошёл) — к ресурсу лётом (NotReached). GiveUpAfter нет продвижения вообще — ресурс бросаем на
    // GiveUpFor. Пока идёт бой (мы здесь не ходим) или ждём пета, время не идёт
    private static readonly TimeSpan StuckFor = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GiveUpFor = TimeSpan.FromMinutes(10);
    private const float CloserBy = 1f;
    private static readonly TimeSpan TickGap = TimeSpan.FromSeconds(2);

    private uint? _progressFor;
    private float _closest;
    private DateTime _closerAt;
    private DateTime _lastTick;

    private bool Unstick(BrainContext c, GroundItem resource)
    {
        var w = c.World;
        var distance = w.Host.Position.HorizontalDistanceTo(resource.Position);
        if (_progressFor != resource.Id)
            (_progressFor, _closest, _closerAt) = (resource.Id, distance, c.Now);
        else
        {
            // Время идёт, только пока идём к ресурсу (водитель ведёт, игра ведёт к нему копанием): ждём пета, дерёмся — нет
            var approaching = _walk.Active || c.Mine.OfType<GatherAction>().Any(g => g.Phase == GatherPhase.Approach);
            if (c.Now - _lastTick > TickGap || !approaching)
                _closerAt += c.Now - _lastTick;
        }
        _lastTick = c.Now;

        // Подошли ближе или уже у ресурса (копаем) — продвижение есть
        if (distance <= _closest - CloserBy || distance <= Reach.Gather + 1)
        {
            _closest = Math.Min(_closest, distance);
            _closerAt = c.Now;
        }

        if (c.Now - _closerAt >= GiveUpAfter)
            return GiveUp(c, resource, $"{GiveUpAfter.TotalSeconds:0} с не подхожу ближе ({distance:0} м)");

        if (w.Host.Flying != false || _flyTo == resource.Id || c.Now - _closerAt < StuckFor
            || _scope.FlyWhenStuck(c) && (w.HasFlyer == false || !c.Runner.Capabilities.Has(Capability.FlyTo)))
            return false;
        return NotReached(c, resource, $"{StuckFor.TotalSeconds:0} с пешком не подхожу ближе ({distance:0} м)");
    }

    // Пешком не дойти. Можно лететь — к ресурсу лётом (водитель взлетит сам, из воды тоже), без посадки ради пета: посадка вернула
    // бы туда же. Здесь не летаем (IGatherScope.FlyWhenStuck: фарм мобов с центром на земле), нечем или уже летим — бросаем на GiveUpFor
    private bool NotReached(BrainContext c, GroundItem resource, string why)
    {
        var w = c.World;
        if (!_scope.FlyWhenStuck(c))
            return GiveUp(c, resource, $"{why}, а здесь не летаю");
        if (w.Host.Flying == true || _flyTo == resource.Id || w.HasFlyer == false || !c.Runner.Capabilities.Has(Capability.FlyTo))
            return GiveUp(c, resource, why);

        _walk.Stop(c);
        _land.Stop(c);
        foreach (var gather in c.Mine.OfType<GatherAction>().ToList())
            c.Forget(gather);
        (_flyTo, _takeOffFor, _petGaveUp, _closerAt) = (resource.Id, resource.Id, true, c.Now);
        c.Log.Warning($"{resource.Name}: {why}{(c.Water.Wet ? $" ({c.Water})" : "")} — взлетаю, дальше лётом");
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
        _progressFor = null;
        return false;
    }

    // Поход к ресурсу
    private readonly DriveWalk _walk = new();

    public void Reset()
    {
        _walk.Reset();
        _skipped.Clear();
        _knockdowns.Clear();
        _notStarted.Clear();
        _petFor = null;
        _petGaveUp = false;
        _land.Reset();
        (_prey, _preyFor) = (0, null);
        _preyDropped.Clear();
        (_takeOffFor, _flyTo, _estimateFor, _estimate, _pathFor, _landFor) = (null, null, null, null, null, null);
        _progressFor = null;
        Status = null;
    }
}
