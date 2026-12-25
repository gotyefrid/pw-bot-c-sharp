using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.World;

namespace Notes.Core.Control;

/// <summary>
/// Что знает страница об очереди персонажа: очередь, цепочки, сданное и взятое, «Доступные» игры, карточки и метка локации. Бот
/// стоит — состояние строк страница считает сама по этим фактам; работает — берёт и заметки бота (<see cref="QuestQueue.Notes"/>).
/// </summary>
/// <param name="Chains">Цепочки; null — на сервере их нет или ещё читаются: строка — само задание.</param>
/// <param name="Done">Сданные (и сделанные «по журналу»).</param>
/// <param name="Taken">Номера заданий в журнале.</param>
/// <param name="Offered">Номера из «Доступных» игры — можно взять.</param>
/// <param name="Elsewhere">Задание в другой локации — её название; в мире или не знаем — null.</param>
/// <param name="Never">Название в «не брать».</param>
/// <param name="Doing">Звено, которое бот делает сейчас (его шаг); бот стоит — null.</param>
/// <param name="Progress">Ход цели взятого задания одной строкой («Мотыль: 6 из 10», «готов к сдаче»); не знаем — null.</param>
public sealed record QueueFacts(QuestQueue Queue, QuestChains? Chains, int? Class, int Level, ISet<int> Done, ISet<int> Taken, ISet<int> Offered,
    Func<int, QuestCard?> Card, Func<int, string?> Elsewhere, Func<string, bool> Never, bool Running, DateTime Now, int? Doing = null,
    Func<int, string?>? Progress = null)
{
    /// <summary>
    /// Текущее подзадание взятого задания (самое глубокое в журнале; <see cref="QueueJson.CurrentPart"/>): его имя игра показывает в
    /// журнале, имя родителя — мелко рядом. null — подзаданий нет или не знаем.
    /// </summary>
    public Func<int, QuestInfo?>? Current { get; init; }

    /// <summary>Ник персонажа: выбор в очереди (<see cref="QuestQueueState.Picks"/>) у каждого свой.</summary>
    public string Nick { get; init; } = "";

    /// <summary>Сданные и взятые вместе с выбранными ветками — по ним цепочки, как у бота.</summary>
    public HashSet<int> Chosen => QuestChoices.Chosen(Queue.State.Picks, Nick, new HashSet<int>(Done.Concat(Taken)));

    /// <summary>Что персонажу выбирать в строке (<see cref="QuestChoices.Of"/>).</summary>
    public IReadOnlyList<QuestPick> Picks(QuestQueueRow row)
        => Circle?.Invoke(row.Id) is { } circle ? circle.Chain.RewardPick(Nick, Level, Queue.State.Picks, Card) is { } reward ? [reward] : []
            : Prepared?.Invoke(row.Id) is not null || ChainsReading ? []
            : QuestChoices.Of(Nick, row, Chains, Class, Level, new HashSet<int>(Done.Concat(Taken)), Queue.State.Picks, Card);

    /// <summary>Название предмета (tid) — для «отдать» и «получите» на кнопках выбора; null — не знаем.</summary>
    public Func<uint, string?>? ItemName { get; init; }

    /// <summary>Задание в мире, но моб цели живёт и в другой локации — её название (<see cref="QuestWhere.Inside"/>): только для плашки.</summary>
    public Func<int, string?>? Inside { get; init; }

    /// <summary>Список заданий игры ещё не готов (<see cref="Chains"/> — null, но на сервере они есть): «сделано» не говорим ни о какой строке.</summary>
    public bool ChainsReading { get; init; }

    /// <summary>Ступень культивации персонажа (<see cref="WorldState.Status"/>): код игры 14 — «никогда» или «подрастёт»; null — не прочитана.</summary>
    public int? Status { get; init; }

    /// <summary>Ход цели <see cref="Progress"/>, когда всё набрано: ровно эта строка (в остальных — названия предметов, там бывает «готов»).</summary>
    public const string ReadyText = "готов к сдаче";

    /// <summary>Уровни задания <paramref name="id"/> для показа; у подзадания <paramref name="part"/> — его (своих нет — задания).</summary>
    public QuestLevels Levels(int id, QuestInfo? part = null) => QuestLevels.Of(part?.Id ?? id, Card, id);

    /// <summary>
    /// Взятое задание <paramref name="id"/> готово к сдаче: ход цели — ровно <see cref="ReadyText"/>; хода нет — у «поговорить» (считать
    /// нечего, взято — значит готово). Из подзаданий — по текущей части (<see cref="Current"/>): «поговорить» и последняя на каждом уровне
    /// (после неё задание сдаётся); часть не последняя — не готово, как в «Все задания» (там — её цель, без «выполнено»).
    /// </summary>
    public bool Ready(int id)
    {
        if (Progress?.Invoke(id) is { } progress)
            return progress == ReadyText;
        if (Current?.Invoke(id) is { } part)
            return part.Goal == QuestGoals.Talk && LastPart(part, id);
        return Card(id)?.Quest.Goal == QuestGoals.Talk;
    }

    // Часть — последняя по карточке родителя на каждом уровне до задания id; карточки нет — не знаем, не последняя
    private bool LastPart(QuestInfo part, int id)
    {
        for (var (q, depth) = (part, 0); q.Id != id; depth++)
        {
            if (depth >= 8 || Card(q.ParentId) is not { Parts.Count: > 0 } parent || parent.Parts[parent.Parts.Count - 1].Id != q.Id)
                return false;
            q = parent.Quest;
        }
        return true;
    }

    /// <summary>Звенья строк подготовленных квестов (<see cref="Brain.Quests.PreparedQuests.Links"/>); null — все строки обычные.</summary>
    public Func<int, IReadOnlyList<int>?>? Prepared { get; init; }

    /// <summary>Строка — круг обменов (<see cref="CircleJson"/>), где в нём персонаж; null — обычная.</summary>
    public Func<int, CircleView?>? Circle { get; init; }

    /// <summary>Камни подготовленного квеста по номеру строки (<see cref="Brain.Quests.StoneSupply.Text"/>); null — не нужны или не знаем.</summary>
    public Func<int, string?>? Stones { get; init; }

    /// <summary>Проваленные (отметка в списке сданных) — для клетки «провалено».</summary>
    public ISet<int> Failed { get; init; } = new HashSet<int>();

    /// <summary>
    /// Сделанное для страницы — тем же правилом, что у бота: из списка сданных, кроме тех, что считаются по журналу (дневные,
    /// повторяемые), плюс сделанное ботом по журналу; списка сданных нет — только сделанное по журналу.
    /// </summary>
    /// <param name="nick">Чьё: в очереди группы сделанное у каждого своё.</param>
    /// <param name="byJournal">Задание считается по журналу (<see cref="QuestQueue.ByJournal"/>; лучше с запоминанием по номеру).</param>
    public static ISet<int> DoneOf(IReadOnlyList<QuestDone>? listed, QuestQueue queue, string nick, Func<int, bool> byJournal)
        => (listed ?? []).Where(d => !d.Failed && !byJournal(d.Id)).Select(d => d.Id).Concat(queue.AskedDone(nick)).ToHashSet();
}

