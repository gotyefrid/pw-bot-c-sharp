using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Пет для среды, где персонаж (<see cref="PetPicker"/>: в воздухе — летающий, на земле — наземный): не призван — призвать
/// (мёртв — воскресить), HP ниже порога — вылечить, голоден — покормить (если включено; чем — <see cref="Settings.PetSettings.Food"/>).
/// Выключен в настройках или петов нет (не друид) — поведение молча пропускается. «Только на время боя»
/// (<see cref="Settings.PetSettings.OnlyForFight"/>): без боя не призываем и не кормим, а через <see cref="CalmBeforeRecall"/>
/// после боя (вылечив) отзываем — когда перс и так стоит: отзыв — каст, на нём перс встаёт (бег и полёт не перебиваем). Перед
/// взлётом поведения отзывают пета сами (<see cref="RecallBeforeTakeOff"/>). Идёт ли бой — из <see cref="FightState"/>, как и у копания.
/// Лечение и воскрешение — срочные (<see cref="ActionPriority.Urgent"/>): что их пропускает вперёд, решает исполнитель.
/// </summary>
/// <param name="retreat">Куда отойти, если пет отсюда не призывается (обычно — центр фарма); null — некуда (или режим не даёт):
/// зовём снова там, где стоим.</param>
/// <param name="stepAside">Центра нет, а пет не призвался — отойти на 5–20 м (подальше от воды) и звать там (сбор ресурсов); false —
/// звать снова там, где стоим («Следовать»: держимся за главным).</param>
public sealed class PetBehavior(Func<BrainContext, Position?>? retreat = null, bool stepAside = false) : IBehavior
{
    // Боя нет столько — отзываем (не сразу: моб мог отойти на шаг, лут ещё собирается)
    private static readonly TimeSpan CalmBeforeRecall = TimeSpan.FromSeconds(3);
    private DateTime? _calmSince;

    // Где перс был на прошлом ходу: сдвинулся меньше этого — стоит, м
    private Position? _lastPlace;
    private const float StandStill = 0.1f;

    // Лечение не пошло — жмём снова быстро. Подтверждение (перезарядка) в игре видно через 1,8–2,1 с, поэтому не 2 с
    private static readonly TimeSpan HealTimeout = TimeSpan.FromSeconds(2.5);

    // Пету всё ещё нужно лечение, а оно перезаряжается: если ждать недолго — новую атаку не начинаем (лечение её тут же
    // сбило бы, каст и мана впустую), ждём лечение. Дольше — бьём как обычно
    private const int HealWaitMs = 3000;

    private readonly PetFeeding _feeding = new();

    // Пет не призвался: игра пишет «Здесь невозможно призвать питомца», если перс стоит вплотную к дереву или камню. На том же
    // месте звать бесполезно (бот так звал часами) — идём туда, куда велит режим (retreat: центр фарма), и зовём оттуда
    private bool _toCenter;
    private const float AtCenter = 2f;

    public string Name => "пет";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var settings = c.Settings.Pet;
        var pet = c.World.Pet;
        var here = c.World.Host.Position;
        var still = _lastPlace is { } last && last.DistanceTo(here) < StandStill;
        _lastPlace = here;
        if (!settings.Enabled || pet is null)
            return false;

        // «Только на время боя», а боя нет: пет скоро отзовём — не тот не меняем (отзыв, призыв, через 3 с снова отзыв — впустую)
        var calm = false;
        if (settings.OnlyForFight && c.Runner.Capabilities.Has(Capability.RecallPet))
        {
            // Бой — кто-то бьёт перса или пета, бой/лут уже идёт или сбор позвал пета заранее (у ресурса агрессивные мобы)
            if (TargetSelector.Aggressor(c.World) is not null || c.Fight.Busy || c.PetAhead)
                _calmSince = null;
            else
            {
                calm = true;
                _calmSince ??= c.Now;
                if (!pet.IsSummoned)
                {
                    Status = null;
                    return false;
                }
                // Отзыв — каст (~1 с), перс на нём встаёт: бег и полёт им не перебиваем — отзываем, когда перс и так стоит (докопал,
                // дошёл). 05.12: отзыв отменял полёт к следующей точке и бег к руде — перс висел 1,5–2 с, путь пересчитывался
                if (c.Now - _calmSince >= CalmBeforeRecall && !NeedsHeal(c, pet) && still && c.Runner.BodyBusy(c.World) is null)
                {
                    Status = "отзываю пета";
                    if (c.Send(new RecallPetAction()) == SubmitStatus.Sent)
                        c.Log.Info($"Боя нет {CalmBeforeRecall.TotalSeconds:0} с — отзываю пета");
                    return false;
                }
            }
        }
        else if (settings.OnlyForFight)
            c.Say("pet-no-recall", "«Пет только на время боя»: на этом сервере отзыв пета не найден — пет остаётся призванным", LogLevel.Warning, 3600);

