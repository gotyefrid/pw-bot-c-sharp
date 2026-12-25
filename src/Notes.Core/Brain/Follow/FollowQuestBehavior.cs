using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain.Follow;

/// <summary>
/// «Следовать», задания: повторяет за главным взятие и сдачу по его журналу (журнал главного — с табло, <see cref="LeaderBoard"/>).
/// Взять — в журнале главного задание, которого нет у нас, игра разрешает его взять (та же проверка, что у окна «Доступные»), и
/// NPC, который его даёт, виден рядом (<see cref="NpcRange"/>): главный только что взял его у этого NPC, мы идём следом. Задания,
/// которые выдаёт сама игра (следующее подзадание), не берём — придут сами; «выполнить одно из подзаданий» само не берём — берём
/// подзадание. Игра пока не даёт (не сдано предыдущее) — проверяем снова через <see cref="Recheck"/>. Сдать — у главного в журнале
/// нет ни этого задания, ни его цепочки (прошёл её; номера подзаданий у нас бывают разные), у нас оно выполнено, и NPC, который
/// принимает, виден рядом. Не выполнено — добиваем мобов цели, которых видно
/// рядом (заявка бою, <see cref="FightState.Orders"/>), сами за ними далеко не ходим. Награда на выбор — та же, что взял главный
/// (табло узнаёт её по его сумке, <see cref="LeaderBoard.RewardChoice"/>); не узнали за <see cref="LeaderBoard.RewardWait"/> —
/// не гадаем: задание не сдаём, пишем в лог, сдать — руками. «Награда как у главного» выключена — награду выбираем по своему классу
/// тем же выбором, что одиночка (<see cref="QuestRewards"/>, вещи — из <paramref name="guide"/>; нет его — первая). NPC не дал или не принял <see cref="NpcDeal.Tries"/>
/// раза — задание пропускаем на <see cref="DealRetry"/>, бота не останавливаем. Пропуски взятия и сдачи — отдельные: «пока не
/// беру» (игра выдаст сама) не держит сдачу того же задания.
/// Не вышло взять или сдать то, что главный только что взял или сдал, — сразу пишем главному в личку («Не могу сдать «Х»: не
/// выполнено»), по разу на задание: главный улетает от NPC и должен знать, что кто-то не успел. О заданиях, которые были у
/// главного (или прошли) ещё до первого чтения журналов, не пишем — это не его свежие действия.
/// </summary>
public sealed class FollowQuestBehavior(LeaderBoard board, QuestGuide? guide = null) : IBehavior, IWatchingBehavior
{
    /// <summary>NPC дальше этого не идём: главный брал или сдавал рядом с нами.</summary>
    public const float NpcRange = 60f;

    // Мобов цели своего задания ищем не дальше
    private const float HuntRange = 40f;

    // Не берём до этого времени: игра пока не даёт (не сдано предыдущее), NPC отказал, не знаем, кто даёт
    private readonly Dictionary<int, DateTime> _skipTake = [];
    // Не сдаём до этого времени: NPC не принял, не узнали награду
    private readonly Dictionary<int, DateTime> _skipHand = [];
    // Когда увидели задание в журнале главного впервые
    private readonly Dictionary<int, DateTime> _leaderGot = [];
    // Первое чтение журналов: что было у главного до него — не его свежие действия, о них главному не пишем
    private DateTime _firstRead;
    // О чём уже написали главному («take 1951», «hand 1951»); вышло — снимаем
    private readonly HashSet<string> _told = [];
    // Когда заметили, что главный сдал задание
    private readonly Dictionary<int, DateTime> _leaderHanded = [];
    // Задания, которые видели в журнале главного: пропало оттуда — он его сдал (подзадание цепочки — тоже)
    private readonly HashSet<int> _leaderHad = [];
    // Choice: ждём, какую награду выбрал главный
    private bool _waitingReward;
    private NpcDeal? _deal;
    private bool _dealTakes;
    // Кого просили убить ради своего задания
    private uint _hunted;
    // На этом ходу попросили бой (поставили заявку): нет — заявку снимаем (задание выполнено или сдано, главного нет, режим выключен)
    private bool _asked;

