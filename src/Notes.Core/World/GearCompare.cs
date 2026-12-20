using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Notes.Core.GameFiles;

namespace Notes.Core.World;

/// <summary>
/// Что даёт вещь: средняя физ. и маг. атака (оружие), физ. защита, сумма маг. защит пяти стихий, здоровье, мана и характеристики —
/// с её свойствами (и свойствами камней в ячейках: игра пишет их в те же свойства).
/// </summary>
public sealed record GearScore
{
    public static GearScore None { get; } = new();

    public int Attack { get; init; }
    public int MagicAttack { get; init; }
    public int Defence { get; init; }
    public int MagicDefence { get; init; }
    public int Hp { get; init; }
    public int Mp { get; init; }
    public int Strength { get; init; }
    public int Agility { get; init; }
    public int Energy { get; init; }
    public int Vitality { get; init; }

    /// <summary>Свойства, которые бот не понимает (номер без текста, «нужна оценка», заточка): их вклад не посчитан.</summary>
    public IReadOnlyList<string> Unknown { get; init; } = [];

    public override string ToString()
        => string.Join(", ", GearCompare.Stats.Where(s => s.Get(this) != 0).Select(s => $"{s.Name} {s.Get(this)}")) is { Length: > 0 } text
            ? text
            : "ничего";
}

/// <summary>Что вышло при сравнении с надетым.</summary>
public enum GearVerdict
{
    /// <summary>Ничего важного для класса не хуже, что-то лучше.</summary>
    Better,
    /// <summary>Что-то хуже, ничего не лучше.</summary>
    Worse,
    /// <summary>Что-то лучше, что-то хуже — или вклад надетого не посчитать: бот сам не меняет.</summary>
    Contested,
    /// <summary>Всё важное то же.</summary>
    Same,
    /// <summary>Надето другого вида или его нет в справочнике — не сравнить.</summary>
    Unknown,
}

/// <summary>
/// Справочник для сравнения: оружие и броня по tid (null — не они), тексты свойств вещи, номер цвета названия по tid (0 — белый).
/// <see cref="Wearable"/> — то же, что <see cref="Gear"/>, плюс украшения, знаки атаки и камни души (для выбора награды); null — как Gear.
/// <see cref="All"/> — всё оружие, броня и украшения справочника (для очков «под вещи», <see cref="Brain.Develop.StatFloor"/>); null — не знаем.
/// <see cref="TakenOff"/> — tid вещей, которые бот снял при замене, пока клиент подключён: их не продаём.
/// </summary>
public sealed record GearCatalog(Func<uint, GearInfo?> Gear, Func<InventoryItem, IEnumerable<string>> Addons, Func<uint, int> Color,
    Func<uint, GearInfo?>? Wearable = null, Func<IReadOnlyList<GearInfo>>? All = null)
{
    public HashSet<uint> TakenOff { get; } = [];

    /// <summary>Из справочника клиента и его файлов: тексты свойств (item_ext_prop.txt) и цвета названий (item_color.txt).</summary>
    public static GearCatalog FromGame(ShopReader shops, string gameDirectory, Profiles.GameFilesData files)
    {
        var addons = ItemAddonTexts.LoadFromGameDirectory(gameDirectory, files, out _);
        var colors = ItemColors.LoadFromGameDirectory(gameDirectory, files.Pck, out _);
        return new GearCatalog(shops.Gear, item => item.Addons.Select(addons.Describe), tid => colors.TryGetValue(tid, out var color) ? color : 0, shops.Wearable,
            shops.AllGear);
    }
}

/// <summary>Вещь (товар, награда или из сумки) против надетого в том же месте: можно ли надеть, лучше ли и почему.</summary>
public sealed record GearOffer(ShopGood Good, GearInfo Gear, GearScore Score, InventoryItem? Current, GearScore? CurrentScore)
{
    /// <summary>Почему надеть нельзя; null — можно.</summary>
    public string? CannotWear { get; init; }

    public GearVerdict Verdict { get; init; }

    /// <summary>Заменить можно: надеть можно и лучше надетого.</summary>
    public bool Better => CannotWear is null && Verdict == GearVerdict.Better;