        var where = PetPicker.Where(c.World.Host, c.Water);
        var inCage = PetPicker.Pick(pet, settings, where, out var problem);
        // Призван другой (позвали руками), но он здесь живёт — он и есть наш пет; летающий на земле — только если и выбранный не наземный.
        // Позван заранее у агрессивных мобов (летающий — в полёте) — не меняем, пока здесь может быть: смена у мобов — без пета.
        // «Только на время боя» и боя нет — не меняем совсем: скоро отзовём (04.12: взлёт после ресурса — смена на пчелу и через 3 с отзыв)
        if (pet.ActiveCage is int active && pet.InCage(active) is { } summoned
            && (summoned.Lives(where) || inCage is not null && !inCage.Lives(where) && summoned.CanSummon(where)
                || c.PetAhead && summoned.CanSummon(where) || calm))
            inCage = summoned;
        // У воды (на суше, но вода ближе 5 м) наземный появится в воде — сначала отойти от неё
        if (inCage is null && !pet.IsSummoned && c.Water.Shore && PetPicker.Pick(pet, settings, Habitat.Ground, out _) is not null)
        {
            if (AwayFromWater(c))
                return true;
            c.Say("pet-shore", $"У воды (ближе {WaterHere.ShoreRadius:0} м) наземного пета не призвать, а места дальше от воды в {AwaySearch:0} м нет — пета пропускаю",
                seconds: 300);
            return false;
        }
        _dryAt = null;

        if (inCage is null)
        {
            c.Say($"pet-none-{where}", $"{char.ToUpper(problem![0])}{problem.Substring(1)} — пета пропускаю", seconds: 300);
            return false;
        }

        if (c.Runner.IsPending(ActionSlot.Pet))
        {
            Status = "жду пета";
            return false;
        }

        if (!pet.IsSummoned)
        {
            if (inCage.IsAlive)
            {
                if (_toCenter && GoToCenter(c))
                {
                    Status = "иду в центр фарма — отсюда пет не призывается";
                    return true;
                }

                Status = "призываю пета";
                if (inCage.Name is { } name)
                    c.Say($"pet-summon-{inCage.Cage}", $"Зову {name} (клетка {inCage.Cage}, {PetPicker.Text(where)})", seconds: 60);
                return c.Submit(new SummonPetAction(inCage.Cage));
            }

            if (c.World.Skill(c.Skills.RevivePet) is not { IsReady: true })
            {
                c.Say("pet-revive-skill", "Пет мёртв, а скилл воскрешения не готов или не изучен", LogLevel.Warning, 60);
                return false;
            }

            Status = "воскрешаю пета";
            if (!c.Affords(c.Skills.RevivePet) || c.Send(new RevivePetAction(inCage.Cage, c.Skills.RevivePet)) != SubmitStatus.Sent)
                return false;
            c.Log.Info("Пет мёртв — воскрешаю");
            return true;
        }

        if (pet.ActiveCage != inCage.Cage)
        {
            // Призван не тот (здесь ему не место: наземный в воздухе) — меняем между мобами, пока не взяли новую цель; в бою не трогаем
            if (inCage.IsAlive && c.Runner.Capabilities.Has(Capability.RecallPet) && !c.Fight.Busy
                && TargetSelector.Aggressor(c.World) is null && FreeForRecall(c))
            {
                Status = "меняю пета";
                if (c.Send(new RecallPetAction()) == SubmitStatus.Sent)
                    c.Log.Info($"Призван пет из клетки {pet.ActiveCage}, а здесь нужен из клетки {inCage.Cage} — отзываю, позову нужного");
                return true;
            }
            c.Say("pet-other-cage", $"Призван пет из клетки {pet.ActiveCage}, а нужен из клетки {inCage.Cage} — сменю после боя", seconds: 300);
            return false;
        }

        if (inCage.HpPercent < settings.HealPercent && c.World.Skill(c.Skills.HealPet) is { IsReady: false, CooldownLeftMs: <= HealWaitMs })
        {
            Status = "жду перезарядку лечения пета";
            return true;
        }

