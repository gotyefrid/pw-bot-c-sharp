using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.World;

namespace Notes.Core.Session;

/// <summary>Чем кончился разговор с NPC или дело с заданием: удалось ли (подтвердили снимки), итог одной строкой и шаги по порядку.</summary>
public sealed record QuestDealResult(bool Ok, string Text, IReadOnlyList<string> Steps);

/// <summary>
/// Разговор с NPC и задания — для агента, с проверкой по снимкам: «✓» только когда в снимке видно, что вышло (окно NPC открылось).
/// <paramref name="act"/> — одно действие с проверкой по снимкам, <paramref name="now"/> — снимок, прочитанный после вызова (с
/// заданиями), <paramref name="pause"/> — пауза между снимками (в тестах — без ожидания).
/// </summary>
public sealed class QuestDeal(Func<GameAction, AgentResult> act, Func<WorldState> now, Action<TimeSpan>? pause = null)
{
    /// <summary>Как часто смотреть снимок, пока ждём итога.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    /// <summary>Подойти и заговорить: игра сама ведёт перса к NPC — окно открывается, когда дошёл.</summary>
    public static readonly TimeSpan TalkWait = TimeSpan.FromSeconds(15);

    /// <summary>Закрыть окно NPC (перед новым разговором).</summary>
    public static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(2);

    /// <summary>Ответ сервера на просьбу взять или сдать задание (как у <see cref="Brain.Follow.NpcDeal"/>).</summary>
    public static readonly TimeSpan DealWait = TimeSpan.FromSeconds(4);

    /// <summary>Сколько ответов в окне NPC самое большее, когда берём задание «как игрок».</summary>
    public const int WindowSteps = 8;

    /// <summary>Пункт окна NPC со списком его заданий: «Задание», «Задания».</summary>
    public const string QuestMenu = "Задани";

    /// <summary>Прощание в окне NPC («※До встречи»): закрывает разговор — его не выбираем.</summary>
    public const string Farewell = "До встречи";

    private readonly Action<TimeSpan> _pause = pause ?? Thread.Sleep;

    /// <summary>
    /// Взять задание <paramref name="id"/>. Окно NPC закрыто — сначала заговорить с <paramref name="npc"/> (не задан — с тем, кто даёт
    /// задание, ближайшим). Сначала прямая просьба; не взялось — «как игрок» через окно NPC: пункт «Задание», строка с названием
    /// задания, дальше — по одному ответу (не прощание), пока задание не появится или окно не закроется, не больше
    /// <see cref="WindowSteps"/> ответов. Подтверждение — задание или его подзадание в списке принятых (задание «выполняется при
    /// взятии» — пропало из доступных).
    /// </summary>
    public QuestDealResult Take(int id, NpcInfo? npc = null)
    {
        var steps = new List<string>();
        var start = now();
        if (start.Quests is not { } journal)
            return new QuestDealResult(false, "список принятых заданий не прочитан — взялось ли, не проверить; повторите", steps);
        var quest = Known(start, id);
        var title = Title(id, quest?.Name);
        if (Family(journal, id).Count > 0)
            return new QuestDealResult(true, $"задание {title} уже в списке принятых — не брал", steps);

        npc ??= Nearest(start, quest?.GiverNpc ?? 0);
        if (start.NpcDialogOpen == false)
        {
            if (npc is null)
                return new QuestDealResult(false, "окно NPC закрыто: сначала talk или укажите NPC (wid или name)", steps);
            var talk = Talk(npc, steps);
            if (!talk.Ok)
                return talk;
        }

        bool Done(WorldState w) => Taken(w, id, quest, start) is not null;
        var window = now().NpcTalk;
        var asked = act(new NpcAcceptTaskAction(id));
        steps.Add(asked.Text);
        if (asked.Ok && Until(Done, DealWait) is { } taken)
        {
            var text = Taken(taken, id, quest, start)!;
            CloseUnchanged(window, steps);
            return new QuestDealResult(true, text, steps);
        }
        steps.Add($"прямая просьба: задания нет в списке за {DealWait.TotalSeconds:0} с — беру через окно NPC");
        return ThroughWindow(id, quest, npc, start, steps);
    }

