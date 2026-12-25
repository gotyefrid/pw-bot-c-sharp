using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>Почему шаг группы стоит на этом месте очереди — сверху вниз.</summary>
public enum TeamRow
{
    /// <summary>Взятое задание с идущим лимитом времени.</summary>
    Timed,
    /// <summary>Кто-то задание уже сдал или перерос (код игры 6 или 8), а другому оно нужно.</summary>
    CatchUp,
    /// <summary>Общие и «боковые» (не тот класс, «не брать» у одного).</summary>
    Common,
    /// <summary>Кому-то игра его ещё не даёт: не сданы предыдущие (код 15).</summary>
    Ahead,
    // Дальше — порядок группы с очередью (Timed, Flush, Queued); строки выше Ahead у неё не бывает
    /// <summary>Очередь: у кого-то набралось 5 готовых — сдаём то, что готово у всех, у кого оно есть.</summary>
    Flush,
    /// <summary>Очередь: звено строки (<see cref="TeamCandidate.Rank"/> — место строки).</summary>
    Queued,
}

/// <summary>Какие задания делает группа — настройка группы «Задания группы» (в groups.json).</summary>
public enum TeamScope
{
    /// <summary>Любые: задание хоть у одного — делает вся группа, отставших догоняем.</summary>
    Any,
    /// <summary>Нужные большинству: задание есть больше чем у половины участников в заданиях.</summary>
    Most,
    /// <summary>Только общие: задание есть у каждого участника в заданиях.</summary>
    Common,
}

/// <summary>«Задания группы»: имя для команды и JSON (any | most | common) и слова для окна и страницы.</summary>
public static class TeamScopes
{
    public static string Name(TeamScope scope) => scope switch { TeamScope.Most => "most", TeamScope.Common => "common", _ => "any" };

    public static string Text(TeamScope scope) => scope switch { TeamScope.Most => "нужные большинству", TeamScope.Common => "только общие", _ => "любые" };

    /// <summary>any | most | common (без учёта регистра); другое — null.</summary>
    public static TeamScope? Parse(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "any" => TeamScope.Any, "most" => TeamScope.Most, "common" => TeamScope.Common, _ => null,
    };

    /// <summary>Число из groups.json, вписанное руками, вне положений — «любые».</summary>
    public static TeamScope Valid(TeamScope scope) => Enum.IsDefined(typeof(TeamScope), scope) ? scope : TeamScope.Any;
}

/// <summary>
/// Задание, которое группа не делает: не общее по «Задания группы» (<see cref="TeamScope"/>). Кому нужно (<see cref="Need"/>), у кого его
/// нет и почему (<see cref="Lack"/>: «Бета — уже сдано…»), из скольких участников (<see cref="Of"/>).
/// </summary>
public sealed record TeamUncommon(int Root, int Quest, string Title, IReadOnlyList<string> Need, IReadOnlyList<string> Lack, int Of)
{
    public string Text => $"{Title}: не общее — нужно: {string.Join(", ", Need)} ({Need.Count} из {Of}); нет у: {string.Join(", ", Lack)}";
}

/// <summary>Роль участника в шаге группы.</summary>
public enum TeamRoleKind
{
    /// <summary>У него именно эта стадия этого задания — делает сам.</summary>
    Need,
    /// <summary>Задание у него есть, стадия уже дальше — ждёт рядом.</summary>
    Done,
    /// <summary>Задания у него нет (сдал раньше, не его класс, «не брать») — идёт рядом и помогает.</summary>
    Help,
    /// <summary>Отложено, не дали, журнал полон — ждёт у места.</summary>
    Cannot,
}

public sealed record TeamRole(string Nick, TeamRoleKind Kind, string? Why)
{
    /// <summary>У «нужен» в шаге «выполнить» — чего не хватает: «Волк 3/5» (<see cref="TeamStep.Progress"/>).</summary>
    public string? Progress { get; init; }

    /// <summary>У «нужен» в шаге «выполнить» — мобы цели (tid), которых ему не хватает.</summary>
    public IReadOnlyList<int> Targets { get; init; } = [];

