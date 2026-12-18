using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;

namespace Notes.Core.Brain.Group;

/// <summary>
/// Сторож пати (<see cref="PartyKeeper"/>): персонажи одной группы окна (<see cref="GroupBook"/>) собираются в пати и держат её в любом режиме
/// запущенного бота. Хода не занимает: команда пати идёт параллельно с ходьбой
/// и боем. Пока персонажа нет в группе или профиль не умеет — молчит (приказ «выйти из пати» исполняет и без группы). Что решил — в <see cref="GroupBoard.SetStatus"/> для страницы.
/// «Нет на связи»: запущенную вкладку группы не видно (клиент закрылся, идёт перезаход) — табло помнит с какого времени; через
/// «ждать вылетевшего» группы минут один раз сообщаем в Telegram (шлёт первая запущенная на связи вкладка). Из состава не
/// выбрасываем: вернётся — позовём.
/// </summary>
public sealed class PartyKeeperBehavior(LeaderBoard leaders, GroupBoard groups) : IBehavior
{
    private readonly KeeperMemory _memory = new();

    public string Name => "сторож пати";
    private string? _doing;
    private string? _nick;

    public string? Status => _doing;

    public bool Tick(BrainContext c)
    {
        _doing = null;
        var me = c.World;
        var nick = _nick = me.Host.Name;
        if (nick.Length == 0)
            return false;
        // «Убран из группы» — выйти из пати: группы у него уже нет, но приказ исполняется
        if (groups.HasLeaveOrder(nick, c.Now))
        {
            LeaveByOrder(c, nick);
            return false;
        }

        var group = groups.GroupOf(nick);
        if (group.Length == 0)
        {
            groups.SetStatus(nick, null);
            return false;
        }

        if (c.Runner.Capabilities.WhyNot(Capability.Party) is { } why)
        {
            c.Say("party-cannot", $"Группа {group}: на этом сервере пати собирать не умею — {why}");
            groups.SetStatus(nick, new GroupStatus(group, "на этом сервере пати собирать не умею", why, []));
            return false;
        }

        groups.Seen(nick, me.Host.Wid);
        var tabs = groups.Members(group).Select(t => new KeeperMate(t.Nick, t.Started || Same(t.Nick, nick), Same(t.Nick, nick) ? me : leaders.Find(t.Nick, c.Now))).ToList();
        foreach (var tab in tabs.Where(t => t.World is not null))
            groups.Seen(tab.Nick, tab.World!.Host.Wid);

        groups.Observe(group, c.Now, n => Same(n, nick) || leaders.Find(n, c.Now) is not null);
        var missing = groups.Missing(group, c.Now);
        var waitMinutes = groups.WaitMinutesOf(group);
        var wait = TimeSpan.FromMinutes(waitMinutes);
        // Сообщает первая запущенная вкладка на связи: каждая вкладка видит одно и то же, а письмо нужно одно
        if (tabs.FirstOrDefault(t => t.Started && t.World is not null) is { } first && Same(first.Nick, nick))
            foreach (var (gone, _) in missing)
                if (groups.TakeNotice(gone, c.Now, wait))
                    c.Alarm("group-missing-" + gone, $"Группа {group}: {gone} не вернулся за {waitMinutes} мин", seconds: 1);

        if (!c.Runner.Capabilities.Has(Capability.Party))
            return false;
        // Свободный раздел лута шлём один раз, пока персонаж вне пати: вошёл в пати — в следующий раз снова
        if (me.Party.InParty)
            _memory.LootSent = false;

        PartyKeeper.Settle(me, tabs, groups);
        var decision = PartyKeeper.Decide(me, group, tabs, groups, _memory, c.Now, c.Runner.IsPending(ActionSlot.Party),
            c.Runner.Capabilities.Has(Capability.PartyLeader));
        var line = decision.Status;
        if (missing.Count > 0)
            line += "; нет на связи: " + string.Join(", ", missing.Select(m => $"{m.Nick} ({(int)m.Gone.TotalMinutes} из {waitMinutes} мин)"));
        groups.SetStatus(nick, new GroupStatus(group, line, decision.Warning, missing.Select(m => m.Nick).ToList()));
        if (decision.Warning is { } warning)
            c.Say("party-warning", $"Группа {group}: {warning}", LogLevel.Warning, seconds: 120);
        c.Say("party-status", $"Группа {group}: {line}", LogLevel.Debug, seconds: 30);

        if (decision.Action is not { } action || c.Send(action) != SubmitStatus.Sent)
            return false;

        c.Log.Info($"Группа {group}: {decision.Log}");
        _doing = decision.Status;
        PartyKeeper.Sent(decision, nick, groups, _memory, c.Now);
        return false;
    }

    // Приказ окна «выйти из пати» (убрали из группы или распустили): уже вне пати или сервер не умеет — приказ снимаем, иначе шлём
    private void LeaveByOrder(BrainContext c, string nick)
    {
        if (!c.World.Party.InParty || !c.Runner.Capabilities.Has(Capability.Party))
        {
            groups.ClearLeaveOrder(nick);
            return;
        }

        if (c.Send(new PartyLeaveAction()) != SubmitStatus.Sent)
            return;
        groups.ClearLeaveOrder(nick);
        _doing = "выхожу из пати: убран из группы";
        c.Log.Info("Убран из группы — выхожу из пати");
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    // Стоп или новый запуск: на странице не должно висеть последнее решение прошлого запуска
    public void Reset()
    {
        _doing = null;
        if (_nick is { } nick)
            groups.SetStatus(nick, null);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