    public string Name => "задания за главным";
    public string? Status { get; private set; }

    public bool Tick(BrainContext c)
    {
        Status = null;
        _asked = false;
        var busy = Step(c);
        if (!_asked)
            c.Fight.Orders.Withdraw(this);
        if (_hunted != 0 && c.Fight.Orders.Of(this)?.Wid != _hunted)
            _hunted = 0;
        return busy;
    }

    // Пока бой держит ход, Tick не зовут — а просьба должна кончиться сразу, как просить стало нечего (задание выполнено, моб цели убит
    // другим, главный пропал, режим выключили): иначе бой добьёт моба, которого уже не нужно бить. Так же смотрит ассист
    public void Observe(BrainContext c, IBehavior? acted)
    {
        if (c.Fight.Orders.Of(this) is not { } order || Wanted(c, order))
            return;
        c.Fight.Orders.Withdraw(this);
        _hunted = 0;
    }

    // Заявка ещё нужна: «Следовать» с заданиями, главный есть, моб жив и всё ещё цель неоконченного «убить»
    private bool Wanted(BrainContext c, FightOrder order)
        => c.Settings.Follow.Quests && Leader.Of(c, board) is not null && c.World.Quests is { } mine
           && c.World.Mobs.FirstOrDefault(m => m.Wid == order.Wid && !m.IsDead) is { } mob
           && mine.Any(q => q.Goal == QuestGoals.Kill && q.Monsters.Any(t => t.Tid == mob.Tid && !QuestBehavior.Enough(c.World, q, t)));