    /// <summary>Роль без пояснений: «нужен», «сделал»… — для строки лога (счётчик в ней менялся бы с каждым убийством).</summary>
    public string Name => Kind switch
    {
        TeamRoleKind.Need => "нужен",
        TeamRoleKind.Done => "сделал",
        TeamRoleKind.Help => "помогает",
        _ => "не может",
    };

    public string Text => Name + ((Why ?? Progress) is { } more ? $" ({more})" : "");
}

/// <summary>Шаг группы: строка очереди, шаг из плана <see cref="Owner"/> (первого по группе из тех, кому он нужен), почему здесь, роли.</summary>
public sealed record TeamCandidate(TeamRow Row, TeamStep Step, string Owner, string Why, IReadOnlyList<TeamRole> Roles)
{
    /// <summary>Место строки очереди (строка <see cref="TeamRow.Queued"/>): 0 — верхняя.</summary>
    public int Rank { get; init; }

    /// <summary>Держать до сдачи: не менять на другой шаг (идёт лимит времени).</summary>
    public bool Hold { get; init; }

    /// <summary>Кому шаг нужен (делают сами).</summary>
    public IEnumerable<string> Needers => Roles.Where(r => r.Kind == TeamRoleKind.Need).Select(r => r.Nick);

    /// <summary>Мобы цели, которых не хватает хоть одному «нужен» (помощник бьёт мобов любого отстающего, не только ведущего).</summary>
    public IReadOnlyList<int> Targets => Roles.Where(r => r.Kind == TeamRoleKind.Need).SelectMany(r => r.Targets).Distinct().ToList();

    /// <summary>«выполнили 1 из 3, ждём: Бета (Волк 3/5)» — у шага «выполнить»; иначе null.</summary>
    public string? Progress
    {
        get
        {
            if (Step.Kind != QuestStepKind.Do)
                return null;
            var need = Roles.Where(r => r.Kind == TeamRoleKind.Need).ToList();
            var done = Roles.Count(r => r.Kind == TeamRoleKind.Done);
            return $"выполнили {done} из {done + need.Count}"
                   + (need.Count > 0 ? $", ждём: {string.Join(", ", need.Select(r => r.Progress is null ? r.Nick : $"{r.Nick} ({r.Progress})"))}" : "");
        }
    }

    /// <summary>«взять «Волки» (догоняем: Бета уже прошла) — Альфа нужен, Бета помогает (уже сдано…)».</summary>
    public string Text => $"{Step.What} ({Why}) — {string.Join(", ", Roles.Select(r => $"{r.Nick} {r.Text}"))}";
}

/// <summary>
/// Задание, которое группа с очередью отложила целиком: кто-то из тех, кому оно нужно, сейчас не может его делать, или это звено
/// дальше того, на котором отставший (кто и почему).
/// </summary>
public sealed record TeamBlocked(int Root, string Title, string Why);

/// <summary>Очередь шагов группы (первый — шаг, который группа делала бы сейчас) и задания, которые группа не берёт, с причиной.</summary>
public sealed record TeamChoice(IReadOnlyList<TeamCandidate> Queue, IReadOnlyList<string> NotTaken)
{
    /// <summary>
    /// Очередь группы: задания, отложенные у всей группы (группа делает всё вместе — без отстающего вперёд не уходит, идёт к следующей
    /// строке). Временные (отсрочка у участника) — ещё и в <see cref="Waiting"/>.
    /// </summary>
    public IReadOnlyList<TeamBlocked> Blocked { get; init; } = [];

    /// <summary>Ключ задания (<see cref="TeamStep.Root"/>) каждой строки <see cref="NotTaken"/>, в том же порядке.</summary>
    public IReadOnlyList<int> NotTakenRoots { get; init; } = [];

    /// <summary>Ключи заданий (<see cref="TeamStep.Root"/>) из <see cref="NotTaken"/>: группа их ждёт — в одиночку их не делают.</summary>
    public IReadOnlyCollection<int> Waiting { get; init; } = [];

