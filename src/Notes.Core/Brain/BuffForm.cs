using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Облик (тигр, лиса) и бафы, которые работают только в человеке: выйти ради бафа тем же скиллом, каким превращаются, и вернуться, когда
/// бафать нечего. Часть <see cref="PartyBuffBehavior"/>. В каком персонаж облике, видно по своему значку (<see cref="ClassSkills.Forms"/>).
/// Облик выбирает игрок: выходим только вне боя, возвращаемся и в бою; вернул его сам — долга нет.
/// </summary>
internal sealed class BuffForm
{
    /// <summary>
    /// Нажали — столько ждём, пока значок облика пропадёт или появится; нет — не прошло. Игра нажатие приняла (пошёл откат), а значок
    /// опаздывает, — <see cref="LateIcon"/>: второе нажатие переключило бы облик обратно.
    /// </summary>
    public static readonly TimeSpan IconWait = TimeSpan.FromSeconds(3), LateIcon = TimeSpan.FromSeconds(10);

    /// <summary>Вернулись — столько не выходим снова: баф, который то нужен, то нет, не должен дёргать облик.</summary>
    public static readonly TimeSpan ReturnPause = TimeSpan.FromSeconds(30);

    private readonly MateCast _cast = new();
    // Скилл облика, в который надо вернуться; null — не выходили
    private SkillInfo? _owed;
    // С какого времени пробуем встать и нажать; когда нажали и что: выход или возврат
    private DateTime? _preparing, _sent;
    private bool _leaving;
    // Последнее нажатие и приняла ли его игра
    private SkillAction? _press;
    private bool _accepted;
    // Не вышло подряд; до какого времени облик не трогаем
    private int _fails;
    private DateTime _pausedUntil;
    // Для строки при «Стоп»: контекста там нет
    private ILogger? _log;

    /// <summary>Вышли ради бафа и ещё не вернулись.</summary>
    public bool Owes => _owed is not null;

    /// <summary>Значок облика: в узнавании значка бафа не участвует.</summary>
    public static bool IsIcon(BrainContext c, int buff) => c.Skills.Forms.Any(f => f.Icon == buff);

    private static FormSkills? Worn(BrainContext c) => c.Skills.Forms.FirstOrDefault(f => c.World.MyBuffs?.Contains(f.Icon) == true);

    // Чем персонаж превращается: первый выученный из списка (выученный усиленный заменяет прежний)
    private static SkillInfo? Shift(BrainContext c, FormSkills form) => form.Skills.Select(c.World.Skill).FirstOrDefault(s => s is not null);

    /// <summary>В облике, и баф в нём не работает. Маска не прочитана или баф «только в облике» — не наше дело, решит игра.</summary>
    public static bool Blocks(BrainContext c, SkillInfo buff) => buff.HumanOnly && Worn(c) is not null;

    /// <summary>Почему из-за облика этот баф сейчас не наложить; null — можно (если надо — выйдя, <see cref="Leave"/>).</summary>
    public string? WhyNot(BrainContext c, SkillInfo buff)
    {
        if (_sent is not null)
            return "меняю облик";
        var fighting = c.Aggressor is not null || c.Fight.Busy;
        var mana = buff.ManaCost ?? 0;
        if (_owed is { } owed)
            return fighting ? "бой — сначала верну облик"
                : c.World.Host.Mp < mana + (owed.ManaCost ?? 0) ? "мало маны на баф и возврат в облик" : null;
        if (!Blocks(c, buff))
            return null;
        if (Shift(c, Worn(c)!) is not { } shift)
            return "в облике не работает, а чем из него выйти, не знаю";
        return fighting ? "в облике — бафну после боя"
            : c.Now < _pausedUntil ? $"в облике — выйду через {Math.Ceiling((_pausedUntil - c.Now).TotalSeconds):0} с"
            : !shift.IsReady ? "в облике — откат превращения"
            : c.World.Host.Mp < mana + 2 * (shift.ManaCost ?? 0) ? "в облике — мало маны на выход, баф и возврат"
            : null;
    }

