using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>
/// Сколько очков и куда вложить сейчас по выбранной раскладке — один расчёт у бота (<see cref="DevelopBehavior"/>) и у кнопки
/// «Вложить сейчас» (<see cref="StatSpend"/>). Галочку «Вкладывать очки сам» не спрашивает.
/// </summary>
public sealed record StatStep
{
    /// <summary>Что вложить; null — нечего или нельзя, почему — <see cref="Note"/>.</summary>
    public HostStats? Add { get; private init; }
    /// <summary>« — под вещи: сила до 20…», « — своя раскачка».</summary>
    public string Why { get; private init; } = "";
    public DevelopNote? Note { get; private init; }
    /// <summary>Мешает то, что само не пройдёт: ключ и причина для лога; null — просто ждём.</summary>
    public (string Key, string Why)? Refused { get; private init; }
    /// <summary>Все цели своей раскачки пройдены; null — до целей не дошло или раскачка не своя.</summary>
    public bool? PlanDone { get; private init; }

    public const string PlanDoneText = "Своя раскачка: все цели пройдены — очки больше не вкладываю";

    public static DevelopNote Wait(string why) => new($"Не вкладываю: {why}", DevelopNoteKind.Waiting);

    private static StatStep Not(DevelopNote note) => new() { Note = note };

    private static StatStep Refuse(string key, string why)
        => new() { Note = new DevelopNote($"Не вкладываю: {why}", DevelopNoteKind.Problem), Refused = (key, why) };

    /// <summary>Очков нет или характеристики ещё не прочитаны; null — считать можно.</summary>
    public static DevelopNote? Unready(WorldState w)
        => w.Host.StatPoints is not > 0 ? new DevelopNote("Свободных очков нет", DevelopNoteKind.Idle)
            : w.Host.Stats is null ? Wait("характеристики персонажа ещё не прочитаны") : null;

    /// <summary>Не время вкладывать — одно правило у бота и кнопки; null — можно.</summary>
    /// <param name="busy">Чем занят бот; null — свободен.</param>
    public static DevelopNote? Busy(WorldState w, bool fight, string? busy = null)
        => fight ? Wait("бой — вложу, когда закончится")
            : w.NpcDialogOpen == true ? Wait("открыт разговор с NPC")
            : busy is not null ? Wait($"бот занят: {busy}") : null;

    /// <param name="addons">Свойства вещи текстом; null — каталог ещё не загружен.</param>
    /// <param name="gear">Справочник вещей для «Фулл-кон»; спрашиваем, только когда нужен.</param>
    /// <param name="server">Сервер — сверить начало своей раскачки; null — не сверяем (<see cref="StatPlan.StartOf"/>).</param>
    public static StatStep Of(DevelopSettings develop, WorldState w, Func<InventoryItem, IEnumerable<string>>? addons,
        Func<IReadOnlyList<GearInfo>?> gear, RewardGearData? classGear, string? server = null)
    {
        if (Unready(w) is { } unready)
            return Not(unready);
        var (level, free) = (w.Host.Level, w.Host.StatPoints!.Value);
        if (w.Host.Class is null && !develop.OwnPlan)
            return Refuse("develop-class", "класс персонажа неизвестен");
        var own = StatBuild.Own(w.Host.Stats!, w.Equipment, addons);
        if (own is null || own.Vitality + own.Energy + own.Strength + own.Agility + free != StatBuild.Total(level))
        {
            return Refuse("develop-sum", own is null
                ? "свойства надетых вещей не прочитать"
                : $"характеристики без вещей ({own.Strength}/{own.Agility}/{own.Vitality}/{own.Energy}) и {free} свободных"
                  + $" не сходятся с уровнем {level} (должно быть {StatBuild.Total(level)})");
        }
        if (develop.OwnPlan)
            return Planned(develop, new StatNow(level, own, free, w.Host.Name), server);
        var floor = StatFloor.For(gear(), w.Host.Class!.Value, classGear);
        if (floor.Stats(level) is not { } need)
            return Refuse("develop-gear", StatSheet.GearUnknown);
        var add = StatBuild.Plan(own, free, need);
        return new StatStep { Add = add, Why = DevelopBehavior.GearNote(floor, level, add) };
    }

    // «Своя раскачка»: до прямой к целям игрока, остальное ждёт следующих уровней
    private static StatStep Planned(DevelopSettings develop, StatNow now, string? server)
    {
        var start = StatPlan.StartOf(develop, develop.StatGoals, now, server);
        var plan = new StatPlan(develop.StatGoals, start, now);
        if (plan.Problem is { } problem)
            return Refuse("develop-plan", problem);
        if (start is null)
            return Not(Wait("запоминаю, с чего начать свою раскачку"));
        if (plan.Done)
            return Not(new DevelopNote(PlanDoneText, DevelopNoteKind.Idle)) with { PlanDone = true };
        var add = plan.Add;
        return (StatBuild.Text(add).Length == 0 ? Not(new DevelopNote(
                $"Сейчас вкладывать нечего: по своей раскачке для {now.Level}-го уровня всё вложено, свободные ({now.Free}) ждут следующих. {plan.Next}",
                DevelopNoteKind.Waiting))
            : new StatStep { Add = add, Why = " — своя раскачка" }) with { PlanDone = false };
    }
}

/// <summary>
/// Уровень, очки, характеристики и надетое не менялись <see cref="Time"/>: вещь сменили — надетое в снимке сразу новое, а
/// характеристики сервер присылает следом, и расчёт между ними неверный.
/// </summary>
public sealed class StatSteady
{
    public static readonly TimeSpan Time = TimeSpan.FromSeconds(3);

    private string? _seen;
    private DateTime _at;

    /// <summary>Каждый снимок.</summary>
    public void Look(WorldState w)
    {
        var seen = $"{w.Host.Name}|{w.Host.Level}|{w.Host.StatPoints}|{w.Host.Stats}|"
            + string.Join(";", w.Equipment.Select(i => $"{i.Slot}:{i.Tid}:{i.Addons.Count}:{GearCompare.Broken(i)}"));
        if (seen != _seen)
            (_seen, _at) = (seen, w.Time);
    }

    /// <summary>Чего ждём; null — устоялось.</summary>
    public DevelopNote? Wait(DateTime now) => _seen is not null && now - _at >= Time ? null
        : StatStep.Wait($"жду, пока характеристики устоятся ({Time.TotalSeconds:0} с после смены вещей, уровня или очков)");

    /// <summary>Считать время заново.</summary>
    public void Reset() => _seen = null;
}
