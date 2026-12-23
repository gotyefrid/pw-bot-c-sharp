using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Перенос в дальнем пути (автопуть <see cref="WayTeleport"/>): скилл «Городской портал», предмет «Портал в город», руна переноса. Что готово сейчас (<see cref="Ways"/>), как применить
/// (<see cref="Step"/>: закрыть окно NPC, встать, начать, стоять до конца подготовки) и чем кончилось (<see cref="Watch"/>, каждый снимок).
/// Куда попали, судим только по месту перса. Не перенесло за <see cref="Wait"/> — неудача, что бы ей ни помешало (мог и потратиться);
/// вторая подряд или предмет ушёл впустую — способ отложен на <see cref="RefuseFor"/>; бросили сами — не неудача. Попали не туда — тоже отложен. К одной цели — один перенос, пока до неё не
/// дошли: по кругу не прыгаем.
/// </summary>
/// <param name="memory">Память о тратах: у подключения, переживает «Стоп» и «Старт».</param>
public sealed class PortalJump(JumpMemory memory)
{
    /// <summary>Скилл бесплатный, но раз в час: быстрее обычного пути хотя бы на столько, с.</summary>
    public const float SkillGain = 60f;

    /// <summary>То же у предмета «Портал в город»: тратится, но дешёвый.</summary>
    public const float ScrollGain = 60f;

    /// <summary>То же у руны переноса: дороже портала.</summary>
    public const float RuneGain = 120f;

    /// <summary>От ожидаемого места ближе этого — попали куда ждали, м.</summary>
    public const float AtPlace = 30f;

    /// <summary>Столько ждём переноса: подготовка 10 с, применение и загрузка места.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    /// <summary>Способ после <see cref="Tries"/> неудач подряд или прыжка не туда; к той же цели второй раз.</summary>
    public static readonly TimeSpan RefuseFor = TeleportRide.RefuseFor;
    public const int Tries = 2;

    // Откат предмета переноса после применения. shortcut: считаем сами от своего последнего применения — в памяти он не найден;
    // найдётся — читать оттуда. Рано — игра откажет, и это сочтётся неудачей
    private static readonly TimeSpan ItemCooldown = TimeSpan.FromSeconds(30);

    // Встать и закрыть окно — дольше не ждём
    private static readonly TimeSpan PrepareLimit = TimeSpan.FromSeconds(10);
    // Место после переноса бывает не сразу верным (загрузка): «не туда» — только если и через столько не там
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    // Начатое давнее этого (бота останавливали) забываем молча: что было с тех пор, не знаем
    private static readonly TimeSpan Old = TimeSpan.FromMinutes(1);
    // Поведение не ходило дольше этого (ход был у боя, лечения) — решаем заново
    private static readonly TimeSpan StepGap = TimeSpan.FromSeconds(2);

    /// <summary>Применили и ждём.</summary>
    /// <param name="Had">Сколько предметов этого способа было; у скилла — 0.</param>
    internal sealed record Sent(JumpChoice Choice, Position Goal, Position From, DateTime At, int Had)
    {
        /// <summary>Почему бросили (напали, цель сменилась); null — стоим и ждём.</summary>
        public string? Broken { get; init; }
        /// <summary>Бросили сами (цель сменилась, поход отменён), а не помешали: способ исправен, в неудачи не идёт.</summary>
        public bool Own { get; init; }
        /// <summary>Когда видели каст первый и последний раз; null — не видели.</summary>
        public (DateTime First, DateTime Last)? Cast { get; init; }
    }

    private JumpChoice? _choice;
    private Position _goal;
    private DateTime _since, _steppedAt;
    private PortalAction? _action;
    // Место на прошлом снимке и когда перса перебросило
    private Position? _last;
    private DateTime? _leapAt;
    private readonly JumpMemory _memory = memory;

    /// <summary>Перенос выбран: готовимся или ждём его, ход занят.</summary>
    public bool Active => _choice is not null;

    /// <summary>Идёт подготовка: стоим, никаких своих дел.</summary>
    public bool Casting => _choice is not null && _memory.Sent is not null;

    public string? Status => _choice is { } choice ? $"{choice.Way.Title}: переношусь ближе к цели" : null;