    /// <summary>
    /// Каждый ход до решения: сменился ли облик после нажатия. true — ещё ждём, ход занят (в бою и дольше <see cref="IconWait"/> — не держим).
    /// </summary>
    public bool Waits(BrainContext c)
    {
        var worn = Worn(c) is not null;
        if (_sent is not { } sent)
        {
            // Облик уже есть: вернул игрок
            if (worn && Owes)
                (_owed, _fails, _pausedUntil) = (null, 0, default);
            return false;
        }
        if (worn != _leaving)
        {
            (_sent, _fails) = (null, 0);
            if (!_leaving)
                (_owed, _pausedUntil) = (null, c.Now + ReturnPause);
            return false;
        }
        if (c.Now - sent >= (_accepted ? LateIcon : IconWait))
            Failed(c);
        return _sent is not null && c.Now - sent < IconWait && c.Aggressor is null;
    }

    /// <summary>Итог превращения; false — действие не наше.</summary>
    public bool OnOutcome(ActionOutcome outcome)
    {
        if (outcome.Action != _press)
            return false;
        _accepted = outcome.Status == ActionStatus.Confirmed;
        return true;
    }

    /// <summary>Выйти из облика, если баф иначе не наложить. true — выходим, ход занят.</summary>
    public bool Leave(BrainContext c, SkillInfo buff, string title)
    {
        if (!Blocks(c, buff) || Shift(c, Worn(c)!) is not { } shift)
            return false;
        _leaving = true;
        if (!Press(c, shift))
            return false;
        if (_sent is not null)
        {
            (_owed, _log) = (shift, c.Log);
            c.Log.Info($"Бафы: выхожу из облика «{shift.Name}» ради {title}");
        }
        return true;
    }

    /// <summary>Бафать нечего — вернуться в облик. true — ход занят. Занят, откат, пауза или мало маны — ждём, ход свободен.</summary>
    /// <param name="busy">Чем занят персонаж; null — ничем или идёт.</param>
    public bool Return(BrainContext c, string? busy)
    {
        if (_sent is not null)
            return false;
        var lack = _owed is { } form ? c.World.SkillShortage(form.Id) : null;
        if (lack is not null)
            c.Say("buff-form", $"Бафы: в облик «{_owed!.Name}» вернусь позже — {lack}", seconds: 300);
        if (_owed is not { } owed || lack is not null || busy is not null || c.Now < _pausedUntil
            || c.World.Skill(owed.Id) is not { IsReady: true } shift)
        {
            _preparing = null;
            return false;
        }
        _leaving = false;
        if (!Press(c, shift))
            return false;
        if (_sent is not null)
            c.Log.Info($"Бафы: возвращаюсь в облик «{shift.Name}»");
        return true;
    }

    // Встать и нажать превращение. true — ход занят
    private bool Press(BrainContext c, SkillInfo shift)
    {
        _preparing ??= c.Now;
        (_press, _accepted) = (new SkillAction(shift.Id, 0, approach: false, $"превращение «{shift.Name}»", IconWait), false);
        var step = c.Now - _preparing > PartyBuffBehavior.PrepareLimit ? MateCastStep.Failed : _cast.Step(c, _press, "");
        switch (step)
        {
            case MateCastStep.Preparing:
                return true;
            case MateCastStep.Sent:
                (_preparing, _sent) = (null, c.Now);
                return true;
            case MateCastStep.Failed:
                Failed(c);
                return false;
            default:
                _preparing = null;
                return false;
        }
    }

    private void Failed(BrainContext c)
    {
        (_preparing, _sent) = (null, null);
        var last = ++_fails >= PartyBuffBehavior.FailLimit;
        _pausedUntil = c.Now + (last ? PartyBuffBehavior.LongPause : PartyBuffBehavior.FailPause);
        if (last)
            c.Log.Warning($"Бафы: не {(_leaving ? "вышел из облика" : "вернулся в облик")} {_fails}-й раз подряд — 10 мин не пробую"
                          + (_leaving ? "" : ", вернись сам"));
        // Не вернулись — долг остаётся
        if (_leaving)
            _owed = null;
    }

    /// <summary>Ход был у другого поведения или персонаж погиб: срок «встать» — заново.</summary>
    public void Interrupted() => _preparing = null;

    /// <summary>«Стоп»: ничего не нажимаем, долг забываем.</summary>
    public void Reset()
    {
        if (_owed is { } owed && (_sent is null || _leaving))
            _log?.Info($"Бафы: стоп — остаюсь человеком, в облик «{owed.Name}» вернись сам");
        (_owed, _preparing, _sent, _fails, _pausedUntil) = (null, null, null, 0, default);
        _cast.Reset();
    }
}
