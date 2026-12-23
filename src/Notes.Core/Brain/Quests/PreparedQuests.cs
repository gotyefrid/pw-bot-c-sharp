using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Quests;

/// <summary>Вариант подготовленного квеста для уровней <see cref="From"/>…<see cref="To"/>: номер на каждый уровень и что принести.</summary>
/// <param name="Items">Что положить в сумку до взятия — tid, по одному.</param>
/// <param name="Ids">Номера заданий по уровню подряд, с <see cref="From"/>.</param>
public sealed record PreparedVariant(int From, int To, IReadOnlyList<uint> Items, IReadOnlyList<int> Ids)
{
    /// <summary>Номер задания для уровня <paramref name="level"/>; null — уровень не этого варианта.</summary>
    public int? IdAt(int level) => level >= From && level <= To ? Ids[level - From] : null;
}

/// <summary>Подготовленный квест: ключ (в настройках персонажа), название и подсказка для окна, варианты по уровням.</summary>
public sealed record PreparedQuest(string Key, string Title, string Hint, IReadOnlyList<PreparedVariant> Variants)
{
    /// <summary>Как добыть предметы до взятия (купить и изготовить, <see cref="StoneSupply"/>); null — кладёт игрок.</summary>
    public StoneCraft? Craft { get; init; }

    public IEnumerable<int> Ids => Variants.SelectMany(v => v.Ids);

    /// <summary>Уровень, для которого задание <paramref name="id"/>; null — не этого квеста.</summary>
    public int? LevelOf(int id) => VariantOf(id) is { } v ? v.From + v.Ids.ToList().IndexOf(id) : null;

    public PreparedVariant? VariantAt(int level) => Variants.FirstOrDefault(v => v.IdAt(level) is not null);

    /// <summary>Вариант задания <paramref name="id"/> (номер — из списка вариантов); null — не этого квеста.</summary>
    public PreparedVariant? VariantOf(int id) => Variants.FirstOrDefault(v => v.Ids.Contains(id));

    /// <summary>Уровни всех вариантов — подпись у названия.</summary>
    public string? LevelLabel => new QuestLevels(Variants.Min(v => v.From), Variants.Max(v => v.To)).Label;

    /// <summary>Уровни всех вариантов словами: «30–99 ур.».</summary>
    public string Levels => $"{Variants.Min(v => v.From)}–{Variants.Max(v => v.To)} ур.";
}

/// <summary>Предмет подготовленного квеста в сумке: сколько есть и сколько нужно до взятия.</summary>
public sealed record PreparedItem(uint Tid, int Have, int Need)
{
    public bool Missing => Have < Need;
}

/// <summary>
/// Каталог подготовленных квестов (<c>Builds/prepared-quests.jsonc</c>): только вшитый в exe, файл рядом с ботом его не подменяет.
/// Публичная сборка делает только их (<see cref="QuestGate"/>).
/// </summary>
public sealed class PreparedQuests
{
    public const string FileName = "prepared-quests.jsonc";

    private static readonly Lazy<PreparedQuests> Shared = new(() => Parse(BuildFile.Read(null, FileName)));

    /// <summary>Вшитый каталог. Испорченный файл — исключение: его ловит тест каталога, а не игрок.</summary>
    public static PreparedQuests Embedded => Shared.Value;

    private readonly IReadOnlyDictionary<string, IReadOnlyList<PreparedQuest>> _servers;

    private PreparedQuests(IReadOnlyDictionary<string, IReadOnlyList<PreparedQuest>> servers) => _servers = servers;

    /// <summary>Квесты сервера (профиль) по порядку окна; нет сервера — пусто.</summary>
    public IReadOnlyList<PreparedQuest> For(string server) => _servers.TryGetValue(server, out var quests) ? quests : [];

    public static PreparedQuests Parse(string json)
    {
        var servers = new Dictionary<string, IReadOnlyList<PreparedQuest>>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in JObject.Parse(json).Properties())
        {
            var quests = ((JArray)server.Value).Children<JObject>().Select(ParseQuest).ToList();
            if (quests.GroupBy(q => q.Key).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new FormatException($"{server.Name}: ключ {twice.Key} дважды");
            if (quests.SelectMany(q => q.Ids).GroupBy(id => id).FirstOrDefault(g => g.Count() > 1) is { } same)
                throw new FormatException($"{server.Name}: задание {same.Key} дважды");
            servers[server.Name] = quests;
        }
        return new PreparedQuests(servers);
    }

    private static PreparedQuest ParseQuest(JObject o)
    {
        var key = (string?)o["key"] is { Length: > 0 } k ? k : throw new FormatException("у квеста нет key");
        var variants = (o["variants"] as JArray)?.Children<JObject>().Select(v => ParseVariant(v, key)).ToList() ?? [];
        if (variants.Count == 0)
            throw new FormatException($"{key}: нет variants");
        return new PreparedQuest(key, (string?)o["title"] ?? key, (string?)o["hint"] ?? "", variants)
            { Craft = o["craft"] is JObject craft ? StoneCraft.Parse(craft, key) : null };
    }