    /// <summary>Из <see cref="Waiting"/> — те, что ждут только роста уровня младшего (код 7), и строки о них.</summary>
    public IReadOnlyCollection<int> TooYoung { get; init; } = [];
    public IReadOnlyList<string> TooYoungText { get; init; } = [];

    /// <summary>
    /// Делать группе нечего и ждать нечего, кроме роста уровня младших: общего шага нет, а всё, что ждёт, — не по уровню. Такие задания
    /// группа не делает (младшему они скоро понадобятся — пришлось бы делать заново): растим младших. Идёт «подождать» у кого-то
    /// (<see cref="Pending"/>) — скоро будет что делать: это не «только младшие».
    /// </summary>
    public bool OnlyTooYoung => Step is null && !Pending && Waiting.Count > 0 && Waiting.All(TooYoung.Contains);

    /// <summary>Не общие задания (<see cref="TeamScope"/>): группа их не делает, в одиночку — тоже (они в <see cref="Waiting"/>).</summary>
    public IReadOnlyList<TeamUncommon> Uncommon { get; init; } = [];

    /// <summary>
    /// Делать группе нечего и ждать нечего: общего шага нет, а всё, что ждёт, — не по уровню младшим или не общее. Как
    /// <see cref="OnlyTooYoung"/>, но и с не общими: группа останавливается.
    /// </summary>
    public bool Idle => Step is null && !Pending && Waiting.Count > 0 && Waiting.All(r => TooYoung.Contains(r) || Uncommon.Any(u => u.Root == r));

    /// <summary>У кого-то из участников идёт «подождать»: задание засчитается само.</summary>
    public bool Pending { get; init; }

    public TeamCandidate? Step => Queue.Count > 0 ? Queue[0] : null;
}

/// <summary>
/// Общий шаг группы — чистая функция фактов участников (<see cref="QuestFacts"/>, в порядке группы). Планировщик не переписан:
/// каждый участник строит свой план одиночки, группа выбирает между их первыми шагами. По каждому заданию (подзадания — по
/// верхнему, по порядку карточки) берётся самая ранняя стадия среди участников (взять → выполнить → сдать): пока одному надо добить
/// волков, остальные не сдают. Стадию держат и шаги, отложенные на время (бот к ним вернётся); не готовый совсем (цель не умеем, NPC
/// не знаем) группу не держит. Делать шаг может только тот, у кого он готов; ни у кого не готов — ждём. Порядок — <see cref="TeamRow"/>;
/// кому мал уровень (код 7) — задание не берём (решение владельца: младшему оно скоро понадобится — растим младших). Внутри строки — шаг первого по группе участника, которому он нужен, по порядку его плана.
/// «Задания группы» (<see cref="TeamScope"/>) отсеивают не общие — кроме строк «идёт время» и заданий, которые
/// группа уже начала (<c>started</c>): их доводим до конца, даже если кому-то NPC не дал.
/// С очередью группы (<c>queued</c>) порядок другой: идёт время → 5 готовых у кого-то → место в очереди (строка, раньше — ранее звено);
/// не из очереди в планах участников шагов нет; отсева нет — кому игра задание уже не даст, тот помогает. Группа делает всё вместе: кто-то из тех, кому задание нужно,
/// сейчас не может — оно отложено у всех (<see cref="TeamChoice.Blocked"/>).
/// </summary>
public static class TeamPlanner
{
    // Коды проверки игры «можно взять» (QuestRefusals): журнал полон, уже сдано, мал уровень, уровень выше, не сданы предыдущие
    private const uint JournalFull = 4, JournalFull2 = 5, Handed = 6, YoungLevel = 7, OldLevel = 8;
    internal const uint NotYet = 15;

