using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Develop;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Развитие персонажа: свободные очки характеристик, если включено <see cref="Settings.DevelopSettings.AutoStats"/>, — по выбранному
/// сценарию (<see cref="Settings.DevelopSettings.StatBuild"/>), не выбран — по стандартному сценарию класса (<see cref="StatBuilds.Standard"/>),
/// <see cref="StatBuild.Plan"/>, одним действием <see cref="AddStatsAction"/>. Галочка выключена, сценарий не найден или другого класса —
/// ничего (вложенное не вынуть). Вне боя, не посреди другого дела и разговора с NPC. Не вышло — снова через <see cref="FailPause"/>.
/// Игра показывает характеристики с вещами: считаем от своих (<see cref="StatBuild.Own"/>) и вкладываем, только если свои и свободные
/// сходятся с уровнем (<see cref="StatBuild.Total"/>) — иначе бонус не тот (комплект, баф, свойство без текста) или уровень и очки
/// пришли разными пакетами и снимок между ними. И только когда уровень, очки, характеристики и надетое не менялись <see cref="Steady"/>:
/// сменённая вещь видна сразу, а характеристики с её бонусом приходят следом.
/// <para>
/// Скиллы — по сценарию <see cref="Settings.DevelopSettings.SkillBuild"/> раз в <see cref="SkillsEvery"/>: какой учить —
/// <see cref="NextSkill"/> (требования — из клиента, <see cref="BrainContext.SkillNeed"/>); открыть окно «Умения» (на 1.4.6 без
/// него «Служба недоступна»), выучить, закрыть (открытое окно мешает разговорам с NPC). Сервер отказал — этот скилл до нового уровня
/// перса не пробуем. Банки важнее: пока банок меньше «держать» (<see cref="PotionStockBehavior.Needs"/>), скиллы не учим — цену банки
/// бот не читает (5г), так деньги сначала уходят на банки. Выше наибольшего уровня скилла не учим. Окно не закрылось за
/// <see cref="CloseTries"/> попытки — скиллы не учим до нового уровня (иначе вечное «учу скилл» и задания стоят). «Стоп» посреди
/// учёбы — окно закрывается.
/// </para>
/// </summary>
public sealed class DevelopBehavior(Func<StatBuilds>? builds = null, Func<SkillBuilds>? skillBuilds = null) : IBehavior, IMultiStepBehavior
{
    /// <summary>Что учить: уровень <see cref="Level"/> скилла строки <see cref="Goal"/>; <see cref="Saving"/> — не хватает духа или денег (копим).</summary>
    public sealed record SkillStep(SkillGoal Goal, int Level, SkillNeed? Need, string? Saving);

    private enum Stage { Open, Learn, Close }

    private static readonly TimeSpan SkillsEvery = TimeSpan.FromSeconds(10);
    // Окно «Умения» показывается сразу, а ответ сервера на разговор с «учителем умений» — следом
    private static readonly TimeSpan OpenPause = TimeSpan.FromMilliseconds(300);
    private const int CloseTries = 3;
    private static readonly TimeSpan FailPause = TimeSpan.FromMinutes(1);
    // Сколько снимок должен держаться: вещь сменили — надетое в снимке сразу новое, а характеристики сервер присылает следом
    private static readonly TimeSpan Steady = TimeSpan.FromSeconds(3);

    private readonly Func<StatBuilds> _builds = builds ?? (() => StatBuilds.Default);
    private readonly Func<SkillBuilds> _skillBuilds = skillBuilds ?? (() => SkillBuilds.Default);
    private GameAction? _sent;
    private SkillStep? _learn;
    private Stage _stage;
    private DateTime _learnAt, _skillsAt;
    private string? _saving;
    private int _closeTries;
    // Окно «Умения» не закрылось: уровень перса тогда — до нового скиллы не учим
    private int? _offLevel;
    // Для «Стоп»: Reset без хода — закрыть окно через последний ход
    private BrainContext? _c;
    // Сервер не дал выучить: скилл → уровень перса тогда
    private readonly Dictionary<int, int> _refused = [];
    private DateTime _retryAt;
    private string? _seen;
    private DateTime _seenAt;