    /// <summary>Коротко: против чего и что лучше или хуже («против «Меч»: атака +12, защита −30»).</summary>
    public string Why { get; init; } = "";

    /// <summary>Вещь из сумки (у товара и награды — null).</summary>
    public InventoryItem? Item { get; init; }

    /// <summary>Почему надетая вещь ценная (<see cref="GearCompare.Valuable"/>); null — обычная или места пустое.</summary>
    public string? CurrentValuable { get; init; }

    /// <summary>Главный показатель для выбора лучшего на место: у оружия — атака класса, у брони и украшения — защита.</summary>
    public int Main { get; init; }

    /// <summary>Место, на которое надевать (у кольца их два — то, с чем сравнивали).</summary>
    public int Slot { get; init; }
}

/// <summary>
/// «Лучше ли надетого» для этого перса: что важно, зависит от класса (<see cref="Important"/>). Лучше — только если ни один важный
/// показатель не ниже, а хотя бы один выше: так замена не делает перса в чём-то слабее. Свойства обеих вещей в счёт (у надетой и
/// из сумки — свои, у товара и награды их нет). Надетая с прочностью 0 ничего не даёт. Надеть можно — класс в маске вещи, уровень и
/// характеристики перса (с вещами) не ниже требований.
/// </summary>
public static class GearCompare
{
    /// <summary>Показатели по порядку — для текста и сравнения.</summary>
    public static IReadOnlyList<(string Name, Func<GearScore, int> Get)> Stats { get; } =
    [
        ("атака", s => s.Attack), ("маг. атака", s => s.MagicAttack), ("защита", s => s.Defence), ("маг. защита", s => s.MagicDefence),
        ("здоровье", s => s.Hp), ("мана", s => s.Mp), ("сила", s => s.Strength), ("ловкость", s => s.Agility),
        ("интеллект", s => s.Energy), ("выносливость", s => s.Vitality),
    ];

    // Всем — защиты, здоровье, выносливость; бойцам — физ. атака и сила (лучнику и убийце — ловкость); магам и лекарям — маг. атака,
    // мана и интеллект. Номера классов — PlayerClasses
    private static readonly string[] Everyone = ["защита", "маг. защита", "здоровье", "выносливость"];
    private static readonly string[] Melee = ["атака", "сила", .. Everyone];
    private static readonly string[] Ranged = ["атака", "ловкость", .. Everyone];
    private static readonly string[] Caster = ["маг. атака", "мана", "интеллект", .. Everyone];

    /// <summary>Что важно классу (номер — как в игре); null — класс неизвестен.</summary>
    public static IReadOnlyList<string>? Important(int? cls) => cls switch
    {
        // воин, оборотень, страж
        0 or 4 or 8 => Melee,
        // убийца, лучник
        5 or 6 => Ranged,
        // маг, шаман, друид, жрец, мистик
        1 or 2 or 3 or 7 or 9 => Caster,
        _ => null,
    };

    // Текст свойства — «Название +N» (в одном свойстве бывает два через запятую: «Защита +5, Физическая атака +3»)
    private static readonly Regex AddonText = new(@"^(?<name>[^+\-\d]+?)\s*(?<sign>[+\-])\s*(?<value>\d+)$", RegexOptions.CultureInvariant);
    private static readonly string[] Elements = ["Защита от металла", "Защита от дерева", "Защита от воды", "Защита от огня", "Защита от земли"];

    /// <summary>Почему перс не может надеть вещь; null — может.</summary>
    public static string? CannotWear(GearInfo gear, HostState host)
    {
        if (host.Class is not { } cls)
            return "класс перса неизвестен";
        if (cls < 0 || cls > 31 || (gear.Classes & (1u << cls)) == 0)
            return $"не для класса «{PlayerClasses.Name(cls) ?? cls.ToString()}»";
        var lacks = new List<string>();
        if (gear.Level > host.Level)
            lacks.Add($"уровень {gear.Level}");
        if (host.Stats is not { } s)
            return lacks.Count > 0 ? "нужен " + string.Join(", ", lacks) : "характеристики перса неизвестны";
        if (gear.Strength > s.Strength)
            lacks.Add($"сила {gear.Strength} (у перса {s.Strength})");
        if (gear.Agility > s.Agility)
            lacks.Add($"ловкость {gear.Agility} (у перса {s.Agility})");
        if (gear.Energy > s.Energy)
            lacks.Add($"интеллект {gear.Energy} (у перса {s.Energy})");
        if (gear.Vitality > s.Vitality)
            lacks.Add($"выносливость {gear.Vitality} (у перса {s.Vitality})");
        return lacks.Count == 0 ? null : "нужно: " + string.Join(", ", lacks);
    }