    /// <param name="queued">У группы очередь: порядок — идёт время, 5 готовых, место в очереди; «Задания группы» и «мал уровень»
    /// строку не отсеивают (они — для автосбора), младший помогает.</param>
    public static TeamChoice Choose(IReadOnlyList<QuestFacts> members, TeamScope scope = TeamScope.Any, IReadOnlyCollection<int>? started = null,
        bool queued = false)
    {
        var uncommon = new List<TeamUncommon>();
        var queue = new List<(TeamCandidate Candidate, int Rank, int Link, int Owner, int Index, int? Place)>();
        var notTaken = new List<string>();
        var notTakenRoots = new List<int>();
        var waiting = new HashSet<int>();
        var tooYoung = new HashSet<int>();
        var tooYoungText = new List<string>();
        var blocked = new List<TeamBlocked>();
        // Верхняя строка очереди, где у кого-то есть шаг
        var top = members.SelectMany(m => m.Steps).Min(s => s.Queue);
        var (rowLink, rowOff) = queued ? Laggards(members) : ([], []);
        // Звенья строки — от раннего: отложено раннее — отложена вся строка
        foreach (var root in members.SelectMany(m => m.Steps).GroupBy(s => s.Root)
                     .OrderBy(g => g.Min(s => s.Queue) ?? int.MaxValue).ThenBy(g => g.Min(s => s.Link)).Select(g => g.Key))
        {
            void NotTake(string text)
            {
                notTaken.Add(text);
                notTakenRoots.Add(root);
            }

            var all = members.Select(m => m.StepOf(root)).ToList();
            // С очередью — только её строки: задание не из очереди группа не делает и не сдаёт
            if (queued && all.All(s => s?.Queue is null))
                continue;
            if (queued)
            {
                var title = all.OfType<TeamStep>().First().Title;
                var line = all.OfType<TeamStep>().Min(s => s.Queue)!.Value;
                var at = all.OfType<TeamStep>().Where(s => s.Queue == line).Min(s => s.Link);
                // Дотягиваем отставшего: ушедшие вперёд своё следующее звено не делают и не сдают, пока он не дойдёт до них
                if (!rowOff.ContainsKey(line) && rowLink.TryGetValue(line, out var lag) && lag.Text.Length > 0 && at > lag.Link)
                {
                    var wait = $"{title}: ждёт — дотягиваем {lag.Text}";
                    NotTake(wait);
                    blocked.Add(new TeamBlocked(root, title, wait));
                    waiting.Add(root);
                    continue;
                }
                // Очередь группы — всё вместе: кто-то из тех, кому задание нужно, сейчас не может — откладываем у всех (а на раннем звене —
                // всю строку), идём к следующей строке
                (string Text, bool Later)? whole = rowOff.TryGetValue(line, out var w) ? w
                    : Unable(members, all, root) is { Count: > 0 } unable ? ($"отложено у всей группы — {string.Join("; ", unable.Select(u => u.Text))}", unable.Any(u => u.Later))
                    : null;
                if (whole is { } off)
                {
                    if (rowLink.TryGetValue(line, out var first) && first.Link == at)
                        rowOff[line] = off;
                    NotTake(off.Text.StartsWith(ForkWait) ? off.Text : $"{title}: {off.Text}");
                    blocked.Add(new TeamBlocked(root, title, notTaken[notTaken.Count - 1]));
                    // Отсрочка на время — делать больше нечего, группа ждёт её срока, а не встаёт
                    if (off.Later)
                        waiting.Add(root);
                    continue;
                }
            }
            var mine = members.Select((m, i) => all[i] is { } s && Counts(m, s) ? s : null).ToList();
            if (mine.All(s => s is null))
                continue;
            var earliest = mine.OfType<TeamStep>().Aggregate((a, b) => TeamStep.Compare(a, b) <= 0 ? a : b);
            bool AtEarliest(TeamStep? s) => s is not null && TeamStep.Compare(s, earliest) == 0;
            var owner = mine.FindIndex(s => AtEarliest(s) && s!.Ready);
            if (owner < 0)
            {
                var whom = members.Where((_, i) => AtEarliest(mine[i])).Select(m => m.Nick).ToList();
                NotTake($"{earliest.Title}: ждём, пока {string.Join(", ", whom)} {(whom.Count == 1 ? "сможет" : "смогут")}");
                waiting.Add(root);
                continue;
            }
            var step = mine[owner]!;
            var needers = members.Where((_, i) => AtEarliest(mine[i]) && mine[i]!.Ready).Select(m => m.Nick).ToList();

            List<string> Who(params uint[] codes)
                => members.Where(m => m.Refused.TryGetValue(root, out var code) && codes.Contains(code)).Select(m => m.Nick).ToList();
            static string Names(List<string> nicks, string one, string many) => $"{string.Join(", ", nicks)} {(nicks.Count == 1 ? one : many)}";

            TeamRow row;
            string why;
            // Лимит идёт у того, кто уже взял, даже если другой ещё не взял (его стадия раньше)
            var place = members.SelectMany(m => m.Steps).Where(s => s.Root == root).Min(s => s.Queue);
            if (all.Any(s => s?.Timed == true))
                (row, why) = (TeamRow.Timed, "идёт время задания");
            else if (queued)
                (row, why) = earliest.Kind == QuestStepKind.TurnIn && members.Any(m => m.Flushing)
                    ? (TeamRow.Flush, $"досдаём готовое (строка {(place ?? 0) + 1})")
                    : (TeamRow.Queued, $"очередь, строка {(place ?? 0) + 1}" + (Behind(members, mine, earliest) is { Length: > 0 } lag ? $"; дотягиваем {lag}"
                        : needers.Count == members.Count ? "" : $"; нужно: {string.Join(", ", needers)}"));
            else if (earliest.Kind == QuestStepKind.Take && Who(YoungLevel) is { Count: > 0 } young)
            {
                NotTake($"{step.Title}: не по уровню для {string.Join(", ", young)}");
                tooYoungText.Add(notTaken[notTaken.Count - 1]);
                waiting.Add(root);
                tooYoung.Add(root);
                continue;
            }
            else if (scope != TeamScope.Any && started?.Contains(root) != true && Uncommon(members, all, root, step, scope) is { } no)
            {
                NotTake(no.Text);
                uncommon.Add(no);
                waiting.Add(root);
                continue;
            }
            else if (Who(Handed, OldLevel) is { Count: > 0 } past)
                (row, why) = (TeamRow.CatchUp, $"догоняем: {Names(past, "уже прошёл", "уже прошли")}");
            else if (Who(NotYet) is { Count: > 0 } behind)
                (row, why) = (TeamRow.Ahead, $"впереди: {Names(behind, "ещё не дошёл", "ещё не дошли")}");
            else
                (row, why) = (TeamRow.Common, needers.Count == members.Count ? "общее" : $"нужно: {string.Join(", ", needers)}");

            // Сдача готового: верхняя строка очереди — первой, остальные — ближайшие (порядок плана участника)
            var rank = row == TeamRow.Queued ? place ?? 0 : row == TeamRow.Flush ? place == top ? 0 : 1 : 0;
            var candidate = new TeamCandidate(row, step, members[owner].Nick, why, Roles(members, step)) { Rank = rank, Hold = row == TeamRow.Timed };
            var link = row == TeamRow.Queued ? members.SelectMany(m => m.Steps).Where(s => s.Root == root && s.Queue == place).Min(s => s.Link) : 0;
            queue.Add((candidate, rank, link, owner, IndexOf(members[owner].Steps, step), place));
        }

        // Куда вернёмся после сдачи готового: верхняя строка, которую группа может делать (отложенные сюда не попали)
        var next = queue.Min(q => q.Place);
        for (var i = 0; i < queue.Count; i++)
            if (queue[i] is { Candidate: { Row: TeamRow.Flush } flush } q && q.Place != next)
                queue[i] = q with { Candidate = flush with { Why = $"{flush.Why}, потом строка {next + 1}" } };

        // На одном звене два дела бывают только у «одно из» (кто-то взял вариант, кто-то ещё нет): сначала взять всем, потом делать вместе
        return new TeamChoice(queue.OrderBy(q => q.Candidate.Row).ThenBy(q => q.Rank).ThenBy(q => q.Link)
            .ThenBy(q => q.Candidate is { Row: TeamRow.Queued, Step.Kind: QuestStepKind.Take } ? 0 : 1).ThenBy(q => q.Owner).ThenBy(q => q.Index)
            .Select(q => q.Candidate).ToList(), notTaken)
        {
            Waiting = waiting, TooYoung = tooYoung, TooYoungText = tooYoungText, Pending = members.Any(m => m.Waits), Uncommon = uncommon, Blocked = blocked,
            NotTakenRoots = notTakenRoots,
        };
    }

