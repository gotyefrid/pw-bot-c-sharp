using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Что показать в окне про бафы запущенного бота.</summary>
/// <param name="Note">Что делаю или почему жду.</param>
/// <param name="Looks">Строки глазами бота на последнем снимке.</param>
public sealed record BuffView(string Note, IReadOnlyList<RowLook> Looks, IReadOnlyDictionary<int, BuffNote> Rows)
{
    public static readonly BuffView Empty = new("", [], new Dictionary<int, BuffNote>());
}

/// <summary>Бафы для окна: состояние и значки, которые бот узнал сам (их надо записать в настройки).</summary>
public interface IBuffKeeper
{
    BuffView View { get; }

    /// <summary>Забрать узнанный значок скилла; false — новых нет.</summary>
    bool TryTake(out int skill, out int buff);
}

/// <summary>
/// Держит бафы на себе и на пати по решению <see cref="PartyBuffs.Decide"/>: останавливает поход (в воздухе — зависает), кастует
/// (<see cref="MateCast"/>), ждёт значок и отпускает ход — дальше идёт тот, кто вёл. Чужой каст, копание, медитацию, разговор и дела из
/// нескольких шагов не прерывает. Стоит сразу после «выжить» и лечения: они важнее. Строк нет или выключено — ничего не делает.
/// </summary>
/// <param name="leaders">Снимки других вкладок окна: кто из пати уже кастует тот же баф; нет — только очередь.</param>
public sealed class PartyBuffBehavior(LeaderBoard? leaders = null) : IBehavior, IWatchingBehavior, IDeadWatchingBehavior, IBuffKeeper
{
    /// <summary>Каст прошёл — столько ждём значок: в игре он появляется через 0,1–1 с, у сопартийцев — в ту же секунду.</summary>
    public static readonly TimeSpan IconWait = TimeSpan.FromSeconds(3);

    /// <summary>Новый значок у учебного каста: столько ждём, не придёт ли второй (один скилл бывает с двумя значками).</summary>
    public static readonly TimeSpan IconSettle = TimeSpan.FromSeconds(0.6);

    /// <summary>Не прошло или не достал — столько по этой цели не пробуем; <see cref="FailLimit"/> раз подряд — <see cref="LongPause"/>.</summary>
    public static readonly TimeSpan FailPause = TimeSpan.FromSeconds(20), LongPause = TimeSpan.FromMinutes(10);
    public const int FailLimit = 3;

    /// <summary>Встать и взять участника в цель — дольше не ждём (толкают, цель не выделяется): считаем, что не прошло.</summary>
    public static readonly TimeSpan PrepareLimit = TimeSpan.FromSeconds(5);

    /// <summary>Взяли участника в цель — столько ждём его значки: в игре приходят за ~0,5 с. Список так и пуст — бафов нет.</summary>
    public static readonly TimeSpan CheckWait = TimeSpan.FromSeconds(1.2);

    /// <summary>
    /// Столько после отправки нет ни каста, ни перезарядки — игра баф не приняла (далеко, стена): не стоим весь срок действия, он держал
    /// бы бой и лечение. Принятый каст виден по кастуемому скиллу через 0,2 с.
    /// </summary>
    public static readonly TimeSpan StartWait = TimeSpan.FromSeconds(2);

    private sealed record Fail(int Count, DateTime Until, bool Refused);

    /// <summary>Каст, итога которого ждём; <paramref name="Before"/> — свои значки до него.</summary>
    /// <param name="Alive">Когда последний раз видели, что каст идёт (сначала — когда отправили).</param>
    private sealed record Casting(BuffAct Act, HashSet<int> Before, DateTime Alive)
    {
        public DateTime? Confirmed { get; init; }
        /// <summary>Когда появился новый значок (учебный каст).</summary>
        public DateTime? NewIconAt { get; init; }
    }