        if (inCage.HpPercent < settings.HealPercent && c.World.Skill(c.Skills.HealPet) is { IsReady: true } && c.Affords(c.Skills.HealPet))
        {
            // Сначала подходим нашим путём на дальность лечения (дальность скилла, как в подсказке, с запасом 1 м), потом лечим
            var range = c.World.Skill(c.Skills.HealPet)?.Range is { } r ? r - 1 : 0;
            if (c.World.Npcs.FirstOrDefault(n => n.Wid == pet.ActiveWid) is { } petNpc && _walk.Step(c, petNpc.Position, "пета", range))
            {
                Status = "иду к пету";
                return true;
            }

            // Срочное: бег/атаку исполнитель забудет, чужой каст или копание прервёт. Занято (свой каст, прерывать нечем) —
            // вылечим, как освободится; пока не мешаем остальным
            var heal = c.Send(new SkillAction(c.Skills.HealPet, pet.ActiveWid, approach: true, "лечение пета", HealTimeout)
                { Priority = ActionPriority.Urgent });
            if (heal == SubmitStatus.Sent)
                c.Log.Info($"HP пета {inCage.HpPercent} % < {settings.HealPercent} % — лечу");
            if (heal is SubmitStatus.Sent or SubmitStatus.AlreadyPending)
            {
                Status = "лечу пета";
                return true;
            }
        }

        if (!settings.Feed)
            return false;

        var food = _feeding.Choose(c.World, settings.Food, out var why);
        if (food is null)
        {
            if (why.StartsWith("нет"))
                c.Say("pet-food", $"Пет голоден, но {why}", LogLevel.Warning, 60);
            return false;
        }

        var feed = new UseItemAction(food, ItemUse.PetFood);
        if (c.Runner.IsPending(feed.Key))
            return false;