    // Задание не общее по «Задания группы»: нужно (есть шаг — взято или можно взять) не каждому / не большинству; общее — null
    private static TeamUncommon? Uncommon(IReadOnlyList<QuestFacts> members, IReadOnlyList<TeamStep?> all, int root, TeamStep step, TeamScope scope)
    {
        var need = members.Where((_, i) => all[i] is not null).Select(m => m.Nick).ToList();
        if (scope == TeamScope.Common ? need.Count == members.Count : need.Count * 2 > members.Count)
            return null;
        var lack = members.Where((_, i) => all[i] is null).Select(m => $"{m.Nick} — {Lack(m, root)}").ToList();
        return new TeamUncommon(root, step.Quest, step.Title, need, lack, members.Count);
    }

    // Почему задания нет у участника: что сказала игра («уже сдано», «не сданы предыдущие»), «не брать» и отложенное — их причина
    private static string Lack(QuestFacts m, int root)
        => m.Refused.TryGetValue(root, out var code) && QuestRefusals.Text(code) is { } refused ? refused
            : m.Held.FirstOrDefault(h => h.Id == root) is { } held ? held.Why
            : m.Journal.Contains(root) ? "взято, но шага нет" : "нет задания";

    // Кто из тех, кому задание нужно, сейчас не может его делать, и почему (Later — отсрочка на время): шаг у него есть, но не готов
    // (NPC не дал, не дойти, застряло, отложено); шага нет, а игра не даёт (журнал полон, мал уровень, нет денег…). Не мешают: кому
    // игра его уже не даст (сдал раньше, уровень выше, не его класс), и отставший на звено той же строки — он догоняет
    private static List<(string Text, bool Later)> Unable(IReadOnlyList<QuestFacts> members, IReadOnlyList<TeamStep?> all, int root)
    {
        var steps = all.OfType<TeamStep>().ToList();
        var place = steps.Min(s => s.Queue);
        var link = steps.Where(s => s.Queue == place).Min(s => s.Link);
        var unable = new List<(string Text, bool Later)>();
        for (var i = 0; i < members.Count; i++)
        {
            var (m, s) = (members[i], all[i]);
            var held = m.Held.FirstOrDefault(h => h.Id == root || h.Id == s?.Quest);
            // Ждёт своё время: кто-то ещё на стадии раньше — делаем её; догнали — ждём его, а пока другие строки
            if (s is { Kind: QuestStepKind.Wait })
            {
                if (steps.All(o => TeamStep.Compare(o, s) >= 0))
                    unable.Add(($"{m.Nick}: {s.Progress}", true));
            }
            else if (s is { Ready: false })
                unable.Add(($"{m.Nick}: {held?.Why ?? "шаг пока не сделать"}", held?.Until is not null));
            // Строку не держит (сдал, провалил без повтора, не его) — помогает
            else if (s is null && place is not null && m.Links is { } holds && !holds.ContainsKey(place.Value))
                continue;
            // Взято, а шага нет (задание засчитается само — не в счёт): не сделал, без него не сдаём
            // Взял вариант «одно из» — шаг у него есть, но под ключом варианта: взять остальным он не мешает
            else if (s is null && m.Journal.Contains(root) && !m.Waits && !m.Steps.Any(o => place is not null && o.Queue == place && o.Link == link))
                unable.Add(($"{m.Nick}: {NoStep}", false));
            else if (s is null && m.Refused.TryGetValue(root, out var code) && Blocks(m, root, code)
                     && !(code == NotYet && place is not null && m.Steps.Any(o => o.Queue == place && o.Link < link)))
                unable.Add(($"{m.Nick}: {QuestRefusals.Text(code)}{Hint(code)}", false));
        }
        return unable;
    }