    private readonly MateCast _cast = new();
    private Casting? _casting;
    // С какого времени готовимся к касту
    private DateTime? _preparing;
    // Кого берём в цель ради значков, с какого времени, когда взяли, и кто был в ней до того
    private (uint Wid, DateTime Started, DateTime Since, uint Before)? _check;

    // Скилл + WID цели (0 — сам) → неудачи подряд и до какого времени не пробуем
    private readonly Dictionary<(int Skill, uint Wid), Fail> _fails = [];
    // Участник, по которому каст не прошёл, → до какого времени не пробуем по нему ничего: дело обычно в нём (стена, бежит), а не в
    // скилле, и каждый следующий баф простоял бы те же секунды. Счёт «три подряд» — у каждого бафа свой: один негодный не выключает остальные
    private readonly Dictionary<uint, DateTime> _refusedBy = [];
    // Скилл → с какого времени баф нужен
    private readonly Dictionary<int, DateTime> _wanted = [];
    // Очередь баферов: сколько отстояли, прошлый ход и у кого тогда не было бафа (скилл, WID; 0 — у себя)
    private TimeSpan _queued;
    private DateTime _queueAt;
    private HashSet<(int Skill, uint Wid)> _lacking = [];
    // Чьему пустому списку значков верим; ушёл из видимости — проверять заново
    private readonly HashSet<uint> _checked = [];
    // Узнанные значки, пока их не записало в настройки окно; скиллы, у которых узнать не вышло
    private readonly Dictionary<int, int> _learned = [];
    private readonly HashSet<int> _learnFailed = [];
    private readonly ConcurrentQueue<(int Skill, int Buff)> _taken = new();
    // Причина ожидания и с какого времени она — для лога
    private (string Key, DateTime Since)? _reason;
    private bool _ticked;

    private volatile BuffView _view = BuffView.Empty;

    public string Name => "бафы";
    public string? Status { get; private set; }
    public BuffView View => _view;

    public bool TryTake(out int skill, out int buff)
    {
        var got = _taken.TryDequeue(out var pair);
        (skill, buff) = pair;
        return got;
    }

    public bool Tick(BrainContext c)
    {
        _ticked = true;
        Status = null;
        var settings = Rows(c.Settings.Buffs);
        if (!settings.Enabled || !settings.Rows.Any(r => r.Enabled))
        {
            (_casting, _preparing) = (null, null);
            _wanted.Clear();
            _lacking.Clear();
            var off = PartyBuffs.Decide(c.World, settings, [], new BuffSituation());
            Show(off.Note, [], off.Rows);
            return Restore(c);
        }

        Watch(c);
        var looks = PartyBuffs.Look(c.World, settings, _checked.Contains);
        Remember(c, looks);

        var casting = _casting;
        if (casting is not null && Waits(c, casting, looks))
        {
            Show(casting.Act.Kind == BuffActKind.Learn ? $"Бафаю {casting.Act.Title} — узнаю значок" : $"Бафаю {casting.Act.Title}", looks, _view.Rows);
            Status = $"бафаю {casting.Act.Title}";
            // Каст ещё идёт — ход держим; прошёл, а на нас напали — значок дождёмся и в бою
            return casting.Confirmed is null || c.Aggressor is null;
        }
        // Значок только что узнан — решаем уже с ним, иначе учебный каст повторится
        if (casting?.Act.Kind == BuffActKind.Learn)
        {
            settings = Rows(c.Settings.Buffs);
            looks = PartyBuffs.Look(c.World, settings, _checked.Contains);
            Remember(c, looks);
        }

        var now = Situation(c);
        now = now with { Queued = Queue(c, settings, looks, now) };
        var plan = PartyBuffs.Decide(c.World, settings, looks, now);
        Show(plan.Note, looks, plan.Rows);
        LogReason(c, plan);
        if (plan.Act is not { } act)
        {
            _preparing = null;
            return Restore(c);
        }
        if (act.Kind == BuffActKind.Check)
            return Check(c, act);
        // Проверяли участника — цель вернёт MateCast, если возьмёт свою; ту, что была до проверки, — сейчас
        if (_check is not null && Restore(c))
            return true;
        return Cast(c, act, looks);
    }