    /// <summary>Показатели вещи; <paramref name="addons"/> — тексты её свойств (у вещи из лавки их нет).</summary>
    public static GearScore Score(GearInfo gear, IEnumerable<string>? addons = null)
    {
        // Базовая атака — у оружия и украшения (у брони в этих полях ничего)
        var attacks = gear.Kind is GearKind.Weapon or GearKind.Decoration;
        int attack = attacks ? (gear.DamageLow + gear.DamageHigh) / 2 : 0, magicAttack = attacks ? (gear.MagicDamageLow + gear.MagicDamageHigh) / 2 : 0;
        int defence = gear.Defence, magic = gear.MagicDefence, hp = gear.Hp, mp = gear.Mp;
        int strength = 0, agility = 0, energy = 0, vitality = 0;
        var unknown = new List<string>();
        foreach (var text in addons ?? [])
        {
            // Номер без текста (заточка, редкое свойство) и «нужна оценка» — что дают, не знаем
            if (text.StartsWith("свойство ", StringComparison.Ordinal) || text.IndexOf("неизвестн", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                unknown.Add(text);
                continue;
            }
            foreach (var part in text.Split(','))
            {
                if (AddonText.Match(part.Trim()) is not { Success: true } m)
                    continue;
                var value = int.Parse(m.Groups["value"].Value) * (m.Groups["sign"].Value == "-" ? -1 : 1);
                switch (m.Groups["name"].Value.Trim())
                {
                    case "Физическая атака": attack += value; break;
                    case "Максимальная физическая атака": attack += value / 2; break;
                    case "Магическая атака": magicAttack += value; break;
                    case "Максимальная магическая атака": magicAttack += value / 2; break;
                    case "Защита" or "Физическая защита": defence += value; break;
                    case "Магическая защита" or "Сопротивляемость стихиям": magic += value * 5; break;
                    case var name when Elements.Contains(name): magic += value; break;
                    case "Здоровье": hp += value; break;
                    case "Мана": mp += value; break;
                    case "Сила": strength += value; break;
                    case "Ловкость": agility += value; break;
                    case "Интеллект": energy += value; break;
                    case "Телосложение" or "Выносливость": vitality += value; break;
                }
            }
        }
        return new GearScore
        {
            Attack = attack, MagicAttack = magicAttack, Defence = defence, MagicDefence = magic, Hp = hp, Mp = mp,
            Strength = strength, Agility = agility, Energy = energy, Vitality = vitality, Unknown = unknown,
        };
    }

    /// <summary>Сравнить по важному классу: лучше, хуже, спорно или то же.</summary>
    public static GearVerdict Compare(GearScore candidate, GearScore current, IReadOnlyList<string> important)
    {
        var stats = Stats.Where(s => important.Contains(s.Name)).ToList();
        var better = stats.Any(s => s.Get(candidate) > s.Get(current));
        var worse = stats.Any(s => s.Get(candidate) < s.Get(current));
        return better && worse ? GearVerdict.Contested : better ? GearVerdict.Better : worse ? GearVerdict.Worse : GearVerdict.Same;
    }

    /// <summary>
    /// Почему вещь ценная — бот её не продаёт и не меняет на то, что в чём-то хуже; null — обычная. Ценная: цвет названия не белый
    /// (<see cref="ItemColors"/>; только у того, что надевается: цветных материалов и банок много), есть свойства (с ними и
    /// заточка, и камни), ячейки, имя создателя.
    /// </summary>
    public static string? Valuable(InventoryItem item, GearCatalog catalog)
    {
        var why = new List<string>();
        if ((item.Wearable || catalog.Gear(item.Tid) is not null) && ItemColors.Colored(catalog.Color(item.Tid)))
            why.Add("цвет названия");
        if (item.Addons.Count > 0)
            why.Add("свойства");
        if (item.Sockets.Count > 0)
            why.Add(item.Sockets.Any(s => s != 0) ? "камни" : "ячейки");
        if (item.Maker is not null)
            why.Add("создатель");
        return why.Count == 0 ? null : string.Join(", ", why);
    }

    /// <summary>Почему вещь нельзя продать: ценная или бот снял её при замене; null — можно.</summary>
    public static string? Keep(InventoryItem item, GearCatalog catalog)
        => catalog.TakenOff.Contains(item.Tid) ? "снята ботом при замене" : Valuable(item, catalog) is { } why ? "ценная: " + why : null;

    /// <summary>
    /// Вещь против надетого в том же месте (<paramref name="slot"/>; null — младшее место вещи). <paramref name="item"/> — вещь из
    /// сумки (её свойства и прочность в счёт), у товара и награды — null.
    /// </summary>
    public static GearOffer Judge(ShopGood good, GearInfo gear, InventoryItem? item, WorldState world, GearCatalog catalog, int? slot = null)
    {
        var at = slot ?? gear.EquipSlot;
        var score = item is null ? Score(gear) : Score(gear, catalog.Addons(item));
        var current = world.Equipment.FirstOrDefault(i => i.Slot == at);
        // Надетое сломано — ничего не даёт
        var broken = current is not null && Broken(current);
        GearScore? currentScore = current is null || broken ? GearScore.None
            : (catalog.Wearable ?? catalog.Gear)(current.Tid) is { } worn && worn.Kind == gear.Kind ? Score(worn, catalog.Addons(current)) : null;
        var important = Important(world.Host.Class);
        var against = current is null ? "место пустое" : $"против{(broken ? " сломанной" : "")} «{current.Name}»";
        GearVerdict verdict;
        string why;
        if (currentScore is null)
            (verdict, why) = (GearVerdict.Unknown, $"надето «{current?.Name}» — другого вида или нет в справочнике, не сравнить");
        else if (important is null)
            (verdict, why) = (GearVerdict.Unknown, $"{against}: класс перса неизвестен, не сравнить");
        else if (item is not null && Broken(item))
            (verdict, why) = (GearVerdict.Worse, $"{against}: эта сломана");
        else
        {
            verdict = Compare(score, currentScore, important);
            why = $"{against}: {Diff(score, currentScore, important)}";
            if (currentScore.Unknown.Count > 0 && verdict is GearVerdict.Better or GearVerdict.Same)
                (verdict, why) = (GearVerdict.Contested, $"{why}; у надетой не посчитано: {string.Join(", ", currentScore.Unknown)}");
        }
        return new GearOffer(good, gear, score, current, currentScore)
        {
            CannotWear = CannotWear(gear, world.Host),
            Verdict = verdict,
            Why = why,
            Item = item,
            CurrentValuable = current is null ? null : Valuable(current, catalog),
            Main = Main(gear.Kind, score, important),
            Slot = at,
        };
    }

    // Главный показатель: у оружия — атака класса, у брони и украшения — защита
    private static int Main(GearKind kind, GearScore score, IReadOnlyList<string>? important)
        => kind != GearKind.Weapon ? score.Defence : important?.Contains("маг. атака") == true ? score.MagicAttack : score.Attack;

    /// <summary>Оружие и броня из лавки против надетого.</summary>
    public static IReadOnlyList<GearOffer> Offers(IEnumerable<ShopGood> goods, WorldState world, GearCatalog catalog)
        => goods.Where(g => g.Gear is not null).Select(g => Judge(g, g.Gear!, null, world, catalog)).ToList();

    /// <summary>Вещь по tid (награда задания) против надетого; null — не оружие и не броня.</summary>
    public static GearOffer? Of(uint tid, WorldState world, GearCatalog catalog)
        => catalog.Gear(tid) is { } gear ? Judge(new ShopGood(0, null, 0, 0, tid, gear.Name) { Gear = gear }, gear, null, world, catalog) : null;

    /// <summary>
    /// Оружие и броня из сумки против надетого (с их свойствами и прочностью). Украшение — только если все его места заняты: против
    /// каждого, одно предложение — «лучше» самого слабого надетого, иначе первое (с пустым местом его решает <c>WearBest</c>).
    /// </summary>
    public static IReadOnlyList<GearOffer> Bag(WorldState world, GearCatalog catalog)
    {
        var important = Important(world.Host.Class);
        var result = new List<GearOffer>();
        foreach (var i in world.Inventory)
        {
            if (catalog.Gear(i.Tid) is { } gear)
                result.Add(Judge(new ShopGood(0, null, i.Slot, i.Slot, i.Tid, i.Name ?? gear.Name) { Gear = gear }, gear, i, world, catalog));
            else if (catalog.Wearable?.Invoke(i.Tid) is { Kind: GearKind.Decoration, EquipSlots: > 0 } jewel
                     && Enumerable.Range(0, 32).Where(s => (jewel.EquipSlots & (1u << s)) != 0).ToList() is var slots
                     && slots.All(s => world.Equipment.Any(e => e.Slot == s)))
            {
                var good = new ShopGood(0, null, i.Slot, i.Slot, i.Tid, i.Name ?? jewel.Name) { Gear = jewel };
                result.Add(slots.Select(s => Judge(good, jewel, i, world, catalog, s))
                    .OrderByDescending(o => o.Better)
                    .ThenBy(o => o.CurrentScore is { } worn ? Main(o.Gear.Kind, worn, important) : int.MaxValue)
                    .First());
            }
        }
        return result;
    }

    /// <summary>Оружие и броня в наградах принятых заданий (на выбор — номер варианта с 1) против надетого.</summary>
    public static IReadOnlyList<(QuestInfo Quest, int Choice, GearOffer Offer)> Rewards(WorldState world, GearCatalog catalog)
    {
        var result = new List<(QuestInfo, int, GearOffer)>();
        foreach (var quest in world.Quests ?? [])
        {
            for (var i = 0; i < (quest.RewardChoices?.Count ?? 0); i++)
            {
                foreach (var reward in quest.RewardChoices![i])
                {
                    if (Of(reward.Tid, world, catalog) is { } offer)
                        result.Add((quest, i + 1, offer));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Что купить на каждое место: из лучших надетого — с самым большим главным показателем (оружие — атака класса, броня — защита),
    /// потом здоровье, потом дешевле. Цена должна быть известна и не больше <paramref name="money"/>.
    /// </summary>
    public static IReadOnlyList<GearOffer> Best(IEnumerable<GearOffer> offers, int money)
        => offers.Where(o => o.Better && o.Good.Price is { } price && price <= money)
            .GroupBy(o => o.Gear.EquipSlot)
            .Select(g => g.OrderByDescending(o => o.Main).ThenByDescending(o => o.Score.Hp).ThenByDescending(o => o.Score.MagicDefence)
                .ThenBy(o => o.Good.Price).First())
            .OrderBy(o => o.Gear.EquipSlot)
            .ToList();

    /// <summary>Итог словом: лучше, хуже, спорно, то же, не сравнить.</summary>
    public static string Word(GearVerdict verdict) => verdict switch
    {
        GearVerdict.Better => "лучше",
        GearVerdict.Worse => "хуже",
        GearVerdict.Contested => "спорно",
        GearVerdict.Same => "то же",
        _ => "не сравнить",
    };

    /// <summary>Сломана: прочность известна и 0.</summary>
    public static bool Broken(InventoryItem item) => item.MaxDurability > 0 && item.Durability <= 0;

    // Разница по важному: «атака +12, защита −30»
    private static string Diff(GearScore score, GearScore current, IReadOnlyList<string> important)
    {
        var parts = Stats.Where(s => important.Contains(s.Name) && s.Get(score) != s.Get(current))
            .Select(s => $"{s.Name} {(s.Get(score) > s.Get(current) ? "+" : "−")}{Math.Abs(s.Get(score) - s.Get(current))}").ToList();
        return parts.Count == 0 ? "то же самое" : string.Join(", ", parts);
    }
}
