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

/// <summary>Подготовленный квест: ключ, название для лога, варианты по уровням.</summary>
public sealed record PreparedQuest(string Key, string Title, IReadOnlyList<PreparedVariant> Variants)
{
    /// <summary>Как добыть предметы до взятия (купить и изготовить, <see cref="StoneSupply"/>); null — кладёт игрок.</summary>
    public StoneCraft? Craft { get; init; }

    /// <summary>Круг обменов по предметам («Гео») вместо вариантов по уровням (<see cref="Variants"/> тогда пуст); null — обычный.</summary>
    public ItemChain? Chain { get; init; }

    public IEnumerable<int> Ids => Chain?.Ids ?? Variants.SelectMany(v => v.Ids);

    /// <summary>Задание — этого квеста: вариант или звено круга.</summary>
    public bool Has(int id) => Chain?.Ids.Contains(id) ?? VariantOf(id) is not null;

    /// <summary>Квест для этого уровня.</summary>
    public bool Fits(int level) => Chain is { } chain ? level >= chain.MinLevel && level <= chain.MaxLevel : VariantAt(level) is not null;

    /// <summary>Общий номер квеста в группе: у участников разных уровней варианты разные, а дело одно.</summary>
    public int Common => Chain?.Open ?? Variants[0].Ids[0];

    /// <summary>Предметы всех вариантов, а с добычей — и камни ниже нужных: из них бот делает нужные.</summary>
    public IEnumerable<uint> Stones => Variants.SelectMany(v => v.Items).Concat(Craft?.Chains.SelectMany(c => c.Tids) ?? []);

    /// <summary>Уровень, для которого задание <paramref name="id"/>; null — не этого квеста.</summary>
    public int? LevelOf(int id) => VariantOf(id) is { } v ? v.From + v.Ids.ToList().IndexOf(id) : null;

    public PreparedVariant? VariantAt(int level) => Variants.FirstOrDefault(v => v.IdAt(level) is not null);

    /// <summary>Вариант задания <paramref name="id"/> (номер — из списка вариантов); null — не этого квеста.</summary>
    public PreparedVariant? VariantOf(int id) => Variants.FirstOrDefault(v => v.Ids.Contains(id));

    /// <summary>Уровни всех вариантов — подпись у названия.</summary>
    public QuestLevels Levels => Chain is { } chain ? new(chain.MinLevel, chain.MaxLevel) : new(Variants.Min(v => v.From), Variants.Max(v => v.To));
}

/// <summary>Предмет подготовленного квеста в сумке: сколько есть и сколько нужно до взятия.</summary>
public sealed record PreparedItem(uint Tid, int Have, int Need)
{
    public bool Missing => Have < Need;
}

/// <summary>
/// Каталог подготовленных квестов (<c>Builds/prepared-quests.jsonc</c>): только вшитый в exe, файл рядом с ботом его не подменяет.
/// Такой квест — обычная строка очереди, но до взятия бот сам выбирает вариант по уровню и добывает предметы.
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
            // Имя другого сервера выше по файлу — квесты те же
            if (server.Value.Type == JTokenType.String)
            {
                servers[server.Name] = servers.TryGetValue((string)server.Value!, out var shared) ? shared
                    : throw new FormatException($"{server.Name}: нет сервера {server.Value} выше по файлу");
                continue;
            }
            // То же, но круг доступен до другого уровня или называется в игре иначе
            if (server.Value is JObject like)
            {
                var name = (string?)like["like"] ?? "";
                var from = servers.TryGetValue(name, out var others) ? others : throw new FormatException($"{server.Name}: нет сервера {name} выше по файлу");
                servers[server.Name] = from.Select(q => (string?)like["title"]?[q.Key] is { } title ? q with { Title = title } : q).Select(q => q.Chain is { } chain && (int?)like["maxLevel"]?[q.Key] is { } max ? q with { Chain = chain with { MaxLevel = max } } : q).ToList();
                continue;
            }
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
        if (o["chain"] is JObject chain)
            return new PreparedQuest(key, (string?)o["title"] ?? key, []) { Chain = ItemChain.Parse(chain, key) };
        var variants = (o["variants"] as JArray)?.Children<JObject>().Select(v => ParseVariant(v, key)).ToList() ?? [];
        if (variants.Count == 0)
            throw new FormatException($"{key}: нет variants");
        return new PreparedQuest(key, (string?)o["title"] ?? key, variants)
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
    /// Какие номера делать, по порядку: сначала взятые (<see cref="Taken"/>, любого уровня — повысил уровень, а старый висит), потом — для
    /// уровня <paramref name="level"/>. Даст ли игра второй, пока взят первый, решает её проверка «можно взять». Уровень вне каталога и
    /// ничего не взято — крайний вариант: почему его не взять, скажет игра.
    /// Круг обменов — все его задания, нынешнее (по сумке заданий <paramref name="bag"/>) — первым.
    /// </summary>
    public static IReadOnlyList<int> Todo(PreparedQuest quest, IReadOnlyList<QuestInfo>? journal, int level, IReadOnlyList<InventoryItem>? bag = null)
    {
        if (quest.Chain is { } chain)
            return new[] { chain.At(bag, journal, level)?.Quest ?? chain.Open }.Concat(chain.Ids).Distinct().ToList();
        var taken = Taken(quest, journal);
        if (quest.VariantAt(level)?.IdAt(level) is { } now)
            return taken.Append(now).Distinct().ToList();
        return taken.Count > 0 ? taken : [level < quest.Variants.Min(v => v.From) ? quest.Ids.First() : quest.Ids.Last()];
    }

    /// <summary>
    /// Звенья строки очереди у подготовленных квестов <paramref name="quests"/> (<see cref="QuestQueue.LinksOf(QuestChains?, int?, ICollection{int}, Func{int, IReadOnlyList{int}?}?)"/>):
    /// какой бы номер ни добавили, строка — весь квест (<see cref="Todo"/>). Задание не из каталога — null.
    /// </summary>
    public static Func<int, IReadOnlyList<int>?> Links(IReadOnlyList<PreparedQuest> quests, IReadOnlyList<QuestInfo>? journal, int level,
        IReadOnlyList<InventoryItem>? bag = null)
        => id => quests.FirstOrDefault(q => q.Has(id)) is { } quest ? Todo(quest, journal, level, bag) : null;

    /// <summary>То же у группы: звенья всех участников <paramref name="members"/>, сначала первого.</summary>
    public static Func<int, IReadOnlyList<int>?> Links(IReadOnlyList<PreparedQuest> quests, IReadOnlyList<(IReadOnlyList<QuestInfo>? Journal, int Level)> members)
        => id => quests.FirstOrDefault(q => q.Has(id)) is { } quest ? members.SelectMany(m => Todo(quest, m.Journal, m.Level)).Distinct().ToList() : null;

    /// <summary>Квест каталога, к которому относится задание (само или его часть в журнале); не из каталога — null.</summary>
    public static PreparedQuest? Of(IReadOnlyList<PreparedQuest> quests, QuestInfo quest, IReadOnlyList<QuestInfo> journal)
    {
        var top = Top(quest, journal);
        return quests.FirstOrDefault(q => q.Has(top));
    }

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
