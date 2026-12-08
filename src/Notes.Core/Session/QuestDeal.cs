using System;
using System.Collections.Generic;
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

    private readonly Action<TimeSpan> _pause = pause ?? Thread.Sleep;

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