    /// <summary>Сколько раз перенесло.</summary>
    public int Arrivals { get; private set; }

    /// <summary>
    /// Чем перенестись к <paramref name="goal"/> прямо сейчас: включено, изучено или есть в сумке, не в откате и не отложено. Только в
    /// основном мире и на сервере, где города известны. <paramref name="later"/> — когда спросить снова: способ занят ненадолго; null — незачем.
    /// </summary>
    public IReadOnlyList<JumpWay> Ways(BrainContext c, Position goal, out DateTime? later)
    {
        later = null;
        var (walk, w) = (c.Settings.Walk, c.World);
        if (!(walk.PortalSkill || walk.PortalScroll || walk.PortalRune) || c.TownPoint is null || w.MapFolder != MapInfo.MainWorld
            || _memory.Spent.Any(s => s.Goal.HorizontalDistanceTo(goal) < Trip.TeleportFrom))
            return [];
        // Прошлый перенос ещё может случиться: второй не начинаем
        if (_memory.Sent is { } sent)
        {
            later = sent.At + Wait;
            return [];
        }

        var ways = new List<JumpWay>();
        var skill = walk.PortalSkill && !Off(c, JumpKind.Skill) && SkillReady(c);
        var scroll = walk.PortalScroll && !Off(c, JumpKind.Scroll) && w.TownScrolls.Count > 0;
        // Без списка открытых точек руну не тратим: закрытая не сработает
        var open = walk.PortalRune && !Off(c, JumpKind.Rune) && w.WayRunes.Count > 0 ? w.OpenWaypoints : null;
        // Откат у предмета и руны общий
        if ((scroll || open is not null) && !ItemReady(c))
            (scroll, open, later) = (false, null, _memory.ItemAt + ItemCooldown);
        // Скилл — первым: поровну — он, предмет цел
        if ((skill || scroll) && c.TownPoint(w.Host.Position) is { } town && Far(town))
        {
            if (skill)
                ways.Add(new JumpWay(JumpKind.Skill, "Скилл «Городской портал»", town, SkillGain));
            if (scroll)
                ways.Add(new JumpWay(JumpKind.Scroll, "Предмет «Портал в город»", town, ScrollGain));
        }
        if (open is not null)
            ways.AddRange(w.Waypoints.Where(p => open.Contains(p.Id) && p.Map == (w.Map?.Id ?? 1) && Far(p.Position))
                .Select(p => new JumpWay(JumpKind.Rune, $"Руна переноса в «{p.Name}»", p.Position, RuneGain, p.Id)));
        return ways;

        bool Far(Position at) => w.Host.Position.HorizontalDistanceTo(at) >= Trip.TeleportFrom;
    }

    private bool Off(BrainContext c, JumpKind kind) => _memory.Off.TryGetValue(kind, out var until) && c.Now < until;

    private static bool SkillReady(BrainContext c)
        => c.World.Skill(c.Skills.TownPortal) is { IsReady: true } skill && c.World.SkillShortage(skill) is null;

    private bool ItemReady(BrainContext c) => c.Now - _memory.ItemAt >= ItemCooldown;

    // Чем тратим способ; у скилла — ничем
    private static IReadOnlyList<InventoryItem> Items(BrainContext c, JumpKind kind) => kind switch
    {
        JumpKind.Scroll => c.World.TownScrolls,
        JumpKind.Rune => c.World.WayRunes,
        _ => [],
    };

    private bool Ready(BrainContext c, JumpKind kind)
        => Enabled(c, kind) && (kind == JumpKind.Skill ? SkillReady(c) : Items(c, kind).Count > 0 && ItemReady(c));

    private static bool Enabled(BrainContext c, JumpKind kind) => kind switch
    {
        JumpKind.Skill => c.Settings.Walk.PortalSkill,
        JumpKind.Scroll => c.Settings.Walk.PortalScroll,
        _ => c.Settings.Walk.PortalRune,
    };

    /// <summary>
    /// Почему сейчас не начинать: бой, напали или рядом (в зоне агра с запасом) агрессивный моб — удар сорвёт подготовку, а откат может
    /// уйти. null — можно.
    /// </summary>
    public static string? Unsafe(BrainContext c)
        => c.Fight.Busy || c.Aggressor is not null ? "идёт бой"
            : c.World.Mobs.FirstOrDefault(m => DangerZones.Aggressive(m) && DangerZones.Inside(m, c.World.Host.Position, c.Settings.Walk.AggroMargin)) is { } mob
                ? $"рядом агрессивный моб ({mob.Name})" : null;