    public string Name => "развитие";
    public string? Status { get; private set; }
    public string? InMiddle => _learn is not null ? "учу скилл" : null;

    public bool Tick(BrainContext c)
    {
        _c = c;
        Status = null;
        var w = c.World;
        if (_sent is not null)
        {
            if (!c.Mine.Any(a => ReferenceEquals(a, _sent)))
                _sent = null;
            else
            {
                Status = _learn is { } learning ? $"учу «{learning.Goal.Name}» до {learning.Level}" : "вкладываю очки";
                return true;
            }
        }
        if (_learn is { } step)
            return Learning(c, step);
        // Уровень, очки, характеристики и надетое: сменилось что-то — ждём Steady (в любом состоянии, чтобы смена во время боя тоже считалась)
        var seen = $"{w.Host.Level}|{w.Host.StatPoints}|{w.Host.Stats}|"
            + string.Join(";", w.Equipment.Select(i => $"{i.Slot}:{i.Tid}:{i.Addons.Count}:{GearCompare.Broken(i)}"));
        if (seen != _seen)
            (_seen, _seenAt) = (seen, c.Now);
        if (Points(c) || Skills(c))
            return true;
        Status = _saving;
        return false;
    }

    private bool Points(BrainContext c)
    {
        var w = c.World;
        if (!c.Settings.Develop.AutoStats || c.Now < _retryAt || c.Now - _seenAt < Steady || w.Host.StatPoints is not { } free || free <= 0 || w.Host.Stats is not { } stats
            || c.Aggressor is not null || c.Fight.Busy || w.NpcDialogOpen == true || c.InMiddle is not null)
            return false;

        var all = _builds();
        var id = c.Settings.Develop.StatBuild;
        var chosen = id.Length > 0 ? all.Find(id) : null;
        if (id.Length > 0 && chosen is null)
        {
            c.Say("develop-no-build", all.Problem is { } problem ? $"Очки не вкладываю: {problem}" : $"Очки не вкладываю: сценария «{id}» нет",
                LogLevel.Warning, 3600);
            return false;
        }
        if (w.Host.Class is not { } cls)
        {
            c.Say("develop-class", "Очки не вкладываю: класс персонажа неизвестен", LogLevel.Warning, 3600);
            return false;
        }
        if ((chosen ?? all.Standard(cls)) is not { } build)
        {
            c.Say("develop-no-build", all.Problem is { } problem ? $"Очки не вкладываю: {problem}" : "Очки не вкладываю: стандартного сценария класса нет",
                LogLevel.Warning, 3600);
            return false;
        }
        if (w.Host.Class != build.Class)
        {
            c.Say("develop-class", $"Очки не вкладываю: сценарий «{build.Name}» для другого класса", LogLevel.Warning, 3600);
            return false;
        }
        var own = StatBuild.Own(stats, w.Equipment, c.Catalog?.Invoke()?.Addons);
        if (own is null || own.Vitality + own.Energy + own.Strength + own.Agility + free != StatBuild.Total(w.Host.Level))
        {
            c.Say("develop-sum", own is null
                ? "Очки не вкладываю: свойства надетых вещей не прочитать"
                : $"Очки не вкладываю: характеристики без вещей ({own.Strength}/{own.Agility}/{own.Vitality}/{own.Energy}) и {free} свободных"
                  + $" не сходятся с уровнем {w.Host.Level} (должно быть {StatBuild.Total(w.Host.Level)})", LogLevel.Warning, 3600);
            return false;
        }
        var add = build.Plan(w.Host.Level, own, free);
        if (add.Vitality + add.Energy + add.Strength + add.Agility == 0)
            return false;
        var action = new AddStatsAction(add.Vitality, add.Energy, add.Strength, add.Agility);
        if (c.Send(action) != SubmitStatus.Sent)
            return false;
        _sent = action;
        c.Log.Info($"Вкладываю очки по сценарию «{build.Name}»: {StatBuild.Text(add)}");
        Status = $"вкладываю очки: {StatBuild.Text(add)}";
        return true;
    }