    // Строки с узнанными значками, которых в настройках ещё нет (их запишет окно)
    private BuffSettings Rows(BuffSettings s)
    {
        foreach (var row in s.Rows.Where(r => r.Buff != 0))
        {
            _learned.Remove(row.SkillId);
            _learnFailed.Remove(row.SkillId);
        }
        return _learned.Count == 0 ? s : new BuffSettings
        {
            Enabled = s.Enabled, InCombat = s.InCombat, ManaFloor = s.ManaFloor, PartyRadius = s.PartyRadius,
            Rows = s.Rows.Select(r =>
            {
                var row = r.Copy();
                if (_learned.TryGetValue(r.SkillId, out var buff))
                    row.Buff = buff;
                return row;
            }).ToList(),
        };
    }

    // Кого видно: пустой список значков у вернувшегося в видимость — ещё не «бафов нет»
    private void Watch(BrainContext c)
    {
        var party = c.World.Party.Members.Select(m => m.Wid).ToList();
        foreach (var gone in _fails.Keys.Where(k => k.Wid != 0 && !party.Contains(k.Wid)).ToList())
            _fails.Remove(gone);
        var seen = c.World.Players.Where(p => p.Buffs is not null).ToList();
        _checked.IntersectWith(seen.Select(p => p.Wid));
        _checked.UnionWith(seen.Where(p => p.Buffs!.Count > 0).Select(p => p.Wid));
        if (_check is { } check && c.World.Host.TargetWid == check.Wid && c.Now - check.Since >= CheckWait)
            _checked.Add(check.Wid);
    }

    // С какого времени нужда; у кого баф появился — неудачи по нему забыты
    private void Remember(BrainContext c, IReadOnlyList<RowLook> looks)
    {
        foreach (var look in looks)
        {
            var skill = look.Row.SkillId;
            if (!look.Needed)
                _wanted.Remove(skill);
            else if (!_wanted.ContainsKey(skill))
                _wanted[skill] = c.Now;
            if (look.SelfHas == true)
                _fails.Remove((skill, 0));
            foreach (var mate in look.Mates.Where(m => m.State == MateBuff.Has))
                _fails.Remove((skill, mate.Wid));
        }

        // Кому баф только что лёг не от нас — положил другой бафер
        var own = _casting?.Act;
        bool Got((int Skill, uint Wid) lack) => looks.Any(l => l.Row.SkillId == lack.Skill
            && (lack.Wid == 0 ? l.SelfHas == true : l.Mates.Any(m => m.Wid == lack.Wid && m.State == MateBuff.Has)));
        if (_lacking.Any(l => Got(l) && !(own?.Row.SkillId == l.Skill && own.Expect.Contains(l.Wid))))
            _queued = TimeSpan.Zero;
        _lacking = [.. looks.Where(l => l.Needed && l.Row.Where != BuffWhere.Self).SelectMany(l => l.Lacking.Select(m => (l.Row.SkillId, m.Wid))
            .Concat(l.SelfHas == false ? [(l.Row.SkillId, 0u)] : []))];
    }

