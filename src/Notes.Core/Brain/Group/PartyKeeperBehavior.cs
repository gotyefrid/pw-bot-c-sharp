using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;

namespace Notes.Core.Brain.Group;

/// <summary>
/// Сторож пати в режиме «Выполнение квестов» (<see cref="PartyKeeper"/>): вкладки одного окна с одним именем группы
/// (<see cref="Settings.GroupSettings"/>) собираются в пати и держат её. Хода не занимает: команда пати идёт параллельно с ходьбой
/// и боем. Пока нет имени группы или профиль не умеет — молчит. Что решил — в <see cref="GroupBoard.SetStatus"/> для страницы.
/// «Нет на связи»: запущенную вкладку группы не видно (клиент закрылся, идёт перезаход) — табло помнит с какого времени; через
/// «Группа → Ждать вылетевшего» минут один раз сообщаем в Telegram (шлёт первая запущенная на связи вкладка). Из состава не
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
        var group = c.Settings.Group.Name.Trim();
        if (group.Length == 0 || nick.Length == 0)
        {
            groups.SetStatus(nick, null);
            return false;
        }

        if (c.Runner.Capabilities.WhyNot(Capability.Party) is { } why)
        {
            c.Say("party-cannot", $"Группа «{group}»: на этом сервере пати собирать не умею — {why}");
            groups.SetStatus(nick, new GroupStatus(group, "на этом сервере пати собирать не умею", why, []));
            return false;
        }

        // Запущенная вкладка всегда в составе (окно сообщает сам; здесь — на случай, если не успело). Отметку «запущена» не трогаем:
        // «Стоп» снимает её в окне, а ход мозга может дойти сюда ещё раз
        if (!groups.Members(group).Any(t => Same(t.Nick, nick)))
            groups.Report(nick, group, true);
        groups.Seen(nick, me.Host.Wid);
        var tabs = groups.Members(group).Select(t => new KeeperMate(t.Nick, t.Started || Same(t.Nick, nick), Same(t.Nick, nick) ? me : leaders.Find(t.Nick, c.Now))).ToList();
        if (!tabs.Any(t => Same(t.Nick, nick)))
            tabs.Add(new KeeperMate(nick, true, me));
        foreach (var tab in tabs.Where(t => t.World is not null))
            groups.Seen(tab.Nick, tab.World!.Host.Wid);

        groups.Observe(group, c.Now, n => Same(n, nick) || leaders.Find(n, c.Now) is not null);
        var missing = groups.Missing(group, c.Now);
        var wait = TimeSpan.FromMinutes(c.Settings.Group.WaitMinutes);
        // Сообщает первая запущенная вкладка на связи: каждая вкладка видит одно и то же, а письмо нужно одно
        if (tabs.FirstOrDefault(t => t.Started && t.World is not null) is { } first && Same(first.Nick, nick))
            foreach (var (gone, _) in missing)
                if (groups.TakeNotice(gone, c.Now, wait))
                    c.Alarm("group-missing-" + gone, $"Группа «{group}»: {gone} не вернулся за {c.Settings.Group.WaitMinutes} мин", seconds: 1);

        if (!c.Runner.Capabilities.Has(Capability.Party))
            return false;
        // Свободный раздел лута шлём один раз, пока персонаж вне пати: вошёл в пати — в следующий раз снова
        if (me.Party.InParty)
            _memory.LootSent = false;

        PartyKeeper.Settle(me, tabs, groups);
        var decision = PartyKeeper.Decide(me, group, tabs, groups, _memory, c.Now, c.Runner.IsPending(ActionSlot.Party));
        var line = decision.Status;
        if (missing.Count > 0)
            line += "; нет на связи: " + string.Join(", ", missing.Select(m => $"{m.Nick} ({(int)m.Gone.TotalMinutes} из {c.Settings.Group.WaitMinutes} мин)"));
        groups.SetStatus(nick, new GroupStatus(group, line, decision.Warning, missing.Select(m => m.Nick).ToList()));
        if (decision.Warning is { } warning)
            c.Say("party-warning", $"Группа «{group}»: {warning}", LogLevel.Warning, seconds: 120);
        c.Say("party-status", $"Группа «{group}»: {line}", LogLevel.Debug, seconds: 30);

        if (decision.Action is not { } action || c.Send(action) != SubmitStatus.Sent)
            return false;

        c.Log.Info($"Группа «{group}»: {decision.Log}");
        _doing = decision.Status;
        PartyKeeper.Sent(decision, nick, groups, _memory, c.Now);
        return false;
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