    public void Start(BrainContext c, JumpChoice choice, Position goal) => (_choice, _goal, _since, _steppedAt) = (choice, goal, c.Now, c.Now);

    /// <summary>Шаг: true — ход занят; false — передумали или не вышло (причина в логе), решать путь заново.</summary>
    public bool Step(BrainContext c)
    {
        if (_memory.Sent is not null)
            return true;
        var way = _choice!.Way;
        if (c.Now - _steppedAt > StepGap)
        {
            _choice = null;
            return false;
        }
        _steppedAt = c.Now;
        if ((Unsafe(c) ?? (Ready(c, way.Kind) ? null : "уже не готов")) is { } why)
        {
            c.Log.Info($"{way.Title}: {why} — не начинаю");
            _choice = null;
            return false;
        }
        if (c.Now - _since > PrepareLimit)
        {
            Count(c, way, $"не смог встать и начать за {PrepareLimit.TotalSeconds:0} с");
            _choice = null;
            return false;
        }
        if (c.World.NpcDialogOpen == true)
        {
            c.Send(new NpcDialogCloseAction());
            return true;
        }
        if (DriveWalk.StopAll(c) || c.Runner.BodyBusy(c.World) is not null || c.Standing < MateCast.Stand)
            return true;

        var action = new PortalAction(way.Title, Send(c, way));
        switch (c.Send(action))
        {
            case SubmitStatus.Sent:
                _action = action;
                _memory.Sent = new Sent(_choice, _goal, c.World.Host.Position, c.Now, Items(c, way.Kind).Sum(i => i.Count));
                if (way.Kind != JumpKind.Skill)
                    _memory.ItemAt = c.Now;
                _leapAt = null;
                c.Log.Info($"{way.Title}: начинаю в {At(c.World.Host.Position)}, жду в {At(way.At)}; прогноз ~{_choice.Seconds:0} с с переносом против ~{_choice.Usual:0} с без него{Left(c, _memory.Sent)}");
                return true;
            case SubmitStatus.Failed:
                Count(c, way, "игра не приняла вызов");
                _choice = null;
                return false;
            default:
                return true;
        }
    }

    // Скилл — как кнопкой, предмет — как двойным щелчком, руна — с номером точки
    private static Func<GameControl, Calls.CallResult> Send(BrainContext c, JumpWay way)
    {
        if (way.Kind == JumpKind.Scroll)
        {
            var item = c.World.TownScrolls[0];
            return control => control.Calls.UseItem(item);
        }
        if (way.Kind == JumpKind.Rune)
        {
            var rune = c.World.WayRunes[0];
            return control => control.Calls.TeleportRune(rune, way.Point);
        }
        var skill = c.Skills.TownPortal;
        return control => control.Calls.ApplySkill(skill, 0);
    }

    /// <summary>
    /// Бросить: напали, цель сменилась, погиб. Подготовку игра отменяет (<see cref="PortalAction.Dropped"/>), но самый её конец отменить
    /// нельзя: ещё <see cref="Wait"/> перенос может случиться — следим (<see cref="Watch"/>).
    /// </summary>
    /// <param name="own">Сами передумали — не неудача способа.</param>
    public void Drop(BrainContext c, string why, bool own)
    {
        if (_choice is not { } choice)
            return;
        _choice = null;
        if (_action is { } action)
            c.Forget(action);
        _action = null;
        if (_memory.Sent is { } sent)
            _memory.Sent = sent with { Broken = $"{why} на {(c.Now - sent.At).TotalSeconds:0.0} с", Own = own };
        c.Log.Info($"{choice.Way.Title}: {why} — {(_memory.Sent is null ? "не начинаю" : "бросаю")}");
    }