    private bool Step(BrainContext c)
    {
        if (!c.Settings.Follow.Quests || Leader.Of(c, board) is not { } leader)
        {
            _deal = null;
            return false;
        }

        c.Executor.Control.Requests.Quests = true;
        board.WantQuests(leader.Host.Name, c.Now);
        if (c.World.Quests is not { } mine || leader.Quests is not { } theirs)
        {
            Status = "задания: читаю журналы";
            return false;
        }

        if (_firstRead == default)
            _firstRead = c.Now;
        _leaderHad.UnionWith(theirs.Select(q => q.Id));
        foreach (var quest in theirs)
            if (!_leaderGot.ContainsKey(quest.Id))
                _leaderGot[quest.Id] = c.Now;

        if (c.Runner.IsPending(ActionSlot.Bank))
        {
            Status = "задания: жду ответа NPC";
            return true;
        }

        if (_deal is { } deal)
            return Continue(c, leader.Host.Name, deal);

        // Главный прошёл — сдаём и мы (выполненное), не выполненное — добиваем мобов рядом. «Прошёл» — задание было у него в журнале и
        // пропало (подзадание цепочки, а дальше по ней — следующее), или у него нет ни задания, ни его цепочки: номера подзаданий у
        // главного и у нас бывают разные, а сдать он мог быстрее, чем мы увидели
        foreach (var quest in mine.Where(q => Passed(q, mine, theirs, _leaderHad) && !Skipped(c, _skipHand, q.Id)))
        {
            if (quest.AwardNpc == 0)
                continue;
            if (!_leaderHanded.ContainsKey(quest.Id))
                _leaderHanded[quest.Id] = c.Now;
            var fresh = _leaderHanded[quest.Id] > _firstRead;
            if (Done(c.World, quest))
            {
                // Ждём, какую награду выбрал главный, — стоим у NPC
                if (Choice(c, leader.Host.Name, quest) is not { } choice)
                {
                    if (_waitingReward)
                        return true;
                    if (fresh && Skipped(c, _skipHand, quest.Id))
                        Tell(c, leader.Host.Name, $"hand {quest.Id}", $"Не могу сдать «{quest.Name}»: не знаю, какую награду ты выбрал");
                    continue;
                }
                if (Npc(c.World, quest.AwardNpc) is { } npc)
                    return Begin(c, NpcDeal.Task(npc.Tid, quest.Id, accept: false,
                        choice > 0 || quest.RewardChoices is { Count: > 1 } ? $"сдать «{quest.Name}», награда {choice + 1}" : $"сдать «{quest.Name}»", choice), takes: false);
                Status = $"задания: сдать «{quest.Name}» — не вижу NPC рядом";
                if (fresh)
                    Tell(c, leader.Host.Name, $"hand {quest.Id}", $"Не могу сдать «{quest.Name}»: не вижу NPC");
                continue;
            }
            if (fresh)
                Tell(c, leader.Host.Name, $"hand {quest.Id}", $"Не могу сдать «{quest.Name}»: не выполнено{Progress(c.World, quest)}");
            if (Hunt(c, quest))
                return false;
        }

        // Главный взял — берём и мы
        foreach (var quest in theirs.Where(t => mine.All(q => q.Id != t.Id) && !Skipped(c, _skipTake, t.Id)))
        {
            var fresh = _leaderGot[quest.Id] > _firstRead;
            // «Выполнить одно из подзаданий»: само не берётся — берём подзадание, как главный (оно тоже в его журнале)
            if (ChooseOne(c.World, quest.Id))
                continue;

            var giver = Giver(c.World, quest.Id);
            if (giver == 0)
            {
                c.Log.Debug($"Задания: «{quest.Name}» у главного — его выдаёт игра или не знаю кто; не беру сам");
                Skip(c, _skipTake, quest.Id, Recheck);
                continue;
            }

            // Подзадание «одно из»: можно ли взять, игра решает по родителю
            if (c.Executor.Control.Calls.QuestChecks([quest.ParentId != 0 ? quest.ParentId : quest.Id]) is { Ok: true, Values: { Count: 1 } codes } && codes[0] != 0)
            {
                c.Say($"follow-take-{quest.Id}", $"Задания: «{quest.Name}» у главного, а мне игра его пока не даёт (код {codes[0]}) — "
                                                 + "проверяю снова (не сдано предыдущее?)", seconds: 300);
                if (fresh)
                    Tell(c, leader.Host.Name, $"take {quest.Id}", $"Не могу взять «{quest.Name}»: игра не даёт (код {codes[0]})");
                Skip(c, _skipTake, quest.Id, Recheck);
                continue;
            }

            if (Npc(c.World, giver) is { } npc)
                return Begin(c, NpcDeal.Task(npc.Tid, quest.Id, accept: true, $"взять «{quest.Name}»"), takes: true);
            Status = $"задания: взять «{quest.Name}» — не вижу NPC рядом";
            if (fresh)
                Tell(c, leader.Host.Name, $"take {quest.Id}", $"Не могу взять «{quest.Name}»: не вижу NPC");
        }

        // Всё, что главный взял, у нас тоже есть; всё, что он сдал, мы сдали — снова писать можно
        _told.RemoveWhere(key => key.StartsWith("take ", StringComparison.Ordinal) ? mine.Any(q => $"take {q.Id}" == key)
            : mine.All(q => $"hand {q.Id}" != key));

        return false;
    }

    private bool Begin(BrainContext c, NpcDeal deal, bool takes)
    {
        c.Log.Info($"Задания за главным: {deal.What}");
        _deal = deal;
        _dealTakes = takes;
        return Continue(c, Leader.Of(c, board)?.Host.Name, deal);
    }