    private static PreparedVariant ParseVariant(JObject o, string key)
    {
        var levels = o["levels"]?.Values<int>().ToList() ?? [];
        var ids = o["ids"]?.Values<int>().ToList() ?? [];
        if (levels.Count != 2 || levels[0] > levels[1])
            throw new FormatException($"{key}: levels — [с, по]");
        if (ids.Count != levels[1] - levels[0] + 1)
            throw new FormatException($"{key}: уровней {levels[0]}–{levels[1]}, а номеров {ids.Count}");
        return new PreparedVariant(levels[0], levels[1], o["items"]?.Values<uint>().ToList() ?? [], ids);
    }

    /// <summary>
    /// Что бот не продаёт и не убирает в банк: предметы всех вариантов включённых квестов <paramref name="keys"/> (на любом сервере —
    /// ключи у квестов свои). Пусто — беречь нечего.
    /// </summary>
    public IReadOnlyCollection<uint> Kept(IEnumerable<string> keys)
    {
        var on = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // С добычей — и камни ниже нужного: из них бот делает нужные
        return _servers.Values.SelectMany(q => q).Where(q => on.Contains(q.Key))
            .SelectMany(q => q.Variants.SelectMany(v => v.Items).Concat(q.Craft?.Chains.SelectMany(c => c.Tids) ?? [])).ToHashSet();
    }

    /// <summary>
    /// Что беречь от продажи и банка у персонажа: в публичной сборке — камни его включённых квестов, в полной — камни всех квестов
    /// каталога (в очереди ли квест, здесь не знаем).
    /// </summary>
    public static IReadOnlyCollection<uint> Kept(QuestSettings quests)
    {
        var keys = QuestGate.PublicEdition ? quests.Prepared : Embedded._servers.Values.SelectMany(q => q).Select(q => q.Key).ToList();
        // Спрашивают на каждый предмет сумки каждый ход — помним последний ответ
        var key = string.Join("|", keys);
        var last = _kept;
        if (last?.Item1 != key)
            _kept = last = Tuple.Create(key, Embedded.Kept(keys));
        return last!.Item2;
    }

    // Один объект: читают без замка из ботов разных вкладок
    private static Tuple<string, IReadOnlyCollection<uint>>? _kept;

    /// <summary>
    /// Очередь к «Старт»: включённые квесты <paramref name="enabled"/> по порядку каталога, номера — <see cref="Todo"/> (пусто: уровень не
    /// из вариантов — первый: бот скажет, для каких уровней квест). Прежние строки убираются: очередь — ровно переключатели вкладки.
    /// </summary>
    public static void Fill(QuestQueue queue, IReadOnlyList<PreparedQuest> quests, IReadOnlyCollection<string> enabled, IReadOnlyList<QuestInfo>? journal, int level)
    {
        queue.Clear();
        foreach (var quest in quests.Where(q => enabled.Contains(q.Key, StringComparer.OrdinalIgnoreCase)))
            foreach (var id in Todo(quest, journal, level).DefaultIfEmpty(quest.Ids.First()))
                queue.Add(id, false, row => [row.Id], i => $"«{quest.Title}» ({i})");
    }

    /// <summary>
    /// Какие номера делать, по порядку: сначала взятые (<see cref="Taken"/>, любого уровня — повысил уровень, а старый висит), потом — для
    /// уровня <paramref name="level"/>. Даст ли игра второй, пока взят первый, решает её проверка «можно взять».
    /// </summary>
    public static IReadOnlyList<int> Todo(PreparedQuest quest, IReadOnlyList<QuestInfo>? journal, int level)
        => Taken(quest, journal).Concat(quest.VariantAt(level)?.IdAt(level) is { } id ? [id] : []).Distinct().ToList();

    /// <summary>Какие варианты взяты сейчас (сами или подзадание в журнале), по порядку уровней.</summary>
    public static IReadOnlyList<int> Taken(PreparedQuest quest, IReadOnlyList<QuestInfo>? journal)
    {
        var tops = journal?.Select(q => Top(q, journal)).ToHashSet() ?? [];
        return quest.Ids.Where(tops.Contains).ToList();
    }

    /// <summary>Просит ли нынешняя часть взятого варианта <paramref name="id"/> его предметы: отдал торговцу — уже нет.</summary>
    public static bool Asks(PreparedQuest quest, int id, IReadOnlyList<QuestInfo> journal)
        => journal.Any(q => Top(q, journal) == id && q.Items.Any(t => quest.VariantOf(id)!.Items.Contains(t.Tid)));

    /// <summary>
    /// Предметы варианта задания <paramref name="id"/> в сумке <paramref name="w"/>: сколько есть и сколько нужно — список, а не
    /// текст: по нему окно пишет, чего не хватает, а потом бот сможет докупить. Задание не из каталога — пусто.
    /// </summary>
    public static IReadOnlyList<PreparedItem> Items(PreparedQuest quest, int id, WorldState w)
        => quest.VariantOf(id)?.Items.Select(tid => new PreparedItem(tid, w.Inventory.Where(i => i.Tid == tid).Sum(i => i.Count), 1)).ToList() ?? [];

    /// <summary>Верхнее задание взятого: по родителям в журнале; родителя в журнале нет — его номер.</summary>
    public static int Top(QuestInfo q, IReadOnlyList<QuestInfo> journal)
    {
        for (var depth = 0; q.ParentId != 0 && depth < 8; depth++)
        {
            if (journal.FirstOrDefault(p => p.Id == q.ParentId) is not { } parent)
                return q.ParentId;
            q = parent;
        }
        return q.Id;
    }
}