    /// <summary>
    /// Каждый снимок, до хода поведений: перенесло ли, напали ли, вышел ли срок. true — решать путь заново.
    /// </summary>
    public bool Watch(BrainContext c)
    {
        if (_memory.Changed(c.World.Host.Wid))
        {
            if (_action is { } old)
                c.Forget(old);
            (_choice, _action, _leapAt, _last) = (null, null, null, c.World.Host.Position);
            return true;
        }
        var (host, last) = (c.World.Host, _last);
        _last = host.IsDead ? null : host.Position;
        if (_memory.Spent.Count > 0)
            Reached(c);
        if (_memory.Sent is not { } sent)
            return false;
        if (c.Now - sent.At > Old)
        {
            Clear();
            return true;
        }
        if (host.IsDead)
        {
            Drop(c, "перс погиб", own: false);
            Failed(c, _memory.Sent);
            return true;
        }

        // Бота остановили посреди подготовки и запустили снова: прошлого места нет — судим по городу
        if ((last ?? (host.Position.HorizontalDistanceTo(sent.Choice.Way.At) <= AtPlace ? sent.From : null)) is { } was
            && was.HorizontalDistanceTo(host.Position) > PortalAction.Leap)
            _leapAt ??= c.Now;
        if (_leapAt is { } leap)
        {
            var off = host.Position.HorizontalDistanceTo(sent.Choice.Way.At);
            if (off > AtPlace && c.Now - leap < Settle)
                return false;
            // Место моргнуло (загрузка) и вернулось — не перенос
            if (off > AtPlace && host.Position.HorizontalDistanceTo(sent.From) <= PortalAction.Leap)
            {
                _leapAt = null;
                return false;
            }
            Landed(c, sent, leap, off);
            return true;
        }

        if (host.IsCasting || host.CastingSkillId is > 0)
            _memory.Sent = sent = sent with { Cast = (sent.Cast?.First ?? c.Now, c.Now) };
        if (_choice is not null && c.Aggressor is { } mob)
        {
            Drop(c, $"напал {mob.Name}", own: false);
            return true;
        }
        if (c.Now - sent.At < Wait)
            return false;
        var waiting = _choice is not null;
        Failed(c, sent);
        return waiting;
    }

    /// <summary>Перенёс мастер: прыжок места — его, а не наш.</summary>
    public void RodeInstead() => (_memory.Sent, _leapAt) = (null, null);

    private void Landed(BrainContext c, Sent sent, DateTime leap, float off)
    {
        var way = sent.Choice.Way;
        var text = $"{way.Title}: перенесло за {(leap - sent.At).TotalSeconds:0.0} с из {At(sent.From)} в {At(c.World.Host.Position)}";
        _memory.Fails.Remove(way.Kind);
        if (off <= AtPlace)
            c.Log.Info($"{text} — куда ждали{Broken(sent)}{Left(c, sent)}");
        else
        {
            // Скилл и предмет ведут в один город: ошиблись в нём — не тратить и второй способ
            JumpKind[] wrong = way.Kind == JumpKind.Rune ? [JumpKind.Rune] : [JumpKind.Skill, JumpKind.Scroll];
            foreach (var kind in wrong)
                _memory.Off[kind] = c.Now + RefuseFor;
            c.Log.Warning($"{text}, а ждали в {At(way.At)}: промах {off:0} м{Broken(sent)}{Left(c, sent)} — {RefuseFor.TotalMinutes:0} мин {(way.Kind == JumpKind.Rune ? "руной" : "в город")} не переношусь, путь решаю отсюда");
        }
        _memory.Spent.Add(sent);
        Arrivals++;
        Clear();
    }

    private void Failed(BrainContext c, Sent sent)
    {
        var cast = sent.Cast is { } seen ? $"каст видел с {(seen.First - sent.At).TotalSeconds:0.0} по {(seen.Last - sent.At).TotalSeconds:0.0} с" : "каста не видел";
        var text = $"не перенесло за {(c.Now - sent.At).TotalSeconds:0} с ({(sent.Broken is { } why ? why + ", " : "")}{cast}), был в {At(sent.From)}, сейчас в {At(c.World.Host.Position)}{Left(c, sent)}";
        // Предмет ушёл, а переноса нет — второй не тратить, кто бы ни был виноват
        if (Items(c, sent.Choice.Way.Kind).Sum(i => i.Count) < sent.Had)
        {
            _memory.Off[sent.Choice.Way.Kind] = c.Now + RefuseFor;
            c.Log.Warning($"{sent.Choice.Way.Title}: {text} — потрачен зря, {RefuseFor.TotalMinutes:0} мин так не переношусь");
        }
        else if (sent.Own)
            c.Log.Info($"{sent.Choice.Way.Title}: {text}");
        else
            Count(c, sent.Choice.Way, text);
        Clear();
    }

