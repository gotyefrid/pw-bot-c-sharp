using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Бой: поиск цели → бой → (лут — <see cref="LootBehavior"/>) → поиск. Как старый Bot.cs, но по снимкам, без Sleep. Что сейчас —
/// в общем <see cref="FightState"/>: его читают пет, копание и возврат.
/// <list type="bullet">
/// <item>Поиск: самый опасный моб (<see cref="Threat"/>: бьёт меня → бьёт меня или пета; белый список не важен) →
/// текущая цель, если подходит → ближайший разрешённый.</item>
/// <item>Бой: другой моб опаснее текущего — переходим на него. Приказ пету; «подойти ближе» — сначала подходим, потом бьём;
/// скилл «как кнопкой», связка или обычная атака (раз в секунду). Через N с (120) моба бросаем, а если его HP не падает 30 с — раньше. Убит — лут (ход переходит к <see cref="LootBehavior"/>
/// на том же снимке).</item>
/// <item>Лут: бой важнее — напали во время лута, лут бросаем и бьём напавшего.</item>
/// <item>Каждый снимок, даже когда ход занял кто-то до боя, — лог нападений (<see cref="AttackWatch"/>): кто напал, что решил
/// бой и почему.</item>
/// </list>
/// </summary>
/// <param name="defendOnly">Только защита (обход ресурсов): сами мобов не ищем, бьём того, кто напал на перса или пета, —
/// всегда, что бы ни стояло в «сначала тех, кто бьёт меня» (это настройка фарма). Никто не нападает — бьём моба, которого просит
/// другое поведение (<see cref="FightState.Orders"/>: моб задания), тем же, что настроено для боя.</param>
/// <param name="leaveDangerous">Опасных мобов обхода (<see cref="DangerZones.Flee"/>; с «Не драться» — всех) не бить никогда, даже
/// напавших: от них уходит <see cref="EscapeBehavior"/>. Цель у моба после отагра может застрять на нас — без этого бой принимал его за напавшего.</param>
/// <param name="area">Где искать и бить мобов (кроме напавших): обычно радиус фарма от центра; null — везде.</param>
public sealed class CombatBehavior(bool defendOnly = false, bool leaveDangerous = false, Func<BrainContext, Position, bool>? area = null)
    : IBehavior, IWatchingBehavior
{
    private bool InArea(BrainContext c, Position point) => area is null || area(c, point);

    // Обычная атака: перс бьёт сам, пока не собьют; повтор раз в секунду — сбили (подход, каст) — снова бьёт почти сразу
    private static readonly TimeSpan SwordPeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PetOrderPeriod = TimeSpan.FromSeconds(5);
    // Пауза между выбором цели и приказом пету: приказ сразу после выбора игра может не успеть связать с новой целью
    private static readonly TimeSpan PetOrderDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TargetLostGrace = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan GiveUpFor = TimeSpan.FromSeconds(60);
    // HP цели не падает столько — бьём впустую (не достаём: моб в воде или в текстурах), бросаем раньше общего лимита
    private static readonly TimeSpan NoDamageLimit = TimeSpan.FromSeconds(30);
    // Подход: моб ушёл от точки, к которой бежим, дальше этого — бежим к его новому месту (не чаще RetargetPeriod)
    private const float RetargetDistance = 3f;
    // Подход: «дошли» — ближе этого к точке; точку берём ещё на 0.5 м ближе к мобу, чтобы и в худшем случае оказаться
    // ближе нужного (раньше вставали на 0.5 м дальше и делали второй короткий подход)
    private const float ApproachTolerance = 1.5f;
    private const float ApproachMargin = ApproachTolerance + 0.5f;
    private static readonly TimeSpan RetargetPeriod = TimeSpan.FromSeconds(1);

    private readonly Dictionary<uint, DateTime> _gaveUp = [];
    private readonly AttackWatch _attacks = new();
    private readonly PetTags _petTags = new();
    // Когда бой последний раз получал ход: не получил — ход занял кто-то до него
    private DateTime _tickedAt;

    private DateTime _fightStarted;
    // Самое низкое HP цели за бой и когда оно было; 0 — HP не читается (на сервере не найдено) — проверки нет
    private int _lowestHp;
    private DateTime _lowestHpAt;
    private DateTime? _targetLostAt;
    private DateTime _lastSword = DateTime.MinValue;
    private DateTime _lastPetOrder = DateTime.MinValue;
    private DateTime _lastApproach;
    // Заявка, по которой начат бой (<see cref="FightState.Orders"/>); null — моб напал сам
    private FightOrder? _order;
    private readonly SkillComboPicker _combo = new();

    public string Name => "бой";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        _tickedAt = c.Now;
        _walkToSelect = false;
        // Удары пета этого снимка — до выбора цели (Observe приходит после хода)
        _petTags.Observe(c.World);
        var fight = c.Fight;
        if (!defendOnly && !c.Settings.Target.KillMobs)
        {
            // Выключили посреди боя или лута — бросаем: иначе бой так и висит «дерусь», а копание ждёт его конца
            if (fight.Busy)
            {
                c.Log.Info($"«Бить мобов» выключено — бросаю {(fight.Phase == FightPhase.Fighting ? "бой: " + fight.MobName : "лут")}");
                fight.Abort();
            }
            Status = "бой выключен";
            return false;
        }

        var busy = fight.Phase switch
        {
            FightPhase.Fighting => Fight(c),
            FightPhase.Looting => AttackedWhileLooting(c),
            _ => Search(c),
        };
        // Боя нет (убит, бросили) — подход к мобу не нужен: тело — луту и остальным уже на этом ходу (кроме подхода, чтобы взять в цель)
        if (fight.Phase != FightPhase.Fighting && !_walkToSelect)
            _walk.Stop(c);
        return busy;
    }

    // ── Поиск ────────────────────────────────────────────────────────────────

    private bool Search(BrainContext c)
    {
        var w = c.World;
        var target = c.Settings.Target;
        foreach (var expired in _gaveUp.Where(g => g.Value <= c.Now).Select(g => g.Key).ToList())
            _gaveUp.Remove(expired);

        // Порядок: самый опасный (бьёт меня → бьёт меня или пета) → текущая цель → ближайший разрешённый
        var aggressor = MostDangerous(c, out _);
        if (defendOnly)
        {
            var (order, asked) = aggressor is null ? Asked(c) : (null, null);
            var enemy = aggressor ?? asked;
            if (enemy is null)
                return false;
            if (w.Host.TargetWid == enemy.Wid)
            {
                StartFight(c, enemy, aggressor is not null ? "напал" : $"просят: {order!.Owner.Name}", order);
                return Fight(c);
            }

            return Select(c, enemy);
        }

        var current = w.Target is { } t && TargetSelector.IsAllowed(t, target) && !_gaveUp.ContainsKey(t.Wid) && InArea(c, t.Position) ? t : null;
        var mob = aggressor ?? current ?? TargetSelector.Nearest(w, target, _gaveUp.Keys, m => InArea(c, m.Position));
        if (mob is null)
        {
            Status = MobNameFilter.ListIsEmpty(target) ? "ищу цель: список мобов пуст — бью только напавших"
                : target.FarmRadius > 0 ? $"ищу цель: в радиусе {target.FarmRadius} м подходящих мобов нет"
                : "ищу цель: подходящих мобов нет";
            return false;
        }

        if (w.Host.TargetWid == mob.Wid)
        {
            StartFight(c, mob, aggressor is not null ? "бьёт нас" : "", null);
            return Fight(c);
        }

        return Select(c, mob);
    }

    // Подходим к мобу, чтобы взять его в цель (на этом ходу поход не бросать)
    private bool _walkToSelect;

    // Ближе «брать в цель не дальше» на столько: моб шагнёт — всё ещё берётся
    private const float SelectMargin = 5f;

    // Дальнего моба клиент видит, но в цель не берёт — сначала подходим на «брать в цель не дальше»
    private bool Select(BrainContext c, NpcInfo mob)
    {
        var distance = c.Settings.Target.SelectDistance;
        if (mob.Offset.Direct > distance)
        {
            _walkToSelect = true;
            if (_walk.Approach(c, mob.Position, mob.Name, distance - SelectMargin, air: false) != DriveStatus.Arrived)
            {
                Status = $"подхожу к {mob.Name}, чтобы взять в цель: {mob.Offset}";
                return true;
            }
        }

        Status = $"выбираю цель {mob.Name}";
        return c.Submit(new SelectTargetAction(mob));
    }

    // Верхняя заявка, которую сейчас можно исполнить: моб виден, жив, не брошен боем, не из тех, с кем не дерёмся, и в пределе погони
    // заявки. Не исполнить — пропускаем, берём следующую (сама заявка остаётся: снимает её только хозяин; вернулся в круг — снова годна)
    private (FightOrder? Order, NpcInfo? Mob) Asked(BrainContext c)
    {
        var current = c.Fight.Phase == FightPhase.Fighting ? c.Fight.Mob : 0;
        foreach (var order in c.Fight.Orders.ByImportance(current))
            if (c.World.Mobs.FirstOrDefault(m => m.Wid == order.Wid && !m.IsDead && !_gaveUp.ContainsKey(m.Wid) && !Leaves(c, m)
                                                 && order.Covers(m.Position, chasing: m.Wid == current)) is { } mob)
                return (order, mob);
        return (null, null);
    }

    private void StartFight(BrainContext c, NpcInfo mob, string why, FightOrder? order)
    {
        c.Fight.Start(mob);
        _order = order;
        _fightStarted = c.Now;
        _lowestHp = 0;
        _targetLostAt = null;
        _lastSword = DateTime.MinValue;
        _lastPetOrder = DateTime.MinValue;
        _combo.NewFight();
        c.Log.Info($"Бой: {mob.Name} 0x{mob.Wid:X8}{(mob.EffectName is { } effect ? $" «{effect}»" : "")}, {mob.Offset}{(why.Length > 0 ? " — " + why : "")}");
    }

    // ── Бой ──────────────────────────────────────────────────────────────────

    private bool Fight(BrainContext c)
    {
        var w = c.World;
        var fight = c.Fight;
        var name = fight.MobName;
        var mob = w.Npcs.FirstOrDefault(n => n.Wid == fight.Mob);
        var elapsed = c.Now - _fightStarted;

        if (mob is { IsDead: true })
        {
            c.Log.Info($"{name} убит за {elapsed.TotalSeconds:0} с");
            fight.Killed(mob.Position, c.Now);
            return AttackedWhileLooting(c);
        }

        if (mob is null)
        {
            c.Log.Info($"{name} пропал из виду");
            return BackToSearch(c);
        }

        // Включили «Не драться» посреди боя — бросаем: от него уйдёт уход
        if (Leaves(c, mob))
        {
            c.Log.Info($"{name}: не дерусь — бросаю бой");
            fight.Abort();
            return false;
        }

        // Моба больше не просят убить (задания бросили его: не убить за свой срок; снята заявка; появилась важнее), а он нас не бьёт —
        // бросаем и снимаем цель; на следующем ходу берём верхнюю заявку
        if (_order is not null && ThreatOf(c, mob) == Threat.None && Asked(c).Mob?.Wid != mob.Wid)
        {
            // Заявка стоит, но моб ушёл за предел погони (его увели, он бежит домой) — не гонимся; вернётся в круг — заявка снова годна
            if (c.Fight.Orders.Of(_order.Owner) is { Anchor: { } anchor } live && live.Wid == mob.Wid && !live.Covers(mob.Position, chasing: true))
                c.Log.Info($"{name}: ушёл за предел ({anchor.DistanceTo(mob.Position):0} м от места, можно {live.Radius:0}) — не гонюсь");
            else
                c.Log.Info($"{name}: больше не нужен — бросаю бой");
            fight.Abort();
            return c.Submit(new UnselectAction());
        }

        // Цель у перса сбрасывается чуть раньше, чем у моба ставится флаг смерти — даём ему время
        if (w.Host.TargetWid != mob.Wid)
        {
            _targetLostAt ??= c.Now;
            if (c.Now - _targetLostAt.Value < TargetLostGrace)
            {
                Status = $"бой: {name} — цель снята, жду";
                return true;
            }

            c.Log.Info($"Цель {name} снята, моб жив — ищу заново");
            return BackToSearch(c);
        }

        _targetLostAt = null;
        if (elapsed.TotalSeconds > c.Settings.Target.MobTimeoutSeconds)
            return GiveUp(c, mob, $"не убит за {c.Settings.Target.MobTimeoutSeconds} с");

        // Время — от последнего падения HP (отхил моба не в счёт), а с начала боя — от первого HP: туда входит и подход
        if (mob.Hp > 0 && (_lowestHp == 0 || mob.Hp < _lowestHp))
        {
            _lowestHp = mob.Hp;
            _lowestHpAt = c.Now;
        }
        if (_lowestHp > 0 && c.Now - _lowestHpAt > NoDamageLimit)
            return GiveUp(c, mob, $"HP не падает {NoDamageLimit.TotalSeconds:0} с");

        // Другой моб опаснее текущего — бой (и пет) переходят на него. Бьёт меня, а текущий — пета: пет прочнее, пусть держит обоих.
        // Бьёт пета, а пет его не трогал — пет бьёт его хоть раз (иначе лечение пета переведёт его на перса). С петом из тех, кого
        // пет держит, — на самого слабого
        var current = ThreatOf(c, mob);
        if (MostDangerous(c, out var threat) is { } danger && danger.Wid != mob.Wid
            && TargetSelector.Switch(danger, threat, mob, current, PetInFight(c), First(c)))
        {
            c.Log.Info(threat switch
            {
                Threat.HitsMe => $"{danger.Name} бьёт меня — перевожу бой и пета на него, {name} подождёт",
                Threat.PetUntouched => $"{danger.Name} бьёт пета, а пет его ещё не бил — пусть ударит, {name} подождёт",
                _ when threat == current && danger.Effect != mob.Effect && TargetSelector.HasFirstEffect(danger)
                    => $"{danger.Name} «{danger.EffectName}» — сначала его, {name} подождёт",
                _ when threat == current => $"{danger.Name} слабее (HP {danger.HpPercent} % < {mob.HpPercent} %) — добиваю его",
                _ => $"{danger.Name} бьёт нас — переключаюсь",
            });
            fight.Abort();
            return c.Submit(new SelectTargetAction(danger));
        }

        Status = $"бой: {name}, {mob.Offset}, {elapsed.TotalSeconds:0} с";
        return Attack(c, mob);
    }

    // Лут идёт (его ведёт LootBehavior, он стоит следом), но бой важнее: напали — лут бросаем и сразу ищем цель.
    // Лут выключен — его и не будет, ждать нечего
    private bool AttackedWhileLooting(BrainContext c)
    {
        if (c.Settings.Loot.Enabled && HitsUsFirst(c) && MostDangerous(c, out _) is { } aggressor)
        {
            c.Log.Info($"{aggressor.Name} напал во время лута — сначала бой");
            return BackToSearch(c);
        }

        return false;
    }

    // Правила выбора цели: «сначала тех, кто бьёт» (из настроек; при «только защите» — всегда: кроме напавших, бить некого)
    // и «снимать с меня петом» (только с призванным петом)
    private bool HitsUsFirst(BrainContext c) => defendOnly || c.Settings.Target.PreferAggressive;

    private static bool PetTakesAggro(BrainContext c)
        => c.Settings.Target.PetTakesAggro && c.Settings.Pet.Enabled && c.World.Pet is { IsSummoned: true };

    private NpcInfo? MostDangerous(BrainContext c, out Threat threat)
    {
        threat = Threat.None;
        NpcInfo? best = null;
        foreach (var mob in c.World.Mobs)
        {
            var t = ThreatOf(c, mob);
            if (t != Threat.None && (best is null || TargetSelector.Before(mob, t, best, threat, PetInFight(c), First(c))))
                (best, threat) = (mob, t);
        }

        return best;
    }

    private Threat ThreatOf(BrainContext c, NpcInfo mob)
        => Leaves(c, mob) || c.Fight.Shaken.Contains(mob.Wid) ? Threat.None
            : TargetSelector.ThreatOf(mob, c.World, HitsUsFirst(c), PetTakesAggro(c), PetInFight(c) ? _petTags.Hit : null);

    // Эффект моба из «бить первыми» (настройки цели)
    private static Func<NpcInfo, bool> First(BrainContext c) => m => TargetSelector.HasFirstEffect(m);

    // Пет призван и бьёт по приказам боя: правила пета — сначала петом ударить всех, кто бьёт пета, потом добивать слабого
    private static bool PetInFight(BrainContext c) => c.Settings.Pet.Enabled && c.World.Pet is { IsSummoned: true };

    private bool Leaves(BrainContext c, NpcInfo mob) => leaveDangerous && DangerZones.Flee(mob, c.Settings.Route);

    private readonly DriveWalk _walk = new();

    // Запас к выученной дальности скилла: моб чуть сдвинется — всё ещё в радиусе
    private const float RangeMargin = 1f;

    // Связке сейчас нечего жать (перезарядка, «не чаще», условие) — радиус самого короткого скилла связки: какой бы ни нажали, достанет
    private static float? ComboRange(WorldState w, IReadOnlyList<ComboRow> rows)
    {
        var ranges = rows.Where(r => r.Enabled).Select(r => w.Skill(r.SkillId)?.Range).OfType<float>().ToList();
        return ranges.Count == 0 ? null : ranges.Min();
    }

    // Пет берёт моба первым (просит сбор: сторож у ресурса, FightOrder.PetFirst): пока моб не взял в цель нас или пета, перс не подходит
    // и не бьёт — остаётся вне агра. Пет не дошёл и не взял агр за этот срок (бежать до 70 м, ~5 м/с) — обычный бой
    private static readonly TimeSpan PetLeadLimit = TimeSpan.FromSeconds(20);

    private bool PetLeads(BrainContext c, NpcInfo mob)
        => _order is { } started && c.Fight.Orders.Of(started.Owner) is { PetFirst: true } order && order.Wid == mob.Wid && PetInFight(c) && c.World.Pet?.Summoned is { IsAlive: true }
           && !c.World.AttacksUs(mob) && c.Now - _fightStarted < PetLeadLimit;

    private bool Attack(BrainContext c, NpcInfo mob)
    {
        var w = c.World;
        var combat = c.Settings.Combat;
        var petLeads = PetLeads(c, mob);

        // Приказ пету — через секунду после выбора цели (пет идёт первым — сразу), пока он не бьёт эту цель, не чаще раза в 5 с
        if (c.Settings.Pet.Enabled && w.Pet is { IsSummoned: true } && (petLeads || c.Now - _fightStarted >= PetOrderDelay)
            && c.Now - _lastPetOrder >= PetOrderPeriod && !w.PetFights(mob.Wid))
        {
            _lastPetOrder = c.Now;
            // Прошлый приказ ещё ждёт подтверждения, но на другого моба (бой переключился) — заменяем, не ждём 6 с
            // Срок подтверждения — по тому, сколько пету бежать до моба
            var petNpc = w.Npcs.FirstOrDefault(n => n.Wid == w.Pet?.ActiveWid);
            var order = new PetAttackAction(mob.Wid, petNpc?.Position.DistanceTo(mob.Position));
            var stale = c.Mine.OfType<PetAttackAction>().Any(p => p.TargetWid != mob.Wid);
            if (stale ? c.Replace(order) is SubmitStatus.Sent : c.Submit(order))
                return true;
        }

        if (petLeads)
        {
            Status = $"бой: {mob.Name} — первым идёт пет, жду";
            return true;
        }

        // Сначала подходим водителем на дальность (скилл — его дальность с запасом 1 м, но не дальше «подходить на»; только
        // удар — дальность оружия, SwordReach), потом бьём; моб отходит — тот же поход за ним. Скилл бьёт сквозь препятствия: в дальности — с места
        var combo = combat.UseSkill && combat.UseCombo ? _combo.Pick(combat.Combo, w, mob, c.Now - _fightStarted, c.Now) : null;
        // Строки, на которые не хватило ярости или маны, — в лог (не чаще раза в 30 с на скилл)
        foreach (var lacking in combo?.Lacking ?? [])
            c.Affords(lacking);
        // Один скилл атаки: готов и на него хватает ярости и маны. Не хватает — бьём мечом
        var attackSkill = combo is null && combat.UseSkill && w.Skill(combat.AttackSkillId) is { IsReady: true } && c.Affords(combat.AttackSkillId);
        var range = combo is not null ? combo.Row is { } row ? w.Skill(row.SkillId)?.Range : ComboRange(w, combat.Combo)
            : combat.UseSkill ? w.Skill(combat.AttackSkillId)?.Range : null;
        // Обычная атака: скилл атаки, строка в связке (как старый переключатель: и у скилла с неизвестной дальностью подходим на
        // удар) или сам старый переключатель — скиллу жать нечего, бьём ударом
        var sword = combat.UseSword || combo is null && combat.UseSkill && combat.AttackSkillId == CombatSettings.NormalAttack
            || combo is not null && combat.Combo.Any(r => r.Enabled && r.SkillId == CombatSettings.NormalAttack);
        // Скиллу жать сейчас нечего (перезарядка, в связке ничего не подходит) — бьём ударом: подходим на дальность оружия
        var skillNow = combo is not null ? combo.Row is not null || combo.Waiting is not null : attackSkill;
        var reach = range is { } r && (skillNow || !sword) ? r - RangeMargin : sword ? SwordReach(w) : 0;
        if (reach > 0 && combat.ComeCloser)
            reach = Math.Min(reach, combat.ComeCloserDistance);
        if (_walk.Approach(c, mob.Position, mob.Name, reach, air: false) != DriveStatus.Arrived)
        {
            Status = $"бой: {mob.Name} — подхожу, {mob.Offset}";
            return true;
        }

        // Строго по очереди: сначала подходим, потом бьём. Бег, скилл и удар занимают тело — пока одно ждёт или персонаж кастует,
        // другое исполнитель не отправит («занято»), так что здесь только порядок
        if (combat.ComeCloser && c.Runner.Capabilities.Has(Capability.Move) && ComeCloser(c, mob))
            return true;

        if (combo is not null)
        {
            if (Combo(c, combo, mob))
                return true;
        }
        else if (attackSkill
                 && c.Submit(new SkillAction(combat.AttackSkillId, 0, approach: true, $"атака скиллом {combat.AttackSkillId}")))
        {
            return true;
        }

        if (sword && Sword(c))
            return true;

        if (!combat.UseSkill && !combat.UseSword && !(c.Settings.Pet.Enabled && w.Pet is { IsSummoned: true }))
            c.Say("nothing-to-attack", "Нечем бить: включите атакующий скилл (или пета)", LogLevel.Warning, 60);

        return true;
    }

    // Обычная атака: перс бьёт сам, пока не собьют, — повтор не чаще SwordPeriod. Таймер сдвигаем, только когда удар действительно
    // ушёл (а не «занято» или «прошлый ещё ждёт подтверждения»); waitConfirm: false — строка связки без «Ждать подтверждения»
    private bool Sword(BrainContext c, bool waitConfirm = true)
    {
        if (c.Now - _lastSword < SwordPeriod || Send(c, new NormalAttackAction(), waitConfirm) != SubmitStatus.Sent)
            return false;
        _lastSword = c.Now;
        return true;
    }

    /// <summary>Нажать строку связки, которую выбрал <see cref="SkillComboPicker"/>. true — нажата сейчас или ждём строку «ждать».</summary>
    private bool Combo(BrainContext c, ComboChoice choice, NpcInfo mob)
    {
        if (c.Settings.Combat.Combo.Count == 0)
        {
            c.Say("no-combo", "Связка скиллов пуста — выберите связку или добавьте в неё скиллы", LogLevel.Warning, 60);
            return false;
        }

        if (choice.Waiting is { } waiting)
        {
            Status = $"бой: {mob.Name}, {waiting}";
            return true;
        }

        if (choice.Row is not { } row)
        {
            Status = $"бой: {mob.Name}, в связке ничего не подходит";
            if (choice.Skipped.Count > 0)
                c.Say("combo-none", "Связка: ничего не подходит — " + string.Join("; ", choice.Skipped), LogLevel.Debug, 10);
            return false;
        }

        // Строка «Обычная атака»: бьём, пока она выбрана (ниже не смотрим), повтор удара — как у старого переключателя
        if (row.SkillId == CombatSettings.NormalAttack)
        {
            if (Sword(c, row.WaitConfirm))
                _combo.Pressed(choice, c.Now);
            return true;
        }

        // Строку считаем нажатой, только когда скилл действительно ушёл (не «занято» и не «прошлый ещё ждёт подтверждения»)
        var sent = Send(c, new SkillAction(row.SkillId, 0, approach: true, $"связка: {row.Title}"), row.WaitConfirm);
        if (sent != SubmitStatus.Sent)
            return sent == SubmitStatus.AlreadyPending;

        _combo.Pressed(choice, c.Now);
        c.Log.Debug(choice.Skipped.Count == 0 ? $"Связка: строка {choice.Index + 1}, {row.Title}"
            : $"Связка: строка {choice.Index + 1}, {row.Title}; пропущены: {string.Join("; ", choice.Skipped)}");
        return true;
    }

    // Строка без «Ждать подтверждения» — ушло, и не ждём: следующая строка жмётся на следующем ходу
    private static SubmitStatus Send(BrainContext c, GameAction action, bool waitConfirm)
        => waitConfirm ? c.Send(action) : c.SendUnconfirmed(action);

    /// <summary>true — подходим (или ещё бежим), бить пока рано.</summary>
    /// <summary>
    /// Обычная атака: большее из дальности оружия (лук — 20 м, меч — 3 м) и дальности от сервера (с пассивкой лучника, бафами, вещами
    /// и телом перса) минус запас 1 м; ничего не знаем или вышло ближе удара — подходим на удар (<see cref="Reach.Melee"/>, замер в игре).
    /// </summary>
    internal static float SwordReach(WorldState w)
        => Math.Max(Reach.Melee, Math.Max(w.WeaponRange ?? 0, (w.AttackRange ?? 0) - RangeMargin));

    private bool ComeCloser(BrainContext c, NpcInfo mob)
    {
        var w = c.World;
        var distance = c.Settings.Combat.ComeCloserDistance;
        // Только свой подход: фоновый бег в центр фарма — не «уже бежим к мобу», его вытеснит подход или удар
        var running = c.Mine.OfType<MoveAction>().FirstOrDefault();
        // По прямой, с высотой: моб прямо под нами на 40 м — не «рядом» (иначе в воздухе ждали, пока скилл «как кнопкой» сам
        // спустит перса, 5–9 с; черепаху на дне ждали, пока сама подплывёт); моб в 7 м по карте, но на 6 м выше — тоже не в 8 м.
        // На земле высоту пешком не набрать: моб выше дистанции (на скале, летает) — подходим под него и бьём оттуда, а не бегаем на месте
        // В воде без хода в точку с высотой (сервер не умеет) — как раньше, по карте: глубину обычный ход не меняет
        var near = w.Host.Flying == true || c.Swimming ? mob.Offset.Direct <= distance
            : w.Host.InWater == true ? mob.Offset.Horizontal <= distance
            : mob.Offset.WithinOnFoot(distance, ApproachMargin);
        if (near)
        {
            // Моб уже рядом, а мы ещё бежим к точке — добегаем, не перебивая бег ударом
            if (running is null)
                return false;
            Status = $"бой: {c.Fight.MobName} — добегаю";
            return true;
        }

        // По прямой: сюда доходим уже в дальности скилла (подход водителем — выше), осталось подойти ближе
        var point = PointNear(w.Host.Position, mob.Position, Math.Max(0.5f, distance - ApproachMargin));
        Status = $"бой: {c.Fight.MobName} — подхожу, {mob.Offset}";
        if (running is null)
        {
            // Тело занято (скилл ещё ждёт, каст) — бежать позже; в лог только когда бег правда начался
            if (c.Send(Approach(c, point)) == SubmitStatus.Sent)
            {
                c.Log.Info($"Подхожу к {mob.Name}: {mob.Offset} > {distance:0} м");
                _lastApproach = c.Now;
            }

            return true;
        }

        // Моб убегает — не добегать до старой точки, а сразу к новой
        if (running.Point.DistanceTo(point) > RetargetDistance && c.Now - _lastApproach >= RetargetPeriod)
        {
            c.Log.Info($"{mob.Name} отошёл — бегу к новому месту, {mob.Offset}");
            _lastApproach = c.Now;
            c.Replace(Approach(c, point));
        }

        return true;
    }

    // В воздухе и в воде обычный ход ведёт только по горизонтали — летим или плывём в точку вместе с высотой моба
    private static MoveAction Approach(BrainContext c, Position point)
        => c.World.Host.Flying == true ? new MoveAction(point, ApproachTolerance, fly: true)
            : c.Swimming ? new MoveAction(point, ApproachTolerance, swim: true)
            : new MoveAction(point, ApproachTolerance);

    // Точка на линии «моб → перс» на расстоянии distance от моба
    private static Position PointNear(Position from, Position mob, float distance)
    {
        var total = from.DistanceTo(mob);
        if (total <= distance || total < 0.01f)
            return from;

        var k = distance / total;
        return new Position(mob.X + (from.X - mob.X) * k, mob.Height + (from.Height - mob.Height) * k, mob.Y + (from.Y - mob.Y) * k);
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome) => _walk.OnOutcome(c, outcome);

    public void Observe(BrainContext c, IBehavior? acted)
    {
        _petTags.Observe(c.World);
        _attacks.Observe(c, mob => Verdict(c, mob, acted));
    }

    /// <summary>
    /// Что бой делает с напавшим и почему — для лога нападений. Те же правила, что в <see cref="Search"/>, <see cref="Fight"/>
    /// и <see cref="AttackedWhileLooting"/>: поменялись там — поменять и здесь.
    /// </summary>
    private string Verdict(BrainContext c, NpcInfo mob, IBehavior? acted)
    {
        var fight = c.Fight;
        if (fight.Phase == FightPhase.Fighting && fight.Mob == mob.Wid)
            return "бой с ним";
        if (_tickedAt != c.Now)
            return $"ход занят: {acted?.Name}{(acted?.Status is { } status ? " — " + status : "")}";
        if (!defendOnly && !c.Settings.Target.KillMobs)
            return "«Бить мобов» выключено — не отвечаю";
        if (Leaves(c, mob))
            return c.Settings.Route.AvoidFights ? "«Не драться» — не отвечаю" : "опасный — не дерусь";

        if (c.Fight.Shaken.Contains(mob.Wid))
            return "отстал, цель застряла на нас — не отвечаю";
        var threat = ThreatOf(c, mob);
        if (threat == Threat.None)
            return "«сначала тех, кто бьёт» выключено — не отвлекаюсь";
        if (MostDangerous(c, out var top) is { } first && first.Wid != mob.Wid)
            return $"сначала {(fight.Phase == FightPhase.Fighting && fight.Mob == first.Wid ? "добиваю " : "")}{first.Name}: "
                   + (top != threat ? top == Threat.HitsMe ? "он бьёт меня" : top == Threat.PetUntouched ? "он бьёт пета, а пет его ещё не бил" : "он опаснее"
                       : TargetSelector.HasFirstEffect(first) && !TargetSelector.HasFirstEffect(mob) ? $"у него «{first.EffectName}»"
                       : PetInFight(c) && top == Threat.HitsUs && TargetSelector.IsWeak(first) ? "он слабее" : "он ближе");

        switch (fight.Phase)
        {
            case FightPhase.Fighting:
                return c.World.Npcs.FirstOrDefault(n => n.Wid == fight.Mob) is { } current
                       && !TargetSelector.Switch(mob, threat, current, ThreatOf(c, current), PetInFight(c), First(c))
                    ? $"{fight.MobName} не менее опасен — сначала добиваю его"
                    : "переключаюсь на него";
            case FightPhase.Looting:
                return c.Settings.Loot.Enabled && HitsUsFirst(c) ? "бросаю лут — сначала бой" : "сначала лут";
            default:
                return c.World.Host.TargetWid == mob.Wid ? "в цели — начинаю бой" : "беру в цель";
        }
    }

    private bool BackToSearch(BrainContext c)
    {
        c.Fight.Abort();
        return Search(c);
    }

    // Моба бросаем на время: снимаем цель и ищем другого
    private bool GiveUp(BrainContext c, NpcInfo mob, string why)
    {
        c.Log.Warning($"{c.Fight.MobName}: {why} — бросаю на {GiveUpFor.TotalSeconds:0} с");
        _gaveUp[mob.Wid] = c.Now + GiveUpFor;
        c.Submit(new UnselectAction());
        return BackToSearch(c);
    }

    public void Reset()
    {
        _walk.Reset();
        _gaveUp.Clear();
        _attacks.Reset();
        _petTags.Reset();
        Status = null;
    }
}