/// <summary>Клетка участника: вид (как у <see cref="QueueJson.Member"/>), коротко, цвет и полная причина.</summary>
public sealed record QueueCell(string Kind, string Text, string Tone, string Why);

/// <summary>
/// Вкладка «Очередь» страницы заданий: строки кратко (название, состояние простыми словами, полоска цепочки), звенья — только у
/// раскрытых строк (иначе ответ раз в секунду тяжёлый); «Доступные, не в очереди» с «+ Вся цепочка» / «+ Только этот» и «взято, не в
/// очереди». Состояния: <c>act</c> — делает сейчас, <c>queued</c> — в очереди, <c>wait</c> — ждёт (уровня, выбора игрока, звена),
/// <c>stuck</c> — застряла (с «Повторить»), <c>done</c> — сделана (уйдёт при работе бота). Полоска (<c>segs</c>) — по букве на звено:
/// d — сдано, a — текущее, n — будущее, o — другая локация или за обрывом цепочки.
/// </summary>
public static class QueueJson
{
    /// <summary>Очередь: строки и сколько сделано. <paramref name="open"/> — номера раскрытых строк (их звенья — подробно).</summary>
    public static JObject Build(QueueFacts f, ICollection<int> open)
    {
        var rows = new JArray();
        var state = f.Queue.State;
        for (var i = 0; i < state.Rows.Count; i++)
            rows.Add(Row(f, state.Rows[i], i, open.Contains(state.Rows[i].Id)));
        return new JObject { ["rows"] = rows, ["doneCount"] = f.Queue.DoneCount };
    }

    /// <summary>
    /// Что у участника группы в строке очереди — для блока «Персонажи» (<paramref name="f"/> — его факты): <c>done</c> — сделано,
    /// <c>help</c> — не подходит (не его класс, игра говорит «уже сдано», «мал уровень»…): помогает, строку не держит, <c>queued</c> —
    /// взято (ход цели) или можно взять, <c>wait</c> — ждёт (почему), <c>stuck</c> — застряло. <paramref name="refused"/> — ответ игры
    /// «можно взять» по его звеньям (null — не спрашивали).
    /// </summary>
    public static (string Kind, string Text) Member(QueueFacts f, QuestQueueRow row, IReadOnlyDictionary<int, uint>? refused = null)
    {
        var cell = Status(f, row, refused);
        return (cell.Kind, cell.Why);
    }