    // Как игрок: «Задание» → строка задания → ответы по одному, пока задание не появится или окно не закроется
    private QuestDealResult ThroughWindow(int id, QuestInfo? quest, NpcInfo? npc, WorldState start, List<string> steps)
    {
        var name = string.IsNullOrWhiteSpace(quest?.Name) ? null : quest!.Name.Trim();
        var title = Title(id, name);
        bool talked = false, menu = false, picked = false;
        QuestDealResult Fail(string why) => new(false, $"задание {title} не взялось: {why}", steps);

        for (var answers = 0; answers < WindowSteps;)
        {
            var w = now();
            if (Taken(w, id, quest, start) is { } done)
                return new QuestDealResult(true, done + " (через окно NPC)", steps);

            if (w.NpcDialogOpen != true)
            {
                // Ответили, и окно закрылось — задание может прийти чуть позже
                if (picked)
                    return Until(s => Taken(s, id, quest, start) is not null, DealWait) is { } late
                        ? new QuestDealResult(true, Taken(late, id, quest, start) + " (через окно NPC)", steps)
                        : Fail("окно закрылось, а в списке принятых его нет");
                if (w.NpcDialogOpen is null)
                    return Fail("окно NPC на этом сервере не читается");
                if (npc is null || talked)
                    return Fail(npc is null ? "окно NPC закрыто, а с кем говорить, не знаю — укажите NPC (wid или name)" : "окно NPC не открылось");
                talked = true;
                if (Talk(npc, steps) is { Ok: false } talk)
                    return Fail(talk.Text);
                continue;
            }

            if (w.NpcTalk is not { } window)
                return Fail("варианты окна NPC на этом сервере не читаются — отвечайте сами (dialog_choose)");
            var options = window.Options;
            var index = -1;
            if (!picked && name is not null && (index = IndexOf(options, o => Has(o, name))) >= 0)
                picked = true;
            else if (!picked && !menu && (index = IndexOf(options, o => Has(o, QuestMenu) && !Has(o, Farewell))) >= 0)
                menu = true;
            else if (picked)
                index = IndexOf(options, o => !Has(o, Farewell));

            if (index < 0)
            {
                // Окно не то (осталось от прямой просьбы) — заговорить заново, один раз
                if (!picked && !menu && !talked && npc is not null)
                {
                    talked = true;
                    if (Talk(npc, steps) is { Ok: false } talk)
                        return Fail(talk.Text);
                    continue;
                }
                var wanted = picked ? "ответа, кроме прощания"
                    : name is null ? "строки задания (названия не знаю)"
                    : $"строки «{name}»";
                return Fail($"в окне нет {wanted}; варианты: {string.Join(" | ", options)}");
            }

            answers++;
            var chose = act(new NpcDialogChooseAction(index, options[index]));
            steps.Add(chose.Text);
            if (!chose.Ok)
                return Fail($"ответ «{options[index]}» не прошёл");
        }

        return Until(s => Taken(s, id, quest, start) is not null, DealWait) is { } last
            ? new QuestDealResult(true, Taken(last, id, quest, start) + " (через окно NPC)", steps)
            : Fail($"за {WindowSteps} ответов в списке принятых его нет");
    }

    /// <summary>
    /// Сдать задание <paramref name="id"/>, награда на выбор <paramref name="choice"/> (с 0). Окно NPC закрыто — сначала заговорить с
    /// <paramref name="npc"/> (не задан — с тем, кому сдавать, ближайшим). Подтверждение — задания нет в списке принятых или
    /// сменился его шаг (подзадание сдано, выдано следующее).
    /// </summary>
    public QuestDealResult Return(int id, int choice = 0, NpcInfo? npc = null)
    {
        var steps = new List<string>();
        var start = now();
        if (start.Quests is not { } journal)
            return new QuestDealResult(false, "список принятых заданий не прочитан — сдалось ли, не проверить; повторите", steps);
        if (journal.FirstOrDefault(q => q.Id == id) is not { } quest)
            return new QuestDealResult(false, $"задания {id} нет в списке принятых", steps);
        var title = Title(id, quest.Name);
        var before = Family(journal, id).Select(q => q.Id).ToHashSet();

        npc ??= Nearest(start, quest.AwardNpc);
        if (start.NpcDialogOpen == false)
        {
            if (npc is null)
                return new QuestDealResult(false, "окно NPC закрыто: сначала talk или укажите NPC (wid или name)", steps);
            var talk = Talk(npc, steps);
            if (!talk.Ok)
                return talk;
        }

        var window = now().NpcTalk;
        var asked = act(new NpcReturnTaskAction(id, choice));
        steps.Add(asked.Text);
        if (!asked.Ok)
            return new QuestDealResult(false, $"задание {title} не сдано: {asked.Text}", steps);
        if (Until(w => w.Quests is { } list && (list.All(q => q.Id != id) || !Family(list, id).Select(q => q.Id).ToHashSet().SetEquals(before)),
                DealWait) is not { Quests: { } after })
            return new QuestDealResult(false,
                $"NPC не принял задание {title}: оно в списке, как было — цели выполнены? тот ли NPC (кому сдавать — awardNpcTid)?", steps);

        var known = journal.Select(q => q.Id).ToHashSet();
        var next = after.Where(q => !known.Contains(q.Id)).Select(q => Title(q.Id, q.Name)).ToList();
        var text = after.All(q => q.Id != id)
            ? $"задание {title} сдано: ✓ нет в списке принятых"
            : $"шаг задания {title} сдан: ✓ подзадания сменились";
        CloseUnchanged(window, steps);
        return new QuestDealResult(true, next.Count == 0 ? text : $"{text}; новые: {string.Join(", ", next)}", steps);
    }

