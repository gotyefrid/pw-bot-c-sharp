using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Develop;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Развитие персонажа: свободные очки характеристик — по выбранному сценарию (<see cref="Settings.DevelopSettings.StatBuild"/>,
/// <see cref="StatBuild.Plan"/>) одним действием <see cref="AddStatsAction"/>. Сценарий не выбран, не найден или другого класса —
/// ничего (вложенное не вынуть). Вне боя, не посреди другого дела и разговора с NPC. Не вышло — снова через <see cref="FailPause"/>.
/// Игра показывает характеристики с вещами: считаем от своих (<see cref="StatBuild.Own"/>) и вкладываем, только если свои и свободные
/// сходятся с уровнем (<see cref="StatBuild.Total"/>) — иначе бонус не тот (комплект, баф, свойство без текста) или уровень и очки
/// пришли разными пакетами и снимок между ними. И только когда уровень, очки, характеристики и надетое не менялись <see cref="Steady"/>:
/// сменённая вещь видна сразу, а характеристики с её бонусом приходят следом.
/// </summary>
public sealed class DevelopBehavior(Func<StatBuilds>? builds = null) : IBehavior
{
    private static readonly TimeSpan FailPause = TimeSpan.FromMinutes(1);
    // Сколько снимок должен держаться: вещь сменили — надетое в снимке сразу новое, а характеристики сервер присылает следом
    private static readonly TimeSpan Steady = TimeSpan.FromSeconds(3);

    private readonly Func<StatBuilds> _builds = builds ?? (() => StatBuilds.Default);
    private AddStatsAction? _sent;
    private DateTime _retryAt;
    private string? _seen;
    private DateTime _seenAt;

    public string Name => "развитие";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        var w = c.World;
        if (_sent is not null)
        {
            if (!c.Mine.Any(a => ReferenceEquals(a, _sent)))
                _sent = null;
            else
            {
                Status = "вкладываю очки";
                return true;
            }
        }
        // Уровень, очки, характеристики и надетое: сменилось что-то — ждём Steady (в любом состоянии, чтобы смена во время боя тоже считалась)
        var seen = $"{w.Host.Level}|{w.Host.StatPoints}|{w.Host.Stats}|"
            + string.Join(";", w.Equipment.Select(i => $"{i.Slot}:{i.Tid}:{i.Addons.Count}:{GearCompare.Broken(i)}"));
        if (seen != _seen)
            (_seen, _seenAt) = (seen, c.Now);
        var id = c.Settings.Develop.StatBuild;
        if (id.Length == 0 || c.Now < _retryAt || c.Now - _seenAt < Steady || w.Host.StatPoints is not { } free || free <= 0 || w.Host.Stats is not { } stats
            || c.Aggressor is not null || c.Fight.Busy || w.NpcDialogOpen == true || c.InMiddle is not null)
            return false;

        var all = _builds();
        if (all.Find(id) is not { } build)
        {
            c.Say("develop-no-build", all.Problem is { } problem ? $"Очки не вкладываю: {problem}" : $"Очки не вкладываю: сценария «{id}» нет",
                LogLevel.Warning, 3600);
            return false;
        }
        if (w.Host.Class is null)
        {
            c.Say("develop-class", "Очки не вкладываю: класс персонажа неизвестен", LogLevel.Warning, 3600);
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

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (!ReferenceEquals(outcome.Action, _sent))
            return;
        _sent = null;
        if (outcome.Status == ActionStatus.Confirmed)
            return;
        c.Say("develop-failed", $"Очки вложить не вышло: {outcome.Details}", LogLevel.Warning, 600);
        _retryAt = c.Now + FailPause;
    }

    public void Reset() => (_sent, _retryAt, _seen, Status) = (null, DateTime.MinValue, null, null);
}