    private bool Skills(BrainContext c)
    {
        var w = c.World;
        var id = c.Settings.Develop.SkillBuild;
        if (id.Length == 0)
            _saving = null;
        if (id.Length == 0 || c.Now < _skillsAt || c.Aggressor is not null || c.Fight.Busy || w.NpcDialogOpen == true || c.InMiddle is not null)
            return false;
        _skillsAt = c.Now + SkillsEvery;
        var all = _skillBuilds();
        if (all.Find(id) is not { } build)
        {
            c.Say("develop-no-skills", all.Problem is { } problem ? $"Скиллы не учу: {problem}" : $"Скиллы не учу: сценария «{id}» нет",
                LogLevel.Warning, 3600);
            return false;
        }
        if (w.Host.Class != build.Class)
        {
            c.Say("develop-skills-class", w.Host.Class is null ? "Скиллы не учу: класс персонажа неизвестен"
                : $"Скиллы не учу: сценарий «{build.Name}» для другого класса", LogLevel.Warning, 3600);
            return false;
        }
        if (_offLevel == w.Host.Level)
            return false;
        if (PotionStockBehavior.Needs(w, c.Settings.Potions).Count > 0)
        {
            _saving = "скиллы — после банок: их меньше, чем «держать»";
            return false;
        }
        foreach (var goal in build.Skills)
            if (c.SkillNeed?.Invoke(goal.Skill, 1)?.MaxLevel is { } max && goal.UpTo > max)
                c.Say($"develop-max-{goal.Skill}", $"Скиллы: «{goal.Name}» в сценарии до {goal.UpTo}, а у скилла наибольший уровень {max} — учу до {max}",
                    LogLevel.Info, 3600);
        var step = NextSkill(build, w, c.SkillNeed, skill => _refused.TryGetValue(skill, out var level) && level == w.Host.Level);
        _saving = step?.Saving;
        if (step is null)
            return false;
        if (step.Saving is { } saving)
        {
            c.Say($"develop-saving-{step.Goal.Skill}-{step.Level}", $"Скиллы: {saving}", LogLevel.Info, 3600);
            return false;
        }
        c.Log.Info($"Учу «{step.Goal.Name}» до {step.Level}");
        (_learn, _stage, _closeTries) = (step, Stage.Open, 0);
        return Learning(c, step);
    }

    /// <summary>
    /// Какой скилл сценария учить: сверху вниз; уже на upTo или перс младше fromLevel — дальше; мал уровень перса, нет книги в сумке
    /// или сервер отказал (<paramref name="refused"/>) — дальше; мало духа или денег — копим на этот (ниже не идём, иначе младшие
    /// съедят дух старшего). Требований не знаем — учим попыткой. null — учить нечего.
    /// </summary>
    public static SkillStep? NextSkill(SkillBuild build, WorldState w, Func<int, int, SkillNeed?>? need, Func<int, bool> refused)
    {
        foreach (var goal in build.Skills)
        {
            var level = (w.LearnedSkill(goal.Skill)?.Level ?? 0) + 1;
            if (level > goal.UpTo || w.Host.Level < goal.FromLevel || refused(goal.Skill))
                continue;
            var n = need?.Invoke(goal.Skill, level);
            if (n?.MaxLevel is { } max && level > max)
                continue;
            if (n?.Level > w.Host.Level || n?.Book is > 0 and var book && w.Inventory.All(i => i.Tid != (uint)book))
                continue;
            var lack = new List<string>();
            if (n?.Spirit is > 0 and var spirit && w.Host.Spirit is { } has && has < spirit)
                lack.Add($"дух {has} из {spirit}");
            if (n?.Money is > 0 and var money && w.Host.Money is { } purse && purse < money)
                lack.Add($"деньги {purse} из {money}");
            return new SkillStep(goal, level, n, lack.Count > 0 ? $"коплю на «{goal.Name}» до {level}: {string.Join(", ", lack)}" : null);
        }
        return null;
    }