    private bool Continue(BrainContext c, string? leader, NpcDeal deal)
    {
        var step = deal.Tick(c);
        Status = $"задания: {deal.What}";
        var key = $"{(_dealTakes ? "take" : "hand")} {deal.Key}";
        switch (step)
        {
            case DealStep.Going:
                // NPC отказал в первый раз — пишем сразу, сделка пробует ещё
                if (deal.Refusals > 0 && leader is not null)
                    Tell(c, leader, key, $"Не могу {deal.What}: {deal.LastRefusal}");
                return true;
            case DealStep.Done:
                _deal = null;
                return true;
            default:
                c.Log.Warning($"Задания за главным: {deal.What} — не вышло ({deal.Failed}), пробую снова через {DealRetry.TotalSeconds:0} с");
                if (leader is not null)
                    Tell(c, leader, key, $"Не могу {deal.What}: {deal.Failed}");
                Skip(c, _dealTakes ? _skipTake : _skipHand, deal.Key, DealRetry);
                _deal = null;
                return true;
        }
    }

    // Написать главному в личку, по разу на задание (снимается, когда вышло). Не ушло (чат занят) — попробуем на следующем ходу
    private void Tell(BrainContext c, string leader, string key, string text)
    {
        if (_told.Contains(key))
            return;
        if (c.Send(new WhisperAction(leader, text)) != SubmitStatus.Sent)
            return;
        _told.Add(key);
        c.Log.Info($"Пишу главному: {text}");
    }

    // «, Мотылёк 3/10» по целям, которых не хватает (не больше двух); нечего показать — пусто
    private static string Progress(WorldState w, QuestInfo quest)
    {
        var lacking = quest.Monsters.Where(m => !QuestBehavior.Enough(w, quest, m)).Take(2)
            .Select(m => $"{QuestBehavior.MobName(w, m.Tid)} {QuestBehavior.Progress(w, m)}").ToList();
        return lacking.Count == 0 ? "" : ", " + string.Join(", ", lacking);
    }

    // Своё задание «убить» не выполнено, а главный уже сдал: моб цели рядом — просим бой. true — попросили
    private bool Hunt(BrainContext c, QuestInfo quest)
    {
        if (quest.Goal != QuestGoals.Kill)
            return false;

        // Главного ассист (его моб) важнее своего задания: заявка на нашего моба всё равно стоит — ассист кончится, бой возьмёт её
        // сразу, — но «попросили» не отвечаем: идём брать задания главного дальше
        var beaten = !c.Fight.Orders.Leads(this, FightRank.Own);

        var tids = new HashSet<int>(quest.Monsters.Where(m => !QuestBehavior.Enough(c.World, quest, m)).Select(m => (int)m.Tid));
        var mob = c.World.Mobs.Where(m => !m.IsDead && tids.Contains(m.Tid) && m.Offset.Direct <= HuntRange).OrderBy(m => m.Offset.Direct).FirstOrDefault();
        if (mob is null)
        {
            if (beaten)
                return false;
            Status = $"задания: «{quest.Name}» у главного сдано, у меня не выполнено — мобов цели рядом нет";
            c.Say($"follow-quest-{quest.Id}", $"Задания: «{quest.Name}» главный сдал, а у меня не выполнено — бью мобов цели, когда они рядом", seconds: 120);
            return false;
        }

        c.Fight.Orders.Ask(new FightOrder(this, mob.Wid, FightRank.Own));
        _asked = true;
        if (beaten)
        {
            _hunted = 0;
            return false;
        }

        if (_hunted != mob.Wid)
            c.Log.Info($"Задания: «{quest.Name}» — добиваю {mob.Name}");
        _hunted = mob.Wid;
        Status = $"задания: «{quest.Name}» — {mob.Name}";
        return true;
    }