    /// <summary>
    /// Клетка участника у строки очереди (и у задания вне очереди): <see cref="QueueCell.Kind"/> — как в <see cref="Member"/>, коротко —
    /// теми же словами и цветами, что «Все задания» (можно взять, взято 6/10, готово к сдаче, сдал, мал уровень, не его класс…), полная
    /// причина — в <see cref="QueueCell.Why"/>. <paramref name="groupLink"/> — звено строки, на котором группа (0 — не знаем): кто на
    /// другом звене — у того номер его звена.
    /// </summary>
    public static QueueCell Status(QueueFacts f, QuestQueueRow row, IReadOnlyDictionary<int, uint>? refused = null, int groupLink = 0)
    {
        if (f.Circle?.Invoke(row.Id) is { } circle)
            return CircleJson.Cell(f, row, circle, refused);
        if (Helps(f, row, refused) is { } helps)
            return helps;
        var path = PathOf(f, row);
        var links = LinksOf(f, row);
        // Своих звеньев не осталось, а чужие есть (не его класс или даются только после таких) — помогает
        if (links.Any(id => !f.Done.Contains(id)) && !links.Any(id => !f.Done.Contains(id) && Mine(f, id)))
            return new QueueCell("help", "не его класс", "", "не его класс — помогает");
        // Как у строки: до обрыва цепочки (другая локация, «не брать»), звенья не его класса — не его
        var cut = links.Select((id, i) => (id, i)).FirstOrDefault(x => x.id != row.Id && !f.Done.Contains(x.id) && !f.Taken.Contains(x.id) && Stop(f, x.id) is not null);
        var cutAt = cut.id == 0 ? links.Count : cut.i;
        var pending = links.Take(cutAt).Where(id => !f.Done.Contains(id) && Mine(f, id)).ToList();
        if (pending.Count == 0)
        {
            var (end, text) = State(f with { Running = false, Doing = null }, row, path, pending, cutAt < links.Count ? Stop(f, links[cutAt]) : null, 0);
            return end == "done" ? new QueueCell("done", "сдал", "", text ?? "сделано") : new QueueCell(end, "ждёт", "warn", text ?? "");
        }
        var first = pending[0];
        // На другом звене цепочки, чем группа, — номер его звена
        var link = groupLink != 0 && first != groupLink && links.Count > 1 && f.Prepared?.Invoke(row.Id) is null ? $" · звено {links.ToList().IndexOf(first) + 1}" : "";
        if (!f.Taken.Contains(first) && f.Failed.Contains(first) && !f.Offered.Contains(first) && refused?.TryGetValue(first, out var again) != true)
            return new QueueCell("wait", "провалено" + link, "red", $"{Title(f, first)}: провалено");
        if (!f.Taken.Contains(first) && refused is not null && refused.TryGetValue(first, out var code) && QuestRefusals.Text(code, f.Card(first)) is { } no)
        {
            var (word, tone) = TeamJson.Refusal(code);
            return QuestRefusals.Never(code, f.Status, f.Card(first)) ? new QueueCell("help", word + link, tone, $"{Title(f, first)}: {no} — помогает")
                : new QueueCell("wait", word + link, tone, $"{Title(f, first)}: {no}");
        }
        var offered = refused is null ? f.Offered : new HashSet<int>(f.Offered.Concat(refused.Where(r => r.Value == QuestRefusals.Allowed).Select(r => r.Key)));
        var (kind, why) = State(f with { Offered = offered, Running = false, Doing = null }, row, path, pending, null, 0);
        why ??= "";
        kind = kind == "act" ? "queued" : kind;
        // Слово — по состоянию задания (ход цели), а не по тексту причины: в нём название задания («Приготовить варенье»)
        var taken = pending.FirstOrDefault(f.Taken.Contains);
        var progress = taken == 0 ? null : f.Progress?.Invoke(taken);
        var (shortText, shortTone) = kind switch
        {
            "stuck" => ("застряла", "red"),
            "queued" when taken != 0 && f.Ready(taken) => ("готово к сдаче", "ok"),
            "queued" when progress is not null && System.Text.RegularExpressions.Regex.Match(progress, @"(\d+) из (\d+)") is { Success: true } m
                => ($"взято {m.Groups[1].Value}/{m.Groups[2].Value}", "warn"),
            "queued" when taken != 0 => ("взято", ""),
            "queued" when why == "можно взять" => ("можно взять", "blue"),
            "queued" => ("придёт само", ""),
            _ when why.StartsWith("ждёт ") && why.EndsWith(" уровня") => ("мал уровень", "red"),
            _ when why.StartsWith("ждёт выбора") => ("ждёт выбора", "warn"),
            _ when why.StartsWith("игра пока не даёт") => ("пока не даёт", ""),
            _ => ("ждёт", "warn"),
        };
        return new QueueCell(kind, shortText + link, shortTone, f.Stones?.Invoke(row.Id) is { } stones ? $"{why} · {stones}" : why);
    }

    // Подготовленный квест в группе: не по уровню или сегодня игра его уже не даёт — помогает, строку не держит (как у бота); взятый — его.
    // null — нужен или строка обычная
    private static QueueCell? Helps(QueueFacts f, QuestQueueRow row, IReadOnlyDictionary<int, uint>? refused)
    {
        if (f.Prepared?.Invoke(row.Id) is not { Count: > 0 } links || links.Any(f.Taken.Contains) || f.Queue.IsStuck(links[links.Count - 1], f.Now))
            return null;
        var id = links[links.Count - 1];
        var card = f.Card(id);
        uint? code = card?.MinLevel > f.Level ? 7u : card?.MaxLevel is > 0 and var max && max < f.Level ? 8u
            : refused?.TryGetValue(id, out var no) == true ? no : null;
        if (code is { } known && (known == 7 || QuestRefusals.NotToday(known)))
            return new QueueCell("help", TeamJson.Refusal(known).Text, "", $"{Title(f, id)}: {QuestRefusals.Text(known, card)} — помогает");
        return code is null && f.Offered.Count > 0 && !f.Offered.Contains(id) ? new QueueCell("help", "не дают", "", $"{Title(f, id)}: игра сейчас не даёт — помогает") : null;
    }

    /// <summary>
    /// Кто держит строку (из-за кого группа ждёт или не сдаёт): ждёт или застрял; у остальных стадия дальше (взяли — он ещё нет, готово —
    /// он не выполнил). Сдавшие и помогающие не держат.
    /// </summary>
    public static IReadOnlyList<bool> Holders(IReadOnlyList<QueueCell?> cells)
    {
        static int Stage(QueueCell c) => c.Text.StartsWith("готово") || c.Text == CircleJson.AtFinal ? 2 : c.Text.StartsWith("взято") ? 1 : 0;
        var active = cells.Where(c => c is { Kind: "queued" }).Select(c => Stage(c!)).DefaultIfEmpty(0).Max();
        return cells.Select(c => c is { Kind: "wait" or "stuck" } || c is { Kind: "queued" } q && Stage(q) < active).ToList();
    }

    /// <summary>
    /// Строка ждёт выбора игрока (ветки или варианта «одно из»; заметка «ждёт выбора игрока: Ник — X или Y»): держат её только те, чей выбор нужен; другая
    /// заметка — null (держат по клеткам, <see cref="Holders"/>).
    /// </summary>
    public static IReadOnlyList<bool>? ForkHolders(string? note, IReadOnlyList<string> nicks)
        => note is not null && note.StartsWith(Notes.Core.Brain.Team.TeamPlanner.ForkWait) ? nicks.Select(n => note.Contains($": {n} — ")).ToList() : null;

    // Звено — дело персонажа: взято, игра даёт или его класс до него дойдёт (как у бота в группе)
    private static bool Mine(QueueFacts f, int id)
        => f.Taken.Contains(id) || f.Offered.Contains(id) || f.Chains?.CanReach(id, f.Class, f.Done) != false;