        // Выбранного корма нет или пет его не ест — кормим другим
        if (why.Length > 0)
            c.Say("pet-food-other", $"{char.ToUpper(why[0])}{why.Substring(1)} — кормлю {(food.Name is { } name ? $"«{name}»" : "другим")}", seconds: 300);
        Status = "кормлю пета";
        return c.Submit(feed);
    }

    /// <summary>
    /// Перед взлётом: пет «только на время боя» призван, а боя нет (и он не нужен заранее) — сначала отозвать, потом взлетать.
    /// Отзыв — каст: через 3 с после взлёта он отменил бы уже идущий полёт (05.12: перс висел 1,5–2 с). true — отзываем,
    /// взлёт подождёт (ход занят).
    /// </summary>
    public static bool RecallBeforeTakeOff(BrainContext c)
    {
        var settings = c.Settings.Pet;
        if (!settings.Enabled || !settings.OnlyForFight || c.World.Pet is not { IsSummoned: true } || !c.Runner.Capabilities.Has(Capability.RecallPet)
            || TargetSelector.Aggressor(c.World) is not null || c.Fight.Busy || c.PetAhead)
            return false;
        var sent = c.Send(new RecallPetAction());
        if (sent == SubmitStatus.Sent)
            c.Log.Info("Боя нет — перед взлётом отзываю пета");
        return sent != SubmitStatus.Failed;
    }

    // Копание и каст не прерываем (отзыв важнее копания и сбил бы его); фоновый перелёт (обход, возврат в центр) — можно:
    // отзыв его заменит, а бег/полёт потом отправится снова
    private static bool FreeForRecall(BrainContext c)
        => c.Runner.BodyAction is MoveAction { Priority: ActionPriority.Background }
            ? !c.World.Host.IsCasting && c.World.Host.Gather is not { Active: true }
            : c.Runner.BodyBusy(c.World) is null;

    // Призванного пета нужно вылечить, и лечение есть (готово или скоро): отзываем потом
    private static bool NeedsHeal(BrainContext c, World.PetState pet)
        => pet.ActiveCage is int cage && pet.InCage(cage) is { } active && active.HpPercent < c.Settings.Pet.HealPercent
           && c.World.Skill(c.Skills.HealPet) is { CooldownLeftMs: <= HealWaitMs };

    // Ход к центру фарма: true — идём (ход занят); false — дошли, не можем или не идём — зовём пета здесь.
    // Нашим путём (SmartWalk: рельеф, камни, в воздухе — полёт), где его нет (вода, нет рельефа) — как раньше одной командой
    // Отойти от воды, чтобы позвать наземного: к ближайшему месту, где воды нет в ShoreRadius м (ищем до AwaySearch). true — идём
    private const float AwaySearch = 20f;
    private Position? _dryAt;

    private bool AwayFromWater(BrainContext c)
    {
        var w = c.World;
        if (!c.Runner.Capabilities.Has(Capability.Move) || c.Runner.BodyBusy(w) is not null && !_center.Active)
            return false;
        if (_dryAt is null)
        {
            _dryAt = DryLand.Nearest(c, w.Host.Position, AwaySearch);
            if (_dryAt is { } dry)
                c.Log.Info($"У воды (ближе {WaterHere.ShoreRadius:0} м) наземного пета не призвать — отхожу от неё на {w.Host.Position.HorizontalDistanceTo(dry):0} м");
        }
        if (_dryAt is not { } at)
            return false;
        Status = "отхожу от воды, чтобы позвать пета";
        return Walk(c, at, "места подальше от воды");
    }

    // Дойти до точки: нашим путём, иначе — игрой. true — идём
    private bool Walk(BrainContext c, Position goal, string what)
    {
        var w = c.World;
        switch (_center.Step(c, goal, what, AtCenter))
        {
            case WalkStep.Walking:
                return true;
            case WalkStep.Arrived or WalkStep.Failed:
                return false;
        }
        if (w.Host.Position.HorizontalDistanceTo(goal) <= AtCenter)
            return false;
        if (c.Mine.Any(a => a is MoveAction))
            return true;
        var move = w.Host.Flying == true ? new MoveAction(goal, AtCenter, fly: true)
            : c.Swimming ? new MoveAction(goal, AtCenter, swim: true)
            : new MoveAction(goal, AtCenter, MoveWay.GameRoute);
        return c.Send(move) is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
    }

    private bool GoToCenter(BrainContext c)
    {
        var w = c.World;
        // Центра нет (сбор ресурсов): отойти на новое место — с того же звать бесполезно (у воды, вплотную к камню)
        if (retreat is null && stepAside && _toCenter)
            return StepAside(c);
        if (retreat?.Invoke(c) is not { } center || !c.Runner.Capabilities.Has(Capability.Move)
            || w.Host.Position.HorizontalDistanceTo(center) <= AtCenter || c.Runner.BodyBusy(w) is not null && !_center.Active)
        {
            _center.Reset();
            _toCenter = false;
            return false;
        }

        // В воздухе — к центру на своей высоте, как раньше: пет зовётся там, где перс
        var goal = w.Host.Flying == true ? center with { Height = w.Host.Position.Height } : center;
        if (!_center.Active && c.Planner is not null && w.Host.InWater != true)
            c.Log.Info($"Пет отсюда не призывается — иду в центр фарма, {w.Host.Position.HorizontalDistanceTo(center):0} м");
        switch (_center.Step(c, goal, "центра фарма", AtCenter))
        {
            case WalkStep.Walking:
                return true;
            case WalkStep.Arrived or WalkStep.Failed:
                _toCenter = false;
                return false;
        }

        if (c.Mine.Any(a => a is MoveAction))
            return true;
        var move = w.Host.Flying == true ? new MoveAction(goal, AtCenter, fly: true)
            : c.Swimming ? new MoveAction(center, AtCenter, swim: true)
            : new MoveAction(center, AtCenter, MoveWay.GameRoute);
        var sent = c.Send(move);
        if (sent == SubmitStatus.Sent)
            c.Log.Info($"Пет отсюда не призывается — иду в центр фарма, {w.Host.Position.HorizontalDistanceTo(center):0} м");
        if (sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending)
            return true;
        _toCenter = false;
        return false;
    }

    // Пет не призвался, центра нет — к ближайшему месту в 5–20 м подальше от воды, оттуда звать снова
    private Position? _aside;

    private bool StepAside(BrainContext c)
    {
        var w = c.World;
        if (!c.Runner.Capabilities.Has(Capability.Move) || c.Runner.BodyBusy(w) is not null && !_center.Active)
        {
            (_toCenter, _aside) = (false, null);
            return false;
        }
        if (_aside is null)
        {
            _aside = DryLand.Nearest(c, w.Host.Position, AwaySearch) ?? DryLand.Nearest(c, w.Host.Position, AwaySearch, clear: 0);
            if (_aside is not { } to)
            {
                _toCenter = false;
                return false;
            }
            c.Log.Info($"Пет отсюда не призывается — отхожу на {w.Host.Position.HorizontalDistanceTo(to):0} м и зову там");
        }
        if (Walk(c, _aside.Value, "места, откуда позвать пета"))
            return true;
        (_toCenter, _aside) = (false, null);
        return false;
    }

    // Наш путь к центру фарма — свои действия ходьбы
    private readonly SmartWalk _center = new();

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        // Не призвался — в центр фарма; дошли или не дошли до центра — зовём снова оттуда, где стоим
        if (outcome.Action is SummonPetAction && outcome.Status is ActionStatus.Rejected or ActionStatus.Timeout)
            _toCenter = true;
        // Своим путём шаги — отрезки: дошли ли до центра, решает SmartWalk
        if (outcome.Action is MoveAction && !_center.Active && retreat is not null)
            _toCenter = false;
        if (outcome.Action is UseItemAction { Use: ItemUse.PetFood } feed && outcome.Status != ActionStatus.Failed)
            c.Log.Info(_feeding.Report(feed.Item.Tid, outcome.Status == ActionStatus.Confirmed, c.Now));
    }

    private readonly ApproachWalk _walk = new();

    public void Reset()
    {
        _walk.Reset();
        _center.Reset();
        Status = null;
        _calmSince = null;
        _lastPlace = null;
        _toCenter = false;
        _dryAt = null;
        _aside = null;
    }
}