    // Ждём итога каста и значка; false — дождались или срок вышел
    private bool Waits(BrainContext c, Casting casting, IReadOnlyList<RowLook> looks)
    {
        if (casting.Confirmed is not { } confirmed)
        {
            if (c.Mine.OfType<SkillAction>().FirstOrDefault() is { } sent)
            {
                // Кастуемый скилл не читается — отличить «не принят» от «кастуется» нечем: ждём срок действия
                var host = c.World.Host;
                if (host.CastingSkillId is null || host.IsCasting || host.CastingSkillId == casting.Act.Row.SkillId)
                    _casting = casting with { Alive = c.Now };
                else if (c.Now - casting.Alive >= StartWait)
                {
                    c.Forget(sent);
                    Refused(c, casting.Act, "");
                }
            }
            else
                _casting = null;
            return _casting is not null;
        }

        var (act, over) = (casting.Act, c.Now - confirmed >= IconWait);
        if (act.Kind == BuffActKind.Learn)
        {
            var icons = (c.World.MyBuffs ?? []).Where(b => !casting.Before.Contains(b)).Distinct().ToList();
            if (icons.Count > 0 && casting.NewIconAt is null)
                _casting = casting = casting with { NewIconAt = c.Now };
            if (!over && (casting.NewIconAt is not { } at || c.Now - at < IconSettle))
                return true;
            Learned(c, act.Row, icons);
            _casting = null;
            return false;
        }

        var look = looks.FirstOrDefault(l => l.Row.SkillId == act.Row.SkillId);
        // Участник ушёл или погиб — не неудача
        var missing = look is null ? [] : act.Expect.Where(wid => wid == 0 ? look.SelfHas == false
            : look.Mates.Any(m => m.Wid == wid && m.State is MateBuff.Lacks or MateBuff.Unsure)).ToList();
        if (missing.Count > 0 && !over)
            return true;
        // Значки есть, а скилл ещё кастуется (0,6–3,5 с): следующий баф игра молча не примет, а шаг может его сорвать
        if (missing.Count == 0 && !over && c.World.Host.CastingSkillId == act.Row.SkillId)
            return true;
        foreach (var wid in missing)
            Failed(c, act.Row, wid, wid == 0 ? "значок не появился" : $"не достал: {look!.Mates.First(m => m.Wid == wid).Nick}", refused: false);
        _casting = null;
        return false;
    }

    private void Learned(BrainContext c, BuffRow row, IReadOnlyList<int> icons)
    {
        if (icons.Count == 1)
        {
            _learned[row.SkillId] = icons[0];
            _taken.Enqueue((row.SkillId, icons[0]));
            c.Log.Info($"Бафы: {row.Title} — значок запомнен: {icons[0]}");
            return;
        }
        _learnFailed.Add(row.SkillId);
        c.Log.Info($"Бафы: {row.Title} — значок не определился (новых значков {icons.Count}{(icons.Count > 0 ? ": " + string.Join(", ", icons) : "")}) — выбери в окне");
    }

    private void Refused(BrainContext c, BuffAct act, string details)
    {
        (_casting, _preparing) = (null, null);
        Failed(c, act.Row, act.Wid, $"не прошло{(act.Nick.Length > 0 ? ": " + act.Nick : "")}{(details.Length > 0 ? $" ({details})" : "")}", refused: true);
    }

    // Очередь идёт, пока баф нужен и бафать можно (бой её только останавливает: иначе на фарме последний не бафнул бы никогда). Баф, которого
    // не было, положил кто-то другой или другой бафер сейчас кастует — он работает, наша очередь сначала
    private TimeSpan Queue(BrainContext c, BuffSettings s, IReadOnlyList<RowLook> looks, BuffSituation now)
    {
        var step = c.Now - _queueAt;
        _queueAt = c.Now;
        if (_lacking.Count == 0 || looks.Any(l => now.CastBy(l.Row.SkillId) is not null))
            _queued = TimeSpan.Zero;
        // Ход был не у нас (лечение, свой каст) — не больше полусекунды
        else if (PartyBuffs.Common(c.World, s, now) is null)
            _queued += step < TimeSpan.FromSeconds(0.5) ? step : TimeSpan.FromSeconds(0.5);
        return _queued;
    }

    private void Failed(BrainContext c, BuffRow row, uint wid, string what, bool refused)
    {
        var count = (_fails.TryGetValue((row.SkillId, wid), out var was) ? was.Count : 0) + 1;
        var pause = count >= FailLimit ? LongPause : FailPause;
        _fails[(row.SkillId, wid)] = new Fail(count, c.Now + pause, refused);
        if (refused && wid != 0)
            _refusedBy[wid] = c.Now + FailPause;
        c.Log.Info($"Бафы: {row.Title} — {what}, {(count >= FailLimit ? $"{count}-й раз подряд — 10 мин" : "20 с")} не пробую");
    }

