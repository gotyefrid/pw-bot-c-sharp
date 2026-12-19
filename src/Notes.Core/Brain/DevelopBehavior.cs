using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Develop;
using Notes.Core.Logging;

namespace Notes.Core.Brain;

/// <summary>
/// Развитие персонажа: свободные очки характеристик — по выбранному сценарию (<see cref="Settings.DevelopSettings.StatBuild"/>,
/// <see cref="StatBuild.Plan"/>) одним действием <see cref="AddStatsAction"/>. Сценарий не выбран, не найден или другого класса —
/// ничего (вложенное не вынуть). Вне боя, не посреди другого дела и разговора с NPC. Не вышло — снова через <see cref="FailPause"/>.
/// </summary>
public sealed class DevelopBehavior(Func<StatBuilds>? builds = null) : IBehavior
{
    private static readonly TimeSpan FailPause = TimeSpan.FromMinutes(1);

    private readonly Func<StatBuilds> _builds = builds ?? (() => StatBuilds.Default);
    private AddStatsAction? _sent;
    private DateTime _retryAt;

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
        var id = c.Settings.Develop.StatBuild;
        if (id.Length == 0 || c.Now < _retryAt || w.Host.StatPoints is not { } free || free <= 0 || w.Host.Stats is not { } stats
            || c.Aggressor is not null || c.Fight.Busy || w.NpcDialogOpen == true || c.InMiddle is not null)
            return false;

        var all = _builds();
        if (all.Find(id) is not { } build)
        {
            c.Say("develop-no-build", all.Problem is { } problem ? $"Очки не вкладываю: {problem}" : $"Очки не вкладываю: сценария «{id}» нет",
                LogLevel.Warning, 3600);
            return false;
        }
        if (w.Host.Class != build.Class)
        {
            c.Say("develop-class", $"Очки не вкладываю: сценарий «{build.Name}» для другого класса", LogLevel.Warning, 3600);
            return false;
        }
        var add = build.Plan(w.Host.Level, stats, free);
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

    public void Reset() => (_sent, _retryAt, Status) = (null, DateTime.MinValue, null);
}