    private void Clear() => (_choice, _action, _memory.Sent, _leapAt) = (null, null, null, null);

    // Неудача способа; вторая подряд — отложить
    private void Count(BrainContext c, JumpWay way, string why)
    {
        var count = _memory.Fails.TryGetValue(way.Kind, out var was) && c.Now - was.At < RefuseFor ? was.Count + 1 : 1;
        _memory.Fails[way.Kind] = (count, c.Now);
        if (count >= Tries)
        {
            _memory.Off[way.Kind] = c.Now + RefuseFor;
            _memory.Fails.Remove(way.Kind);
        }
        c.Log.Warning($"{way.Title}: {why} — {(count >= Tries ? $"{count}-й раз подряд, {RefuseFor.TotalMinutes:0} мин так не переношусь" : "иду обычным путём, потом попробую ещё раз")}");
    }

    // Дошли до цели, к которой прыгали, — к ней снова можно; заодно сверить прогноз
    private void Reached(BrainContext c)
        => _memory.Spent.RemoveAll(s =>
        {
            if (s.Goal.HorizontalDistanceTo(c.World.Host.Position) >= Trip.TeleportFrom)
                return c.Now - s.At >= RefuseFor;
            c.Log.Info($"{s.Choice.Way.Title}: у цели через {(c.Now - s.At).TotalSeconds:0} с от начала переноса (прогноз ~{s.Choice.Seconds:0} с, без переноса ~{s.Choice.Usual:0} с)");
            return true;
        });

    private static string Broken(Sent sent) => sent.Broken is { } why ? $" (хотя {why})" : "";

    // Чего осталось — чтобы по логу видеть, потратился ли при срыве
    private static string Left(BrainContext c, Sent sent)
        => sent.Choice.Way.Kind != JumpKind.Skill ? $"; в сумке {Items(c, sent.Choice.Way.Kind).Sum(i => i.Count)} (было {sent.Had})"
            : c.World.Skill(c.Skills.TownPortal) is { IsReady: false } skill ? $"; откат скилла {TimeSpan.FromMilliseconds(skill.CooldownLeftMs):h\\:mm\\:ss}" : "; скилл не в откате";

    private static string At(Position p) => $"({p.X:0}; {p.Y:0}; h {p.Height:0})";

    /// <summary>Бот остановлен. Память о тратах остаётся, о начатом — тоже: чем кончилось, скажет следующий запуск.</summary>
    public void Reset()
    {
        if (_memory.Sent is { Broken: null } sent)
            _memory.Sent = sent with { Broken = "бот остановлен", Own = true };
        (_choice, _action, _leapAt, _last) = (null, null, null, null);
    }
}

/// <summary>
/// Память переносов: откат предмета, неудачи и отказы способов, куда уже прыгали. Одна на подключение: мозг на каждый «Старт» новый, а
/// забыть — значит потратить ещё штуку. Помнит одного персонажа: вошли в том же клиенте другим — с чистого листа.
/// </summary>
public sealed class JumpMemory
{
    private uint _wid;

    /// <summary>Персонаж не тот, что был, — память очищена. Без WID (загрузка) — не знаем, не трогаем.</summary>
    internal bool Changed(uint wid)
    {
        if (wid == 0 || wid == _wid)
            return false;
        _wid = wid;
        (Sent, ItemAt) = (null, default);
        Fails.Clear();
        Off.Clear();
        Spent.Clear();
        return true;
    }

    internal PortalJump.Sent? Sent { get; set; }
    /// <summary>Когда применили предмет.</summary>
    internal DateTime ItemAt { get; set; }
    internal Dictionary<JumpKind, (int Count, DateTime At)> Fails { get; } = [];
    internal Dictionary<JumpKind, DateTime> Off { get; } = [];
    /// <summary>Куда уже прыгали и ещё не дошли.</summary>
    internal List<PortalJump.Sent> Spent { get; } = [];
}