    private BuffSituation Situation(BrainContext c)
    {
        var body = c.Runner.BodyAction;
        var walking = body is DriveAction or MoveAction;
        var pending = c.Runner.Pending;
        return new BuffSituation
        {
            Fighting = c.Aggressor is not null || c.Fight.Busy,
            Walking = walking,
            Busy = c.World.Host.IsCasting || body is null && c.World.Host.CastingSkillId > 0 && c.Runner.BodyBusy(c.World) is not null ? "кастую"
                : c.World.Host.Gather is { Active: true } || pending.Any(a => a is GatherAction) ? "копаю"
                : pending.Any(a => a is PickupAction) ? "подбираю"
                : pending.Any(a => a is FlyAction) ? "взлетаю или сажусь"
                : c.World.Host.Sitting == true || pending.Any(a => a is MeditateAction) ? "медитирую"
                : c.Talking ? "разговор с NPC"
                : c.InMiddle ?? (body is null || walking ? null : body.Name),
            Paused = (skill, wid) => _fails.TryGetValue((skill, wid), out var f) && f.Until > c.Now
                ? new BuffPause(f.Until - c.Now, f.Refused, f.Count >= FailLimit)
                : _refusedBy.TryGetValue(wid, out var until) && until > c.Now ? new BuffPause(until - c.Now, true, false) : null,
            Wanted = skill => _wanted.TryGetValue(skill, out var since) ? c.Now - since : TimeSpan.Zero,
            LearnFailed = _learnFailed.Contains,
            CastBy = skill => c.World.Party.Members.Where(m => m.Wid != c.World.Host.Wid && m.Name.Length > 0)
                .FirstOrDefault(m => leaders?.Find(m.Name, c.Now)?.Host.CastingSkillId == skill)?.Name,
        };
    }

    private bool Cast(BrainContext c, BuffAct act, IReadOnlyList<RowLook> looks)
    {
        if (_preparing is null && c.Runner.BodyAction is DriveAction or MoveAction)
            c.Log.Info($"Бафы: остановил путь ради {act.Title}");
        _preparing ??= c.Now;
        if (c.Now - _preparing > PrepareLimit)
        {
            _preparing = null;
            Failed(c, act.Row, act.Wid, act.Wid == 0 ? "не смог встать" : $"не смог встать и взять в цель: {act.Nick}", refused: true);
            return Restore(c);
        }

        // И на себя, и по области — свой WID: с нулевым сервер скилл на цель не принимает, а по области принимает оба
        var wid = act.Wid == 0 ? c.World.Host.Wid : act.Wid;
        _casting = new Casting(act, [.. c.World.MyBuffs ?? []], c.Now);
        switch (_cast.Step(c, new SkillAction(act.Row.SkillId, wid, approach: false, $"баф {act.Title}"), act.Nick))
        {
            case MateCastStep.Sent:
                _preparing = null;
                var near = looks.First(l => l.Row.SkillId == act.Row.SkillId).Mates.Count(m => m.Near);
                c.Log.Info($"Бафы: {act.Title} — {act.Why}{(near > 0 ? $" (рядом {near})" : "")}");
                Say($"Бафаю {act.Title}");
                return true;
            case MateCastStep.Preparing:
                _casting = null;
                Say($"Останавливаюсь — бафну {act.Title}");
                return true;
            case MateCastStep.Failed:
                Refused(c, act, "");
                return Restore(c);
            default:
                _casting = null;
                Say("Жду: занято");
                return _cast.Restore(c);
        }
    }