    // Строки очереди группы: самое раннее несделанное звено среди участников и кто на нём («Бета: звено 2»); на нём кто-то не может
    // (шага нет, а игра не даёт или отложено) — строка отложена у всей группы целиком
    private static (Dictionary<int, (int Link, string Text)> Link, Dictionary<int, (string Text, bool Later)> Off) Laggards(IReadOnlyList<QuestFacts> members)
    {
        var at = members.Select(m => m.Steps.Where(s => s.Queue is not null).Select(s => (Row: s.Queue!.Value, s.Link, s.Quest))
            .Concat((m.Links ?? new Dictionary<int, (int Link, int Quest)>()).Select(l => (Row: l.Key, l.Value.Link, l.Value.Quest)))
            .GroupBy(x => x.Row).ToDictionary(g => g.Key, g => g.OrderBy(x => x.Link).First())).ToList();
        var links = new Dictionary<int, (int Link, string Text)>();
        var off = new Dictionary<int, (string Text, bool Later)>();
        foreach (var row in at.SelectMany(a => a.Keys).Distinct())
        {
            var first = at.Where(a => a.ContainsKey(row)).Min(a => a[row].Link);
            var behind = members.Select((m, i) => (m, i)).Where(x => at[x.i].TryGetValue(row, out var l) && l.Link == first).ToList();
            var ahead = at.Any(a => a.TryGetValue(row, out var x) && x.Link > first);
            links[row] = (first, ahead ? $"{string.Join(", ", behind.Select(x => x.m.Nick))}: звено {first + 1}" : "");
            // Отставший без шага на своём звене: игра не даёт (не «никогда») или отложено — строку не начинаем
            var cannot = behind.Select(x => (x.m, at[x.i][row].Quest)).Where(x => x.m.Steps.All(s => s.Quest != x.Quest)).Select(x =>
                    x.m.Held.FirstOrDefault(h => h.Id == x.Quest) is { } held ? ($"{x.m.Nick}: {held.Why}", held.Until is not null)
                    : x.m.Refused.TryGetValue(x.Quest, out var code) && Blocks(x.m, x.Quest, code) ? ($"{x.m.Nick}: {QuestRefusals.Text(code)}{Hint(code)}", false)
                    : ((string, bool)?)null)
                .OfType<(string Text, bool Later)>().ToList();
            if (cannot.Count > 0)
                off[row] = ($"отложено у всей группы — {string.Join("; ", cannot.Select(c => c.Text))} (звено {first + 1})", cannot.Any(c => c.Later));
        }
        // Развилка без выбора у кого-то: ветку другого группа без него не делает — ждёт игрока
        foreach (var row in members.SelectMany(m => m.Choices.Keys).Distinct())
            off[row] = (string.Join("; ", members.Where(m => m.Choices.ContainsKey(row)).Select(m => m.Choices[row])), false);
        return (links, off);
    }