    // Окно NPC то же, что до просьбы, — закрыть, как игрок после разговора (открытое окно мешает скиллам и другим NPC). Сменилось
    // — это ответ сервера (сообщение, следующее задание на выбор): оставить, ответит агент
    private void CloseUnchanged(NpcTalk? before, List<string> steps)
    {
        var w = now();
        if (w.NpcDialogOpen != true || !Same(w.NpcTalk, before))
            return;
        steps.Add(act(new NpcDialogCloseAction()).Text);
        Until(s => s.NpcDialogOpen != true, CloseWait);
    }

    private static bool Same(NpcTalk? a, NpcTalk? b)
        => a is null || b is null ? a == b : a.Text == b.Text && a.Options.SequenceEqual(b.Options);

    // Взято ли задание: оно или его подзадание в списке принятых; «выполняется при взятии» — пропало из доступных. Текст итога или null
    private static string? Taken(WorldState w, int id, QuestInfo? quest, WorldState start)
    {
        if (w.Quests is { } journal && Family(journal, id) is { Count: > 0 } family)
        {
            var self = family.Find(q => q.Id == id);
            var step = family.Find(q => q.Id != id);
            return self is not null
                ? $"задание {Title(id, self.Name)} взято: ✓ в списке принятых" + (step is null ? "" : $", шаг {Title(step.Id, step.Name)}")
                : $"взято подзадание {Title(step!.Id, step.Name)} задания {id}: ✓ в списке принятых";
        }
        if (quest?.Goal == QuestGoals.Instant && start.AvailableQuests is { } was && was.Any(q => q.Id == id)
            && w.AvailableQuests is { } available && !available.Any(q => q.Id == id))
            return $"задание {Title(id, quest.Name)} выполнено при взятии (в список принятых не попадает): ✓ пропало из доступных";
        return null;
    }

    /// <summary>Задание <paramref name="id"/> и все его подзадания (любой глубины), что есть в списке принятых.</summary>
    public static List<QuestInfo> Family(IReadOnlyList<QuestInfo> journal, int id)
    {
        var ids = new HashSet<int> { id };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var q in journal)
                grew |= ids.Contains(q.ParentId) && ids.Add(q.Id);
        }
        return journal.Where(q => ids.Contains(q.Id)).ToList();
    }

    // Что известно о задании до взятия: из доступных или кандидатов (с подзаданиями-вариантами)
    private static QuestInfo? Known(WorldState w, int id)
        => (w.AvailableQuests ?? []).Concat(w.QuestCandidates ?? []).SelectMany(q => q.Options.Prepend(q)).FirstOrDefault(q => q.Id == id);

    // Ближайший NPC вида tid; 0 — не знаем, кто
    private static NpcInfo? Nearest(WorldState w, uint tid)
        => tid == 0 ? null : w.Npcs.Where(n => n.Kind == NpcKind.Npc && n.Tid == tid).OrderBy(n => n.Offset.Direct).FirstOrDefault();

    private static string Title(int id, string? name) => string.IsNullOrWhiteSpace(name) ? id.ToString() : $"{id} «{name}»";

    private static bool Has(string text, string part) => text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

    private static int IndexOf(IReadOnlyList<string> options, Func<string, bool> fits)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (fits(options[i]))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Подойти к NPC и заговорить (как второй клик по нему): ведёт игра. Открытое окно другого разговора сначала закрывается.
    /// Подтверждение — окно NPC открылось.
    /// </summary>
    public QuestDealResult Talk(NpcInfo npc) => Talk(npc, []);

    private QuestDealResult Talk(NpcInfo npc, List<string> steps)
    {
        var start = now();
        if (start.NpcDialogOpen is null)
            return new QuestDealResult(false, "окно NPC на этом сервере не читается — открылось ли, не проверить", steps);
        if (start.NpcDialogOpen == true)
        {
            steps.Add(act(new NpcDialogCloseAction()).Text);
            if (Until(w => w.NpcDialogOpen != true, CloseWait) is null)
                return new QuestDealResult(false, "открытое окно NPC не закрылось", steps);
        }

        var sent = act(new TalkToAction(npc.Wid));
        steps.Add(sent.Text);
        if (!sent.Ok)
            return new QuestDealResult(false, $"не заговорил с {npc.Name}: {sent.Text}", steps);
        return Until(w => w.NpcDialogOpen == true, TalkWait) is not null
            ? new QuestDealResult(true, $"разговор с {npc.Name}: ✓ окно открыто", steps)
            : new QuestDealResult(false, $"окно {npc.Name} не открылось за {TalkWait.TotalSeconds:0} с — далеко, не дойти или NPC не говорит", steps);
    }

    // Снимок, в котором вышло; не вышло за limit — null
    private WorldState? Until(Func<WorldState, bool> done, TimeSpan limit)
    {
        for (var waited = TimeSpan.Zero; ; waited += Poll)
        {
            var w = now();
            if (done(w))
                return w;
            if (waited >= limit)
                return null;
            _pause(Poll);
        }
    }
}