    // Взять в цель и подождать значки; поход при этом идёт, стоять не нужно
    private bool Check(BrainContext c, BuffAct act)
    {
        if (_check is not { } check || check.Wid != act.Wid)
            _check = check = (act.Wid, c.Now, c.Now, _check?.Before ?? c.World.Host.TargetWid);
        // Не выделяется — верим пустому списку: худшее — один лишний каст. Срок — от начала: попытки выделить его не продлевают
        if (c.Now - check.Started > PrepareLimit)
        {
            _checked.Add(act.Wid);
            return Restore(c);
        }
        if (c.World.Host.TargetWid != act.Wid)
        {
            _check = check with { Since = c.Mine.OfType<SelectPlayerAction>().Any() ? check.Since : c.Now };
            c.Submit(new SelectPlayerAction(act.Wid, act.Nick));
        }
        return true;
    }

    // Делать нечего — вернуть цель, что была до нас (после проверки и после каста). true — ход занят
    private bool Restore(BrainContext c)
    {
        if (_check is not { } check)
            return _cast.Restore(c);
        _check = null;
        if (c.World.Host.TargetWid != check.Wid || check.Before == check.Wid)
            return false;
        return c.Submit(c.World.Mobs.FirstOrDefault(m => m.Wid == check.Before && !m.IsDead) is { } mob ? new SelectTargetAction(mob) : new UnselectAction());
    }

    private void Say(string note)
    {
        Status = char.ToLower(note[0]) + note.Substring(1);
        _view = _view with { Note = note };
    }

    private void Show(string note, IReadOnlyList<RowLook> looks, IReadOnlyDictionary<int, BuffNote> rows)
        => _view = new BuffView(note, looks, rows);

    // Причина ожидания — в лог, когда сменилась и продержалась: секундные ожидания (каст кончается, значок пропал миг назад) — не новость
    private void LogReason(BrainContext c, BuffPlan plan)
    {
        if (!plan.Waiting)
        {
            _reason = null;
            return;
        }
        var key = new string(plan.Note.Where(ch => !char.IsDigit(ch)).ToArray());
        if (_reason?.Key != key)
            _reason = (key, c.Now);
        else if (c.Now - _reason.Value.Since >= TimeSpan.FromSeconds(2) && _reason.Value.Since != DateTime.MinValue)
        {
            c.Say("buffs:" + key, $"Бафы: жду — {plan.Note}");
            // Сказали — эта же причина молчит, пока не сменится
            _reason = (key, DateTime.MinValue);
        }
    }

    public void OnOutcome(BrainContext context, ActionOutcome outcome)
    {
        if (outcome.Action is not SkillAction)
            return;
        var casting = _casting;
        _casting = null;
        if (casting is null || outcome.Status == ActionStatus.Cancelled)
            return;
        if (outcome.Status == ActionStatus.Confirmed)
            _casting = casting with { Confirmed = context.Now };
        else
            Refused(context, casting.Act, outcome.Details);
    }

    public void Observe(BrainContext context, IBehavior? acted)
    {
        if (!_ticked)
            _preparing = null;
        if (!_ticked && acted is not null && context.Settings.Buffs.Enabled && context.Settings.Buffs.Rows.Any(r => r.Enabled))
            _view = _view with { Note = $"Жду: {acted.Name}" };
        _ticked = false;
    }

    public void ObserveDead(BrainContext context)
    {
        (_casting, _preparing, _check) = (null, null, null);
        _wanted.Clear();
        _lacking.Clear();
        _cast.Reset();
        _view = _view with { Note = "Персонаж мёртв" };
    }

    /// <summary>Узнанные значки, которые окно ещё не забрало, переживают стоп.</summary>
    public void Reset()
    {
        (_casting, _preparing, _check, _reason, Status) = (null, null, null, null, null);
        _fails.Clear();
        _refusedBy.Clear();
        _wanted.Clear();
        _checked.Clear();
        _lacking.Clear();
        _learnFailed.Clear();
        _cast.Reset();
        _view = BuffView.Empty;
    }
}