    // Какую награду брать: выбора нет — 0; есть — ту же, что главный, или (галка выключена) по своему классу. null — пока не знаем
    // (ждём) или не узнали (пропускаем)
    private int? Choice(BrainContext c, string leader, QuestInfo quest)
    {
        _waitingReward = false;
        if (quest.RewardChoices is not { Count: > 1 })
            return 0;
        if (!c.Settings.Follow.SameReward)
        {
            var (own, why) = guide?.Gear is { } gear
                ? QuestRewards.Pick(quest.RewardChoices, c.World.Host.Class, gear, guide.RewardGear, c.Settings.Quests.StoneNames)
                : (0, "вещи не читаю — первая");
            c.Say($"follow-reward-{quest.Id}", $"Задания: «{quest.Name}» — награда {own + 1} из {quest.RewardChoices.Count}: {why}", seconds: 300);
            return own;
        }
        if (board.RewardChoice(leader, quest.Id) is { } choice)
            return choice < quest.RewardChoices.Count ? choice : null;

        if (c.Now - _leaderHanded[quest.Id] <= LeaderBoard.RewardWait + TimeSpan.FromSeconds(2))
        {
            Status = $"задания: «{quest.Name}» — жду, какую награду выбрал главный";
            _waitingReward = true;
            return null;
        }

        c.Log.Warning($"Задания: «{quest.Name}» — не узнал, какую награду выбрал главный (сумка полна или награда не пришла); "
                      + "не сдаю — сдайте руками");
        Skip(c, _skipHand, quest.Id, TimeSpan.FromDays(1));
        return null;
    }

    // Главный улетает от NPC быстро — пробуем часто
    private static readonly TimeSpan Recheck = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DealRetry = TimeSpan.FromSeconds(2);

    private static bool Skipped(BrainContext c, Dictionary<int, DateTime> skip, int task) => skip.TryGetValue(task, out var until) && c.Now < until;

    private static void Skip(BrainContext c, Dictionary<int, DateTime> skip, int task, TimeSpan time) => skip[task] = c.Now + time;

    // Задание было у главного и пропало, или у него нет ни задания, ни его цепочки (верхнего задания в нашем журнале)
    private static bool Passed(QuestInfo quest, IReadOnlyList<QuestInfo> mine, IReadOnlyList<QuestInfo> theirs, HashSet<int> had)
    {
        if (had.Contains(quest.Id) && theirs.All(t => t.Id != quest.Id))
            return true;
        var root = quest;
        for (var depth = 0; root.ParentId != 0 && depth < 8; depth++)
            root = mine.FirstOrDefault(q => q.Id == root.ParentId) ?? root;
        return theirs.All(t => t.Id != quest.Id && t.Id != root.Id);
    }

    // Задание «выполнить одно из подзаданий» (по «Доступным»): само не берётся
    private static bool ChooseOne(WorldState w, int task)
        => (w.QuestCandidates ?? []).Concat(w.AvailableQuests ?? []).Any(q => q.Id == task && q.Options.Count > 0);

    private static bool Done(WorldState w, QuestInfo quest) => quest.Goal switch
    {
        QuestGoals.Kill => quest.Monsters.All(m => QuestBehavior.Enough(w, quest, m)),
        QuestGoals.Talk => true,
        _ => quest.Monsters.All(m => QuestBehavior.Enough(w, quest, m)),
    };

    private static NpcInfo? Npc(WorldState w, uint tid)
        => w.Npcs.Where(n => n.Kind == NpcKind.Npc && n.Tid == tid && n.Offset.Direct <= NpcRange).OrderBy(n => n.Offset.Direct).FirstOrDefault();

    // Кто даёт задание: из «Доступных» (и всех, что игра может дать); подзадание «одно из» — его NPC или NPC родителя. 0 — не знаем
    private static uint Giver(WorldState w, int task)
    {
        foreach (var quest in (w.QuestCandidates ?? []).Concat(w.AvailableQuests ?? []))
        {
            if (quest.Id == task && quest.GiverNpc != 0)
                return quest.GiverNpc;
            if (quest.Options.FirstOrDefault(o => o.Id == task) is { } option)
                return option.GiverNpc != 0 ? option.GiverNpc : quest.GiverNpc;
        }

        return 0;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
    }

    public void Reset()
    {
        _skipTake.Clear();
        _skipHand.Clear();
        _leaderGot.Clear();
        _firstRead = default;
        _told.Clear();
        _leaderHanded.Clear();
        _leaderHad.Clear();
        _deal = null;
        _hunted = 0;
        Status = null;
    }
}