    /// <summary>
    /// Состояние строки очереди у группы, когда персонаж страницы (<paramref name="lead"/>) в ней только помогает или своё уже сделал, —
    /// по первому участнику, у кого в ней есть дело («Бета: можно взять»), а не «пока не даёт» по тому, кому она не нужна.
    /// <paramref name="cells"/> — клетки участников <paramref name="nicks"/>.
    /// </summary>
    public static void GroupState(JObject row, JArray cells, IReadOnlyList<string> nicks, string lead)
    {
        static bool Busy(JToken c) => (string?)c["kind"] is "queued" or "wait" or "stuck";
        var at = nicks.ToList().FindIndex(n => string.Equals(n, lead, StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at >= cells.Count || (string?)cells[at]["kind"] is not ("help" or "done") || cells.FirstOrDefault(Busy) is not { } cell)
            return;
        row["state"] = cell["kind"];
        row["why"] = $"{nicks[cells.IndexOf(cell)]}: {(string?)cell["why"] ?? (string?)cell["text"]}";
    }

    /// <summary>
    /// Номер звена строки, на котором персонаж (первое своё несделанное, с 0), и сколько в строке звеньев; своих несделанных нет — null.
    /// </summary>
    public static (int Index, int Count)? LinkIndex(QueueFacts f, QuestQueueRow row)
    {
        if (f.Circle?.Invoke(row.Id) is not null)
            return null;
        // Варианты подготовленного квеста — не звенья цепочки: никто не отстал
        if (f.Prepared?.Invoke(row.Id) is not null)
            return Helps(f, row, null) is null && CurrentLink(f, row) != 0 ? (0, 1) : null;
        var links = LinksOf(f, row).ToList();
        var at = links.FindIndex(id => !f.Done.Contains(id) && Mine(f, id));
        return at < 0 ? null : (at, links.Count);
    }

    /// <summary>
    /// Строка-цепочка группы, где кто-то отстал на звено: отставшие — «… · звено N из M» и держат строку (их дотягивают), ушедшие вперёд —
    /// «впереди · звено K» (ждут, своё не делают). Все на одном звене — клетки как есть, никто не отстал.
    /// </summary>
    public static (IReadOnlyList<QueueCell?> Cells, IReadOnlyList<bool> Lagging) Lag(IReadOnlyList<QueueCell?> cells,
        IReadOnlyList<(int Index, int Count)?> at, IReadOnlyList<string> nicks)
    {
        var known = at.OfType<(int Index, int Count)>().ToList();
        if (known.Count == 0 || known.Min(a => a.Index) == known.Max(a => a.Index))
            return (cells, cells.Select(_ => false).ToList());
        var first = known.Min(a => a.Index);
        var lagging = at.Select(a => a?.Index == first).ToList();
        var text = $"дотягиваем {string.Join(", ", nicks.Where((_, i) => lagging[i]))}: звено {first + 1} из {known[0].Count}";
        return (cells.Select((c, i) => c is null || at[i] is not { } a ? c
            : a.Index == first ? c with { Text = $"{c.Text} · звено {first + 1} из {a.Count}", Why = $"{text} — {c.Why}" }
            : c with { Kind = "help", Text = $"впереди · звено {a.Index + 1}", Tone = "", Why = $"ушёл вперёд (звено {a.Index + 1}), своё не делает — {text}" }).ToList(),
            lagging);
    }

    /// <summary>Звено строки, на котором персонаж (первое своё несделанное); таких нет — 0.</summary>
    public static int CurrentLink(QueueFacts f, QuestQueueRow row)
        => LinksOf(f, row).FirstOrDefault(id => !f.Done.Contains(id) && Mine(f, id));

    /// <summary>Первые несделанные звенья строк очереди у персонажа (<paramref name="f"/> — его факты), кроме взятых: их спросить у игры «можно взять».</summary>
    public static IReadOnlyList<int> FirstLinks(QueueFacts f)
        => f.Queue.State.Rows.Select(row => CurrentLink(f, row))
            .Where(id => id != 0 && !f.Taken.Contains(id)).Distinct().ToList();

    /// <summary>
    /// Текущее подзадание взятого задания <paramref name="id"/>: идём вниз по журналу (подзадание подзадания…); подзаданий нет — null.
    /// Его имя игра показывает в журнале вместо имени родителя.
    /// </summary>
    public static QuestInfo? CurrentPart(IReadOnlyList<QuestInfo> journal, int id)
    {
        QuestInfo? part = null;
        for (var (at, depth) = (id, 0); depth < 8 && journal.FirstOrDefault(q => q.ParentId == at && q.Id != at) is { } child; depth++)
            (part, at) = (child, child.Id);
        return part;
    }

    /// <summary>Звенья строки по сданному и взятому — как у бота.</summary>
    public static QuestChain? PathOf(QueueFacts f, QuestQueueRow row)
        => f.Prepared?.Invoke(row.Id) is null && row.Chain && f.Chains is { } chains ? chains.Path(row.Id, f.Class, f.Chosen) : null;

    // Все звенья строки: подготовленный квест — по уровню и взятым, цепочка — по пути, иначе само задание
    private static IReadOnlyList<int> LinksOf(QueueFacts f, QuestQueueRow row) => f.Prepared?.Invoke(row.Id) ?? PathOf(f, row)?.Links ?? [row.Id];

    private static JObject Row(QueueFacts f, QuestQueueRow row, int index, bool open)
    {
        if (f.Circle?.Invoke(row.Id) is { } circle)
            return CircleJson.Row(f, row, circle, open);
        var path = PathOf(f, row);
        var links = LinksOf(f, row);
        // Обрыв цепочки: звено в другой локации или в «не брать» (кроме самого задания строки и взятого)
        var cut = links.Select((id, i) => (id, i)).FirstOrDefault(x => x.id != row.Id && !f.Done.Contains(x.id) && !f.Taken.Contains(x.id) && Stop(f, x.id) is not null);
        var cutAt = cut.id == 0 ? links.Count : cut.i;
        var pending = links.Take(cutAt).Where(id => !f.Done.Contains(id)).ToList();
        var current = pending.FirstOrDefault();
        var (kind, why) = State(f, row, path, pending, cutAt < links.Count ? Stop(f, links[cutAt]) : null, index);

        // Взятое с подзаданиями — имя текущего подзадания, как в журнале игры; родитель — мелко рядом
        var part = current != 0 && f.Taken.Contains(current) ? f.Current?.Invoke(current) : null;
        // Подготовленный квест — вариант, который делаем сейчас, а не номер, которым строку добавили
        var ready = f.Prepared?.Invoke(row.Id) is not null;
        var shown = ready && current != 0 ? current : row.Id;
        var stones = ready && kind != "stuck" && Helps(f, row, null) is null ? f.Stones?.Invoke(row.Id) : null;
        var view = new JObject
        {
            ["id"] = row.Id,
            ["name"] = part is not null ? Name(part) : Name(f, shown),
            ["partOf"] = part is not null ? Name(f, current) : null,
            ["lv"] = (part is not null ? f.Levels(current, part) : f.Levels(shown)).Label,
            ["chain"] = path is not null,
            ["n"] = current == 0 ? links.Count : links.ToList().IndexOf(current) + 1,
            ["of"] = links.Count,
            ["state"] = kind,
            ["why"] = why,
            // Та же нехватка уже в причине — не повторяем
            ["stones"] = stones is not null && why?.Contains(stones) != true ? stones : null,
            // Другая локация — по тому, чьё название в строке: у подзадания своя
            ["other"] = f.Elsewhere(part?.Id ?? row.Id),
            ["inside"] = f.Inside?.Invoke(part?.Id ?? row.Id),
            ["cat"] = Cat(f.Card(row.Id)),
        };
        if (path is not null && links.Count > 1)
            view["segs"] = new string(links.Select((id, i) => f.Done.Contains(id) ? 'd' : i >= cutAt || f.Elsewhere(id) is not null ? 'o' : id == current ? 'a' : 'n').ToArray());
        if (PicksOf(f, row) is { Count: > 0 } picks)
            view["picks"] = picks;
        if (!open)
            return view;

        view["links"] = new JArray(links.Select((id, i) => new JObject
        {
            ["id"] = id,
            ["name"] = Name(f, id),
            ["lv"] = f.Levels(id).Label,
            ["s"] = f.Done.Contains(id) ? "done" : i >= cutAt ? "cut" : id == current ? "act" : f.Elsewhere(id) is not null ? "other" : "next",
            ["where"] = f.Elsewhere(id),
            ["inside"] = f.Inside?.Invoke(id),
        }));
        // Сбоку от цепочки (тупики и «любой из» в прошлом) — поставить в очередь отдельной строкой игрок может любой
        var choices = path?.Side ?? [];
        if (choices.Count > 0)
            view["choices"] = new JArray(QuestLevels.Sort(choices, id => f.Levels(id), id => Name(f, id)).Select(id => new JObject { ["id"] = id, ["name"] = Name(f, id), ["lv"] = f.Levels(id).Label, ["where"] = f.Elsewhere(id), ["inside"] = f.Inside?.Invoke(id) }));
        return view;
    }

    /// <summary>
    /// Кнопки выбора в строке: у каждого выбора — чей (<c>nick</c>), в каком задании (<c>name</c>, у развилки — нет) и варианты
    /// (<c>options</c>: номер, название, уровень, место, <c>picked</c> — выбран сейчас, <c>info</c> — цель, для подсказки, <c>lines</c> — под названием:
    /// что отдать, что получите, «бот сам не сделает»).
    /// </summary>
    public static JArray PicksOf(QueueFacts f, QuestQueueRow row)
        => new(f.Picks(row).Select(p => new JObject
        {
            ["nick"] = p.Nick,
            ["name"] = p.Reward ? "Награда за круг" : p.Part ? Name(f, p.Quest) : null,
            // Варианты «одно из» — в порядке окна NPC, ветки — по уровню
            ["options"] = new JArray((p.Part ? p.Options : QuestLevels.Sort(p.Options, id => f.Levels(id), id => Name(f, id))).Select(id => p.Reward
                ? new JObject { ["id"] = id, ["name"] = f.ItemName?.Invoke((uint)id) ?? $"предмет {id}", ["picked"] = id == p.Id } : new JObject
            {
                ["id"] = id, ["name"] = Name(f, id), ["lv"] = f.Levels(id).Label, ["where"] = f.Elsewhere(id), ["inside"] = f.Inside?.Invoke(id),
                ["picked"] = id == p.Id, ["info"] = f.Card(id) is { } card ? $"цель: {QuestGoals.Text(card.Quest.Goal)}" : null,
                ["lines"] = new JArray(Lines(f, f.Card(id))),
            })),
        }));

    // Чем варианты отличаются (названия бывают одинаковые): что отдать, что получите, умеет ли бот
    private static IEnumerable<string> Lines(QueueFacts f, QuestCard? card)
    {
        if (card is null)
            yield break;
        string Item(uint tid, int count) => (f.ItemName?.Invoke(tid) ?? $"предмет {tid}") + (count > 1 ? $" ×{count}" : "");
        static string? Number(int? n, string what) => n > 0 ? $"{n.Value.ToString("#,0", Spaced)} {what}" : null;
        // Предмет для взятия и цель «собрать» бывают одним и тем же
        var give = (card.NeedItems ?? []).Concat(card.Quest.Items).GroupBy(i => i.Tid).Select(g => Item(g.Key, g.Max(i => i.Need)))
            .Prepend(Number(card.Price, "монет")).OfType<string>().ToList();
        if (give.Count > 0)
            yield return $"нужно: {string.Join(", ", give)}";
        var things = (card.Quest.RewardChoices ?? []).Where(c => c.Count > 0).Select(c => string.Join(" + ", c.Select(r => Item(r.Tid, r.Count)))).ToList();
        var get = new[] { things.Count > 0 ? string.Join(" или ", things) : null, Number(card.Award?.Money, "монет"), Number(card.Award?.Exp, "опыта"),
            Number(card.Award?.Spirit, "духа"), Number(card.Award?.Reputation, "репутации") }.OfType<string>().ToList();
        if (get.Count > 0)
            yield return $"получите: {string.Join(", ", get)}";
        if (QuestRules.CannotDo(card.Quest, NoRules) is not null)
            yield return "бот сам не сделает";
    }

    private static readonly System.Globalization.NumberFormatInfo Spaced = new() { NumberGroupSeparator = " " };

    private static readonly Settings.QuestSettings NoRules = new();

    // Состояние строки и почему — простыми словами
    private static (string Kind, string? Why) State(QueueFacts f, QuestQueueRow row, QuestChain? path, List<int> pending, string? cut, int index)
    {
        if (pending.Count == 0 && f.ChainsReading)
            return ("wait", "игра ещё грузит список заданий");
        if (pending.Count == 0)
            return path is { End: QuestChainEnd.Fork } fork ? ("wait", $"ждёт выбора: дальше {string.Join(" или ", fork.Branches.Select(id => Title(f, id)))} — выберите в строке")
                : cut is not null ? ("wait", $"дальше {cut} — добавьте его отдельной строкой")
                : ("done", "сделано");
        var stuck = pending.Select(id => f.Queue.Stuck.TryGetValue(id, out var s) && f.Queue.IsStuck(id, f.Now) ? s : null).FirstOrDefault(s => s is not null);
        if (stuck is not null)
            return ("stuck", "застряла: " + (f.Running ? stuck.Why : QuestStuck.Stopped(stuck.Why)) + (stuck.Until is { } until ? $", повтор в {until.ToLocalTime():HH:mm}" : ""));
        if (f.Doing is { } doing && pending.Contains(doing))
            return ("act", f.Progress?.Invoke(doing) ?? "делаю");
        if (f.Running && f.Queue.Notes.TryGetValue(row.Id, out var note))
            return ("wait", note);
        var first = pending[0];
        if (pending.FirstOrDefault(f.Taken.Contains) is var taken and not 0)
            // «Поговорить» (и последняя часть «поговорить») считать нечего: взято — значит готово к сдаче
            return ("queued", (f.Progress?.Invoke(taken) ?? (f.Ready(taken) ? "готово к сдаче" : null)) is { } progress
                ? $"{Title(f, taken)}: {progress}" : $"{Title(f, taken)} — взято");
        var card = f.Card(first);
        if (card is { Quest.Options.Count: > 0 } && !(card.MinLevel > f.Level) && f.Picks(row).FirstOrDefault(p => p.Id == 0 && p.Part && p.Quest == first) is { } ask)
            return ("wait", $"ждёт выбора: {string.Join(" или ", ask.Options.Select(id => Title(f, id)))} — выберите в строке");
        if (card is not null && !(card.MinLevel > f.Level) && QuestChoices.NoneFits(card.Quest, f.Card, f.Class, f.Level) is { } none)
            return ("wait", none);
        if (QuestChoices.Owner(first, f.Card) is var owner && owner != first)
            return ("wait", $"это вариант задания {Title(f, owner)} — уберите строку и добавьте его");
        if (f.Offered.Contains(first) || pending.Any(f.Offered.Contains))
            return ("queued", "можно взять");
        if (card?.MinLevel is > 0 and var min && min > f.Level)
            return ("wait", $"ждёт {min} уровня");
        if (path is { Side.Count: > 0 } && pending.Count > 0 && card is not null && card.Quest.GiverNpc == 0)
            return ("wait", $"ждёт выбора: {string.Join(" или ", path.Side.Select(id => Title(f, id)))} — добавьте нужный");
        if (card is null || card.Quest.GiverNpc == 0)
            return ("queued", "придёт само после прошлого звена");
        return ("wait", "игра пока не даёт взять — бот проверит при старте");
    }

    // Звено обрывает цепочку: в «не брать» или в другой локации
    private static string? Stop(QueueFacts f, int id)
        => f.Prepared?.Invoke(id) is not null ? null
            : f.Card(id) is { } card && f.Never(card.Quest.Name) ? $"{Title(f, id)} в «не брать»"
            : f.Elsewhere(id) is { } where ? $"{Title(f, id)} в другой локации ({where})"
            : null;

    /// <summary>
    /// «Попутно» по плану бота: задания, чьи шаги стоят в плане раньше первого шага главной строки (верхней, у которой в плане есть шаг),
    /// кроме того, что бот делает сейчас. Ничего — null.
    /// </summary>
    public static string? Along(QueueFacts f, IReadOnlyList<QuestPlanStep> steps, int current)
    {
        var rowOf = new Dictionary<int, int>();
        var rows = f.Queue.State.Rows;
        for (var i = rows.Count - 1; i >= 0; i--)
            foreach (var id in LinksOf(f, rows[i]))
                rowOf[id] = i;
        int? Row(QuestInfo q) => rowOf.TryGetValue(q.Id, out var r) || q.ParentId != 0 && rowOf.TryGetValue(q.ParentId, out r) ? r : null;
        if (steps.Select(s => Row(s.Quest)).Where(r => r is not null).Min() is not { } main)
            return null;
        var along = steps.TakeWhile(s => Row(s.Quest) != main).Where(s => s.Quest.Id != current && s.Quest.ParentId != current)
            .Select(s => f.Levels(s.Quest.ParentId != 0 ? s.Quest.ParentId : s.Quest.Id, s.Quest).Label is { } lv ? $"{Name(s.Quest)} {lv}" : Name(s.Quest))
            .Distinct().Take(5).ToList();
        return along.Count > 0 ? string.Join(", ", along) : null;
    }

    /// <summary>
    /// Задания вне очереди: из «Доступных» (<paramref name="available"/>, у группы — и «Доступные» остальных участников: классовое игра
    /// предлагает только своему классу) и взятые (<paramref name="taken"/>, только верхнего уровня) —
    /// с местом в цепочке (номер звена и сколько их), чтобы поставить всю цепочку от любого звена или только его. Взятое — по этапам, как
    /// в журнале игры: строка — текущее подзадание (родитель — мелко, <c>partOf</c>), у группы — и этапы других участников
    /// (<paramref name="mates"/>: их факты, взятые и «Доступные»): кто на другом подзадании того же задания — своя строка. Этапы — по номерам, не по
    /// названиям. Порядок — по уровню того, чьё название в строке (<see cref="QuestLevels.Sort{T}"/>). «+» у любой строки ставит в очередь задание целиком (<c>id</c>), <c>key</c> — ключ клеток участников.
    /// </summary>
    public static (JArray Available, JArray Taken) Outside(QueueFacts f, IEnumerable<QuestInfo> available, IEnumerable<QuestInfo> taken,
        IReadOnlyList<(QueueFacts Facts, IEnumerable<QuestInfo> Taken, IEnumerable<QuestInfo> Available)>? mates = null)
    {
        var all = (mates ?? []).Select(m => (m.Facts, m.Available)).Prepend((Facts: f, Available: available)).ToList();
        // Звенья строк — у каждого участника свои: по цепочке чужого класса у персонажа страницы продолжения нет
        var inQueue = all.SelectMany(x => f.Queue.State.Rows.SelectMany(r => LinksOf(x.Facts, r))).ToHashSet();
        // Взятое готово к сдаче: ход цели «готов…» или «поговорить» (считать нечего)
        static bool Ready(QueueFacts g, QuestInfo q) => g.Ready(q.Id) || g.Progress?.Invoke(q.Id) is null && q.Goal == QuestGoals.Talk;
        // Место в цепочке — по тому, у кого задание есть: у классового для чужого класса цепочка другая
        JObject Item(QuestInfo q, QueueFacts g)
        {
            var item = new JObject { ["id"] = q.Id, ["name"] = Name(q), ["lv"] = g.Levels(q.Id).Label, ["other"] = g.Elsewhere(q.Id), ["inside"] = g.Inside?.Invoke(q.Id), ["cat"] = Cat(g.Card(q.Id)) };
            if (g.Chains?.Path(q.Id, g.Class, new HashSet<int>(g.Done.Concat(g.Taken))) is { Links.Count: > 1 } path)
                (item["n"], item["of"]) = (path.Links.ToList().IndexOf(q.Id) + 1, path.Links.Count);
            return item;
        }

        // Этапы взятого: задание и его текущее подзадание (нет подзаданий — само задание), у кого он
        var stages = new List<(QuestInfo Root, QuestInfo? Part, List<QueueFacts> Who)>();
        void Collect(QueueFacts g, IEnumerable<QuestInfo> list)
        {
            foreach (var q in list.Where(q => q.ParentId == 0 && !inQueue.Contains(q.Id)))
            {
                var part = g.Current?.Invoke(q.Id);
                var at = stages.FindIndex(x => x.Root.Id == q.Id && x.Part?.Id == part?.Id);
                if (at < 0)
                    stages.Add((q, part, [g]));
                else
                    stages[at].Who.Add(g);
            }
        }
        Collect(f, taken);
        foreach (var (facts, list, _) in mates ?? [])
            Collect(facts, list);

        return (new JArray(QuestLevels.Sort(all.SelectMany(x => x.Available.Select(q => (Quest: q, x.Facts)))
                .Where(x => !inQueue.Contains(x.Quest.Id) && x.Quest.Name.Trim().Length > 0)
                .GroupBy(x => x.Quest.Id).Select(g => g.First())
                // Кто-то уже взял — строка одна, в «Взято»; остальным её клетки скажут «можно взять»
                .Where(x => stages.All(s => s.Root.Id != x.Quest.Id)), x => x.Facts.Levels(x.Quest.Id), x => Name(x.Quest)).Select(x => Item(x.Quest, x.Facts))),
            // Готовые к сдаче (у всех, кто на этом этапе) — первыми и с пометкой: бот сдаёт только из очереди, их надо добавить
            new JArray(QuestLevels.Sort(stages, x => x.Who[0].Levels(x.Root.Id, x.Part), x => Name(x.Root)).Select(x => (Stage: x, Ready: x.Who.All(g => Ready(g, x.Root)))).OrderBy(x => x.Ready ? 0 : 1).Select(x =>
            {
                var (root, part, who) = x.Stage;
                var item = Item(root, who[0]);
                if (part is not null)
                {
                    (item["name"], item["lv"], item["partOf"], item["part"]) = (Name(part), who[0].Levels(root.Id, part).Label, Name(root), part.Id);
                    item["key"] = Key(root.Id, part.Id);
                    // Другая локация — по этому подзаданию, а не по заданию целиком (там — место любой его части)
                    (item["other"], item["inside"]) = (who[0].Elsewhere(part.Id), who[0].Inside?.Invoke(part.Id));
                }
                if (x.Ready)
                    item["ready"] = true;
                return item;
            })));
    }

    /// <summary>Путь подзадания <paramref name="part"/> в дереве задания <paramref name="root"/> — <see cref="QuestCard.PartPath"/>.</summary>
    public static IReadOnlyList<int> PartPath(QueueFacts f, int root, QuestInfo part) => QuestCard.PartPath(f.Card, root, part);

    /// <summary>Ключ этапа задания для клеток участников: номер задания, у подзадания — «задание:подзадание».</summary>
    public static string Key(int root, int part) => part == 0 || part == root ? root.ToString() : $"{root}:{part}";

    /// <summary>
    /// Клетка участника у строки «не в очереди» — этапа <paramref name="part"/> задания <paramref name="root"/> (0 — само задание): он на
    /// другом подзадании этого задания — приглушённо, где он («сейчас: Мастер полетов»); иначе — как у строки очереди (<see cref="Status"/>).
    /// </summary>
    public static QueueCell OutsideCell(QueueFacts f, int root, int part, IReadOnlyDictionary<int, uint>? refused = null)
    {
        var mine = f.Taken.Contains(root) ? f.Current?.Invoke(root) : null;
        if (f.Taken.Contains(root) && (mine?.Id ?? 0) != (part == root ? 0 : part))
        {
            var name = mine is not null ? Name(mine) : Name(f, root);
            return new QueueCell("part", $"сейчас: {name}", "", $"на другом этапе этого квеста: {name}");
        }
        return Status(f, new QuestQueueRow(root, false), refused);
    }

    /// <summary>
    /// Название строки очереди у группы: этап самого отставшего (с него группа и начнёт) — звено строки, у взятого с подзаданиями — его
    /// текущее подзадание (родитель — <c>PartOf</c>), «другая локация» — по этому этапу. <c>Labels</c> — у кого этап другой (взял, но
    /// на другом подзадании или звене) — его название, над статусом в клетке; все на одном — пусто. Этапы — по номерам. Фактов нет ни
    /// у кого — null.
    /// </summary>
    public static (string Name, string? PartOf, string? Other, string? Inside, IReadOnlyList<string?> Labels, string? Level)? GroupTitle(IReadOnlyList<QueueFacts?> crew, QuestQueueRow row)
    {
        var stages = crew.Select(f =>
        {
            if (f is null || LinkIndex(f, row) is not { } at)
                return null;
            var link = CurrentLink(f, row);
            var part = f.Taken.Contains(link) ? f.Current?.Invoke(link) : null;
            // Порядок этапа: звено, потом путь подзадания по дереву карточек (не взял — раньше всех: группа начнёт с «взять»)
            IReadOnlyList<int> order = !f.Taken.Contains(link) ? [-1] : part is null ? [] : PartPath(f, link, part);
            return ((int Link, IReadOnlyList<int> Order, int LinkId, QuestInfo? Part, QueueFacts F)?)(at.Index, order, link, part, f);
        }).ToList();
        if (stages.OfType<(int Link, IReadOnlyList<int> Order, int LinkId, QuestInfo? Part, QueueFacts F)>().OrderBy(s => s.Link)
                .ThenBy(s => s.Order, QuestCard.PathOrder).FirstOrDefault() is not { F: not null } first)
            return null;
        // У подготовленного квеста номера у всех свои: этап — по месту части в дереве
        bool Same((int Link, IReadOnlyList<int> Order, int LinkId, QuestInfo? Part, QueueFacts F) s) => s.F.Prepared?.Invoke(row.Id) is not null
            ? QuestCard.PathOrder.Compare(s.Order, first.Order) == 0 : s.LinkId == first.LinkId && s.Part?.Id == first.Part?.Id
                                                                                          && s.F.Taken.Contains(s.LinkId) == first.F.Taken.Contains(first.LinkId);
        var labels = stages.Select(s => s is { } x && !Same(x) && x.F.Taken.Contains(x.LinkId)
            ? x.Part is { } p ? Name(p) : Name(x.F, x.LinkId) : null).ToList();
        return first.Part is { } part
            ? (Name(part), Name(first.F, first.LinkId), first.F.Elsewhere(part.Id), first.F.Inside?.Invoke(part.Id), labels, first.F.Levels(first.LinkId, part).Label)
            : (Name(first.F, first.LinkId), null, first.F.Elsewhere(first.LinkId), first.F.Inside?.Invoke(first.LinkId), labels, first.F.Levels(first.LinkId).Label);
    }

    /// <summary>
    /// Категория задания для страницы — раздел окна «Задания» игры: { id, name, color «#RRGGBB» } (у подзадания — верхнего); не знаем
    /// (другой сервер, неизвестный номер) — null.
    /// </summary>
    public static JObject? Cat(QuestCard? card)
        => card?.Category is { Name: { } name } c ? new JObject { ["id"] = c.Id, ["name"] = name, ["color"] = c.Color } : null;

    /// <summary>Метка категории каждому заданию списка (номер задания — в поле <paramref name="key"/>), где она известна.</summary>
    public static void AddCats(JArray? items, Func<int, QuestCard?> card, string key)
    {
        foreach (var item in items?.OfType<JObject>() ?? [])
            if (item[key]?.Type == JTokenType.Integer && Cat(card((int)item[key]!)) is { } cat)
                item["cat"] = cat;
    }

    /// <summary>
    /// Уровни заданиям списка <paramref name="key"/> блока (номер — <c>quest</c>, верхнее — <c>root</c>) — поле <c>lv</c>;
    /// <paramref name="sort"/> — и порядок по уровню (списку, где порядок — не очередь дел).
    /// </summary>
    internal static void AddLevels(JObject? block, string key, Func<int, int, QuestLevels> levels, bool sort)
    {
        if (block?[key] is not JArray items)
            return;
        QuestLevels Of(JObject i) => levels((int)i["quest"]!, (int?)i["root"] ?? 0);
        var list = items.OfType<JObject>().ToList();
        foreach (var item in list)
            item["lv"] = Of(item).Label;
        if (sort)
            block[key] = new JArray(QuestLevels.Sort(list, Of, i => (string?)i["name"] ?? (string?)i["title"] ?? (string?)i["text"]));
    }

    // Название для текстов: взятое с подзаданиями — «Подзадание» (часть «Родитель»), как в журнале игры
    private static string Title(QueueFacts f, int id)
    {
        var title = f.Card(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";
        return f.Taken.Contains(id) && f.Current?.Invoke(id) is { } part ? $"{QuestPlanner.Title(part)} (часть {title})" : title;
    }

    private static string Name(QueueFacts f, int id) => f.Card(id)?.Quest is { } q ? Name(q) : $"задание {id}";

    private static string Name(QuestInfo q) => string.IsNullOrWhiteSpace(q.Name) ? $"служебное {q.Id}" : q.Name.Trim();
}