    /// <summary>
    /// Почему в строке очереди <paramref name="row"/> (место) никто ничего не делает: кто её держит и что ему мешает; не держит никто — null.
    /// </summary>
    public static string? RowWhy(IEnumerable<QuestFacts> members, int row)
    {
        var why = members.Where(m => m.Links?.ContainsKey(row) == true).Select(m =>
        {
            var quest = m.Links![row].Quest;
            var step = m.Steps.FirstOrDefault(s => s.Queue == row);
            return $"{m.Nick}: " + (m.Held.FirstOrDefault(h => h.Id == quest || h.Id == step?.Quest) is { } held ? held.Why
                : step is not null ? "шаг пока не сделать"
                : m.Journal.Contains(quest) ? NoStep
                : m.Refused.TryGetValue(quest, out var code) && QuestRefusals.Text(code) is { } refused ? refused
                : "игра задание пока не даёт");
        }).ToList();
        return why.Count == 0 ? null : string.Join("; ", why);
    }

    // Код проверки игры, с которым строку не начинаем: «пока нельзя» (мал уровень, нет предметов, денег, репутации, не сданы
    // предыдущие, журнал полон, незнакомый код); «никогда» (сдал, уровень выше, класс, пол, культивация) — он помогает
    private static bool Blocks(QuestFacts m, int quest, uint code) => code is not (QuestRefusals.Allowed or 3) && !m.NeverFor(quest, code);