    // Окно «Умения» открыть (нет на сервере или уже открыто — сразу учить), выучить, закрыть; напали до учёбы — сразу закрыть
    private bool Learning(BrainContext c, SkillStep step)
    {
        var w = c.World;
        Status = $"учу «{step.Goal.Name}» до {step.Level}";
        if (_stage != Stage.Close && c.Aggressor is not null)
        {
            c.Log.Info($"Напали — «{step.Goal.Name}» выучу позже");
            _stage = Stage.Close;
        }
        switch (_stage)
        {
            case Stage.Open when w.SkillDialogOpen == false:
                return Send(c, new OpenSkillDialogAction());
            case Stage.Open:
                (_stage, _learnAt) = (Stage.Learn, c.Now);
                return Learning(c, step);
            case Stage.Learn:
                return c.Now < _learnAt || Send(c, new LearnSkillAction(step.Goal.Skill));
            default:
                if (w.SkillDialogOpen == true && _closeTries >= CloseTries)
                {
                    c.Log.Warning($"Окно «Умения» не закрылось за {CloseTries} попытки — скиллы не учу до нового уровня персонажа");
                    (_offLevel, _learn, Status) = (w.Host.Level, null, null);
                    return false;
                }
                if (w.SkillDialogOpen == true)
                {
                    if (!Send(c, new CloseSkillDialogAction()))
                        return false;
                    _closeTries++;
                    return true;
                }
                _learn = null;
                Status = null;
                return false;
        }
    }

    // Не ушло (место действия занято) — ход не держим, попробуем на следующем
    private bool Send(BrainContext c, GameAction action)
    {
        if (c.Send(action) != SubmitStatus.Sent)
            return false;
        _sent = action;
        return true;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (!ReferenceEquals(outcome.Action, _sent))
            return;
        _sent = null;
        var ok = outcome.Status == ActionStatus.Confirmed;
        switch (outcome.Action)
        {
            case AddStatsAction when !ok:
                c.Say("develop-failed", $"Очки вложить не вышло: {outcome.Details}", LogLevel.Warning, 600);
                _retryAt = c.Now + FailPause;
                break;
            case OpenSkillDialogAction when _learn is { } step:
                if (ok)
                    (_stage, _learnAt) = (Stage.Learn, c.Now + OpenPause);
                else
                {
                    c.Say("develop-skill-window", $"Окно «Умения» не открылось ({outcome.Details}) — «{step.Goal.Name}» позже", LogLevel.Warning, 600);
                    (_learn, _skillsAt) = (null, c.Now + FailPause);
                }
                break;
            case LearnSkillAction when _learn is { } step:
                if (ok)
                    c.Log.Info($"Выучил «{step.Goal.Name}» до {step.Level}{Spent(step.Need)}");
                else
                {
                    _refused[step.Goal.Skill] = c.World.Host.Level;
                    c.Log.Warning($"Сервер не дал выучить «{step.Goal.Name}» до {step.Level} ({outcome.Details}) — до нового уровня не пробую");
                }
                _stage = Stage.Close;
                // Следующий скилл — сразу, а не через SkillsEvery
                _skillsAt = c.Now;
                break;
        }
    }

    private static string Spent(SkillNeed? need)
        => string.Join(", ", new[] { ("дух", need?.Spirit), ("деньги", need?.Money) }.Where(p => p.Item2 > 0).Select(p => $"{p.Item1} −{p.Item2}"))
            is { Length: > 0 } text ? ": " + text : "";

    public void Reset()
    {
        // «Стоп» посреди учёбы: открытое окно держит разговор с «учителем умений» — со следующего «Старт» NPC не говорили бы
        // Хода нет — отправить от себя напрямую исполнителю и не ждать итога (мозг больше не ходит)
        if (_learn is not null && _c is { World.SkillDialogOpen: true } c)
        {
            var close = new CloseSkillDialogAction();
            if (c.Executor.Submit(this, close, c.World).Sent)
                c.Executor.Forget(close);
        }
        (_sent, _retryAt, _seen, _learn, _saving, _skillsAt, _offLevel, Status) = (null, DateTime.MinValue, null, null, null, DateTime.MinValue, null, null);
        _refused.Clear();
    }
}