    private static string Hint(uint code) => code is JournalFull or JournalFull2 ? " — добавьте его готовые задания в очередь, бот сдаёт только из очереди" : "";

    // Отставшие по стадии того же задания (у других стадия дальше: набрали, взяли), с ходом цели: «Бета: собрано 6/10»; нет — пусто
    private static string Behind(IReadOnlyList<QuestFacts> members, IReadOnlyList<TeamStep?> mine, TeamStep earliest)
    {
        if (!mine.Any(s => s is not null && TeamStep.Compare(s, earliest) > 0))
            return "";
        return string.Join(", ", members.Select((m, i) => (m, s: mine[i])).Where(x => x.s is not null && TeamStep.Compare(x.s, earliest) == 0)
            .Select(x => x.s!.Progress is { } left ? $"{x.m.Nick}: {left}" : x.m.Nick));
    }

    /// <summary>Начало заметки строки, которая ждёт выбора игрока: ветки развилки или варианта «одно из».</summary>
    public const string ForkWait = "ждёт выбора игрока";

    /// <summary>Группе делать нечего, пока игрок не выберет: «ждёт выбора игрока: Ник — X или Y»; выбирать нечего — null.</summary>
    public static string? ChoiceWait(IEnumerable<QuestFacts> members)
        => members.SelectMany(m => m.Choices.Values).Where(a => a.StartsWith(ForkWait)).Distinct().ToList() is { Count: > 0 } asks ? string.Join("; ", asks) + " — выберите в строке очереди" : null;

    // Взято, а шага в плане нет: не сделал — сдавать без него нельзя
    private const string NoStep = "взято, а шага нет";

    // Шаг держит стадию: готов или отложен на время (бот к нему вернётся сам)
    private static bool Counts(QuestFacts m, TeamStep s) => s.Ready || m.Held.Any(h => (h.Id == s.Quest || h.Id == s.Root) && h.Until is not null);

    private static int IndexOf(IReadOnlyList<TeamStep> steps, TeamStep step)
    {
        for (var i = 0; i < steps.Count; i++)
            if (ReferenceEquals(steps[i], step))
                return i;
        return -1;
    }

    /// <summary>Роли участников в шаге <paramref name="chosen"/> (ключ задания и стадия).</summary>
    public static IReadOnlyList<TeamRole> Roles(IReadOnlyList<QuestFacts> members, TeamStep chosen)
        => members.Select(m =>
        {
            var root = chosen.Root;
            var step = m.StepOf(root);
            uint? code = m.Refused.TryGetValue(root, out var c) ? c : null;
            var same = step is not null && TeamStep.Compare(step, chosen) == 0;
            if (same && step!.Ready)
                return new TeamRole(m.Nick, TeamRoleKind.Need, null) { Progress = step.Progress, Targets = step.Targets };
            if (m.Held.FirstOrDefault(h => h.Id == root || h.Id == step?.Quest) is { } held)
                return new TeamRole(m.Nick, TeamRoleKind.Cannot, held.Why);
            if (step is { Ready: false } && TeamStep.Compare(step, chosen) <= 0)
                return new TeamRole(m.Nick, TeamRoleKind.Cannot, "шаг пока не сделать");
            if (code is JournalFull or JournalFull2)
                return new TeamRole(m.Nick, TeamRoleKind.Cannot, QuestRefusals.Text(code.Value));
            // «Сделал» — только кто ушёл дальше этой стадии; взято, а шага нет — не сделал (отстал или бот не знает, как делать)
            if (step is not null && TeamStep.Compare(step, chosen) > 0)
                return new TeamRole(m.Nick, TeamRoleKind.Done, null);
            if (step is not null || m.Journal.Contains(root) && !m.Waits)
                return new TeamRole(m.Nick, TeamRoleKind.Cannot, NoStep);
            return new TeamRole(m.Nick, TeamRoleKind.Help, code is { } refused ? QuestRefusals.Text(refused) : null);
        }).ToList();
}
