using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Newtonsoft.Json.Linq;

namespace Notes.Core.Control;

/// <summary>
/// Что отдать в снимке мира для агента: части (<see cref="All"/>) и подробно ли. Без частей — <see cref="Default"/>: перс, цель,
/// задания, NPC, мобы сводкой, окно NPC, бот — то, что нужно на каждом шаге; сумки, скиллы, доступные задания — по просьбе.
/// </summary>
public sealed class WorldQuery
{
    /// <summary>Все части, по порядку ответа. bot — состояние вкладки, его добавляет окно.</summary>
    public static IReadOnlyList<string> All { get; } =
        ["host", "target", "quests", "available", "questItems", "npcs", "mobs", "ground", "bag", "equipment", "skills", "dialog", "bot"];

    public static IReadOnlyList<string> Default { get; } = ["host", "target", "quests", "npcs", "mobs", "dialog", "bot"];

    private readonly HashSet<string> _parts;

    public WorldQuery(IEnumerable<string> parts, bool full = false)
    {
        _parts = new HashSet<string>(parts, StringComparer.OrdinalIgnoreCase);
        Full = full;
    }

    /// <summary>
    /// Подробный вид, как раньше: каждый моб отдельно (HP, состояние), NPC со всеми полями, задания с наградами, перс со всеми
    /// признаками.
    /// </summary>
    public bool Full { get; }

    public bool Has(string part) => _parts.Contains(part);

    /// <summary>
    /// Из запроса: <c>parts</c> — список или строка через запятую («all» — все части), <c>full</c> — подробно. Незнакомая часть —
    /// ошибка со списком знакомых.
    /// </summary>
    public static WorldQuery From(JObject request)
    {
        var full = (bool?)request["full"] == true;
        var asked = request["parts"] switch
        {
            JArray list => list.Select(p => ((string?)p)?.Trim() ?? "").ToList(),
            JValue { Type: JTokenType.String } text => ((string)text!).Split(',').Select(p => p.Trim()).ToList(),
            _ => [],
        };
        asked.RemoveAll(p => p.Length == 0);
        if (asked.Count == 0)
            return new WorldQuery(Default, full);
        if (asked.Any(p => p.Equals("all", StringComparison.OrdinalIgnoreCase)))
            return new WorldQuery(All, full);
        var unknown = asked.Where(p => !All.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0)
            throw new ControlException($"Нет части {string.Join(", ", unknown)}. Есть: {string.Join(", ", All)}, all");
        return new WorldQuery(asked, full);
    }
}

/// <summary>
/// Справочник игры для снимка агента: название моба, NPC или вещи по tid (null — нет); оружие или броня по tid против надетого
/// в снимке (null — не оружие и не броня).
/// </summary>
public sealed record AgentLookup(Func<uint, string?> Name, Func<uint, WorldState, GearOffer?> Gear)
{
    /// <summary>Карточка задания по номеру (null — нет); места задания, ближайшие к точке.</summary>
    public Func<int, QuestCard?>? Card { get; init; }
    public Func<QuestCard, Position, IReadOnlyList<QuestPlace>>? Places { get; init; }

    /// <summary>Справочник вещей: оружие и броня в сумке против надетого, ценные вещи (null — не показывать).</summary>
    public GearCatalog? Catalog { get; init; }
}

/// <summary>
/// Снимок мира для агента (команды извне): что видит бот, коротко и в JSON — перс, цель, кто рядом с координатами, задания с
/// прогрессом, сумки, скиллы. Расстояния и координаты — в метрах мира, как у <see cref="Position"/> (x, y — по земле, h — высота).
/// Пустых (null) полей внутри частей нет; часть, которую на этом сервере не прочитать, — null.
/// </summary>
public static class AgentView
{
    /// <summary>Сколько мобов и NPC отдавать в подробном виде — ближайших.</summary>
    public const int NpcLimit = 40;

    /// <summary>Сколько NPC и видов мобов отдавать в обычном виде — ближайших.</summary>
    public const int CompactLimit = 20;

    /// <summary>Все части подробно — как раньше (для Probe и проверок).</summary>
    public static JObject World(WorldState w) => World(w, new WorldQuery(WorldQuery.All, full: true));

    public static JObject World(WorldState w, WorldQuery query, AgentLookup? lookup = null)
    {
        var h = w.Host;
        var full = query.Full;
        var view = new JObject();
        void Part(string name, Func<JToken?> value)
        {
            if (query.Has(name))
                view[name] = value() is { } token ? WithoutNulls(token) : JValue.CreateNull();
        }

        Part("host", () => Host(h, full));
        Part("target", () => w.Target is { } t ? Npc(t, h, full: true) : null);
        Part("quests", () => w.Quests is { } quests ? new JArray(quests.Select(q => Quest(q, w, full, lookup))) : null);
        Part("available", () => w.AvailableQuests is { } available ? Available(available, w, lookup) : null);
        Part("questItems", () => w.QuestItems is { } items ? new JArray(items.Select(Item)) : null);
        // NPC (и прочие не мобы); мобы — отдельно: сводкой по видам, подробно — каждый
        Part("npcs", () => new JArray(w.Npcs.Where(n => n.Kind != NpcKind.Mob && (full || n.Kind != NpcKind.Pet))
            .OrderBy(n => n.Offset.Horizontal).Take(full ? NpcLimit : CompactLimit).Select(n => Npc(n, h, full))));
        Part("mobs", () => full
            ? new JArray(w.Mobs.Where(n => !n.IsDead).OrderBy(n => n.Offset.Horizontal).Take(NpcLimit).Select(n => Npc(n, h, full: true)))
            : MobKinds(w));
        Part("ground", () => new JArray(w.GroundItems.OrderBy(i => i.Offset.Horizontal).Take(20).Select(i => new JObject
        {
            ["name"] = i.Name,
            ["tid"] = i.Tid,
            ["kind"] = i.Kind.ToString(),
            ["distance"] = Round(i.Offset.Horizontal),
            ["at"] = At(i.Position),
        })));
        // Подробно — у оружия и брони в сумке то же, что у наград: можно ли надеть, лучше ли надетого
        var bagGear = full && lookup?.Catalog is { } catalog && query.Has("bag")
            ? GearCompare.Bag(w, catalog).ToDictionary(o => o.Item!.Slot)
            : null;
        Part("bag", () => new JObject
        {
            ["slots"] = w.InventorySlots,
            ["items"] = new JArray(w.Inventory.Select(i => Item(i, lookup?.Catalog, bagGear?.TryGetValue(i.Slot, out var o) == true ? o : null))),
        });
        Part("equipment", () => new JArray(w.Equipment.Select(i => Item(i, lookup?.Catalog))));
        // Пассивные — в том же списке, с отметкой passive (нажать нельзя, перезарядки нет)
        Part("skills", () => new JArray(w.Skills.Concat(w.PassiveSkills).Select(s => new JObject
        {
            ["id"] = s.Id,
            ["name"] = s.Name,
            ["level"] = s.Level,
            ["cooldownMs"] = s.Passive ? null : s.CooldownLeftMs,
            ["passive"] = s.Passive ? true : null,
        })));
        Part("dialog", () => Dialog(w));
        return view;
    }

    /// <summary>Координаты перса — для ответов действий.</summary>
    public static JObject HostAt(WorldState w) => At(w.Host.Position);

    /// <summary>Перс коротко (ответ wait): HP, MP, уровень, опыт, координаты, мёртв ли.</summary>
    public static JObject HostBrief(HostState h) => (JObject)WithoutNulls(new JObject
    {
        ["hp"] = h.Hp,
        ["maxHp"] = h.MaxHp,
        ["mp"] = h.Mp,
        ["maxMp"] = h.MaxMp,
        ["level"] = h.Level,
        ["exp"] = h.Exp,
        ["expToLevel"] = h.ExpToLevel,
        ["at"] = At(h.Position),
        ["dead"] = h.IsDead,
    });

    /// <summary>Отпечаток прогресса всех заданий: какие взяты, сколько убито и собрано по каждой цели. "" — задания не читались.</summary>
    public static string QuestProgress(WorldState w)
        => w.Quests is not { } quests ? "" : string.Join(";", quests.Select(q => $"{q.Id}:{Progress(q, w)}"));

    /// <summary>
    /// Что стало с заданиями от <paramref name="before"/> до <paramref name="after"/>: added — новые (с целями), removed — исчезли
    /// (сданы, провалены), changed — сдвинулись цели (только цели). Ничего — строка «без изменений»; списка нет — «не читаются».
    /// </summary>
    public static JToken QuestChanges(WorldState before, WorldState after, AgentLookup? lookup = null)
    {
        if (before.Quests is not { } was || after.Quests is not { } now)
            return "не читаются";
        var old = was.GroupBy(q => q.Id).ToDictionary(g => g.Key, g => g.First());
        var fresh = now.Select(q => q.Id).ToHashSet();
        var added = now.Where(q => !old.ContainsKey(q.Id)).ToList();
        var removed = was.Where(q => !fresh.Contains(q.Id)).ToList();
        var changed = now.Where(q => old.TryGetValue(q.Id, out var o) && Progress(o, before) != Progress(q, after)).ToList();
        if (added.Count + removed.Count + changed.Count == 0)
            return "без изменений";

        var changes = new JObject();
        if (added.Count > 0)
            changes["added"] = new JArray(added.Select(q => Quest(q, after, full: false, lookup)));
        if (removed.Count > 0)
            changes["removed"] = new JArray(removed.Select(q => new JObject { ["id"] = q.Id, ["name"] = q.Name }));
        if (changed.Count > 0)
        {
            changes["changed"] = new JArray(changed.Select(q =>
            {
                var view = Quest(q, after, full: false, lookup);
                return new JObject { ["id"] = q.Id, ["name"] = q.Name, ["monsters"] = view["monsters"], ["items"] = view["items"] };
            }));
        }
        return WithoutNulls(changes);
    }

    // Сколько убито и собрано по каждой цели задания
    private static string Progress(QuestInfo q, WorldState w)
        => $"{string.Join(",", q.Monsters.Select(m => $"{m.Done}/{w.QuestItemCount(m.DropItem)}"))}|{string.Join(",", q.Items.Select(i => ItemHave(i, w)))}";

    private static int ItemHave(QuestTarget i, WorldState w) => w.QuestItemHave(i);

    // Перс: обычно — без признаков, которые сейчас ложны (летит, в воде, сидит, мёртв, кастует), и без характеристик, пока
    // нечего вкладывать
    private static JObject Host(HostState h, bool full)
    {
        bool? Flag(bool? value) => full || value == true ? value : null;
        return new JObject
        {
            ["name"] = h.Name,
            ["level"] = h.Level,
            ["hp"] = h.Hp,
            ["maxHp"] = h.MaxHp,
            ["mp"] = h.Mp,
            ["maxMp"] = h.MaxMp,
            ["chi"] = h.Chi,
            ["exp"] = h.Exp,
            ["expToLevel"] = h.ExpToLevel,
            ["money"] = h.Money,
            ["statPoints"] = h.StatPoints,
            ["stats"] = h.Stats is { } s && (full || h.StatPoints > 0) ? new JObject
            {
                ["vitality"] = s.Vitality, ["energy"] = s.Energy, ["strength"] = s.Strength, ["agility"] = s.Agility,
            } : null,
            ["at"] = At(h.Position),
            ["flying"] = Flag(h.Flying),
            ["inWater"] = Flag(h.InWater),
            ["sitting"] = Flag(h.Sitting),
            ["dead"] = Flag(h.IsDead),
            ["casting"] = Flag(h.IsCasting),
            ["targetWid"] = Hex(h.TargetWid),
        };
    }

    // Живые мобы сводкой по видам, ближайший вид первым: сколько их, ближайший (wid, расстояние, координаты), агр и сколько
    // бьют перса
    private static JArray MobKinds(WorldState w)
    {
        var hostWid = w.Host.Wid;
        return new JArray(w.Mobs.Where(m => !m.IsDead)
            .GroupBy(m => (m.Tid, m.Name, m.Level))
            .Select(kind => kind.OrderBy(m => m.Offset.Horizontal).ToList())
            .OrderBy(kind => kind[0].Offset.Horizontal)
            .Take(CompactLimit)
            .Select(kind =>
            {
                var nearest = kind[0];
                var attacking = kind.Count(m => m.TargetWid != 0 && m.TargetWid == hostWid);
                return new JObject
                {
                    ["name"] = nearest.Name,
                    ["tid"] = nearest.Tid == 0 ? null : nearest.Tid,
                    ["level"] = nearest.Level == 0 ? null : nearest.Level,
                    ["count"] = kind.Count,
                    ["wid"] = Hex(nearest.Wid),
                    ["distance"] = Round(nearest.Offset.Horizontal),
                    ["at"] = At(nearest.Position),
                    ["aggressive"] = nearest.Aggressive,
                    ["aggroRadius"] = nearest.Aggressive == true && nearest.AggroRadius > 0 ? nearest.AggroRadius : null,
                    ["attacksHost"] = attacking > 0 ? attacking : null,
                };
            }));
    }

    // Убрать пустые поля внутри (null), чтобы ответ был короче. Строка null из C# — JValue с типом «строка», но тоже пустая
    private static JToken WithoutNulls(JToken token)
    {
        switch (token)
        {
            case JObject o:
                foreach (var property in o.Properties().ToList())
                {
                    if (property.Value is JValue { Value: null })
                        property.Remove();
                    else
                        WithoutNulls(property.Value);
                }
                break;
            case JArray a:
                foreach (var item in a)
                    WithoutNulls(item);
                break;
        }
        return token;
    }

    /// <summary>
    /// Окно разговора с NPC (и задание-сообщение без NPC): открыто ли, текст и варианты ответа с номерами с 1 (ответить —
    /// dialog_choose). null — на этом сервере окно не найдено.
    /// </summary>
    public static JObject? Dialog(WorldState w) => w.NpcDialogOpen switch
    {
        null => null,
        false => new JObject { ["open"] = false },
        true => new JObject
        {
            ["open"] = true,
            ["text"] = w.NpcTalk?.Text,
            ["options"] = w.NpcTalk is { } talk
                ? new JArray(talk.Options.Select((o, i) => new JObject { ["option"] = i + 1, ["text"] = o }))
                : null,
        },
    };

    /// <summary>Где искать моба, NPC или ресурс по tid (места из файла клиента): ближайшие к персу.</summary>
    public static JObject Find(GuidePoints guide, int tid, Position from, int limit = 5)
    {
        var points = guide.Of(tid);
        return new JObject
        {
            ["tid"] = tid,
            ["known"] = points.Count,
            ["nearest"] = new JArray(points.OrderBy(p => p.HorizontalDistanceTo(from)).Take(limit).Select(p => new JObject
            {
                ["at"] = At(p),
                ["distance"] = Round(p.HorizontalDistanceTo(from)),
            })),
        };
    }

    // Моб или NPC. Агр — только у мобов: у NPC эти поля читаются мусором. Обычно у NPC нет HP и состояния, у точек телепорта —
    // координат
    private static JObject Npc(NpcInfo n, HostState host, bool full)
    {
        var mob = n.Kind == NpcKind.Mob;
        var npc = new JObject
        {
            ["kind"] = full ? n.Kind.ToString() : null,
            ["name"] = n.Name,
            ["tid"] = n.Tid == 0 ? null : n.Tid,
            ["wid"] = Hex(n.Wid),
            ["level"] = n.Level == 0 ? null : n.Level,
            ["hp"] = full || mob ? n.Hp : null,
            ["maxHp"] = (full || mob) && n.MaxHp > 0 ? n.MaxHp : null,
            ["state"] = full ? n.State.ToString() : null,
            ["distance"] = Round(n.Offset.Horizontal),
            ["at"] = At(n.Position),
            ["aggressive"] = mob ? n.Aggressive : null,
            ["aggroRadius"] = mob && n.Aggressive == true ? n.AggroRadius : null,
            ["attacksHost"] = n.TargetWid != 0 && n.TargetWid == host.Wid ? true : null,
            ["teleports"] = n.Teleports is { Count: > 0 } points
                ? new JArray(points.Select(p => full
                    ? new JObject { ["name"] = p.Name, ["fee"] = p.Fee, ["at"] = At(p.Position) }
                    : new JObject { ["name"] = p.Name, ["fee"] = p.Fee }))
                : null,
            // Торговец: вкладки лавки и сколько товаров; сами товары с ценами — командой shop
            ["shop"] = n.Shop is { Count: > 0 } goods
                ? new JObject { ["pages"] = new JArray(goods.Select(g => g.PageTitle).Distinct()), ["goods"] = goods.Count }
                : null,
        };
        return npc;
    }

    /// <summary>
    /// Лавка торговца: товары по вкладкам (tid, название, цена штуки — null, если не знаем), у оружия и брони — что даёт (gear),
    /// можно ли надеть и лучше ли надетого в том же месте.
    /// </summary>
    public static JObject Shop(NpcInfo npc, IReadOnlyList<ShopGood> goods, IReadOnlyList<GearOffer> offers)
    {
        var byIndex = offers.ToDictionary(o => o.Good.Index);
        return new JObject
        {
            ["npc"] = npc.Name,
            ["wid"] = Hex(npc.Wid),
            ["distance"] = Round(npc.Offset.Horizontal),
            ["pages"] = new JArray(goods.GroupBy(g => g.Page).Select(page => new JObject
            {
                ["page"] = page.First().PageTitle,
                ["goods"] = new JArray(page.Select(g => Good(g, byIndex.TryGetValue(g.Index, out var o) ? o : null))),
            })),
        };
    }

    /// <summary>Оружие или броня из лавки против надетого: что даёт, можно ли надеть, лучше ли и почему.</summary>
    public static JObject Offer(GearOffer o) => (JObject)WithoutNulls(new JObject
    {
        ["tid"] = o.Good.Tid,
        ["name"] = o.Good.Name,
        ["price"] = o.Good.Price,
        ["equipSlot"] = o.Slot,
        ["gives"] = o.Score.ToString(),
        ["cannotWear"] = o.CannotWear,
        ["better"] = o.Better,
        ["verdict"] = GearCompare.Word(o.Verdict),
        ["why"] = o.Why,
        ["wornValuable"] = o.CurrentValuable,
    });

    /// <summary>
    /// Что из сумки и наград принятых заданий лучше надетого у этого перса: надетое (ценное — с причиной), оружие и броня в сумке и
    /// в наградах — можно ли надеть, лучше / хуже / спорно и почему; better — что можно надеть вместо надетого.
    /// </summary>
    public static JObject Upgrades(WorldState w, GearCatalog catalog)
    {
        var bag = GearCompare.Bag(w, catalog);
        var rewards = GearCompare.Rewards(w, catalog);
        JObject Bag(GearOffer o)
        {
            var view = Offer(o);
            view.Remove("price");
            view.AddFirst(new JProperty("slot", o.Item!.Slot));
            if (GearCompare.Valuable(o.Item, catalog) is { } valuable)
                view["valuable"] = valuable;
            return view;
        }
        JObject Reward((QuestInfo Quest, int Choice, GearOffer Offer) r)
        {
            var view = Offer(r.Offer);
            view.Remove("price");
            view.AddFirst(new JProperty("choice", r.Choice));
            view.AddFirst(new JProperty("quest", r.Quest.Name));
            view.AddFirst(new JProperty("questId", r.Quest.Id));
            return view;
        }
        return (JObject)WithoutNulls(new JObject
        {
            ["class"] = PlayerClasses.Name(w.Host.Class),
            ["important"] = GearCompare.Important(w.Host.Class) is { } important ? string.Join(", ", important) : null,
            ["equipment"] = new JArray(w.Equipment.Select(i => Item(i, catalog))),
            ["bag"] = new JArray(bag.Select(Bag)),
            ["rewards"] = w.Quests is null ? null : new JArray(rewards.Select(Reward)),
            ["better"] = new JArray(bag.Where(o => o.Better).Select(o => $"сумка {o.Item!.Slot}: «{o.Good.Name}» — {o.Why}")
                .Concat(rewards.Where(r => r.Offer.Better).Select(r => $"награда «{r.Quest.Name}» ({r.Choice}): «{r.Offer.Good.Name}» — {r.Offer.Why}"))),
        });
    }

    private static JObject Good(ShopGood g, GearOffer? offer)
    {
        var good = new JObject { ["tid"] = g.Tid, ["name"] = g.Name, ["price"] = g.Price };
        if (offer is not null)
            good["gear"] = Gear(offer);
        return good;
    }

    // Что даёт вещь против надетого, можно ли надеть, лучше ли и почему
    private static JObject Gear(GearOffer offer) => new()
    {
        ["kind"] = offer.Gear.Kind switch { GearKind.Weapon => "оружие", GearKind.Decoration => "украшение", _ => "броня" },
        ["equipSlot"] = offer.Slot,
        ["level"] = offer.Gear.Level,
        ["gives"] = offer.Score.ToString(),
        ["cannotWear"] = offer.CannotWear,
        ["better"] = offer.Better,
        ["verdict"] = GearCompare.Word(offer.Verdict),
        ["why"] = offer.Why,
        ["wornValuable"] = offer.CurrentValuable,
    };

    /// <summary>Доступные задания: номер, название, кто даёт, лимит времени (у задания или подзадания).</summary>
    public static JArray Available(IEnumerable<QuestInfo> quests, WorldState w, AgentLookup? lookup = null) => new(quests.Select(q =>
    {
        var card = lookup?.Card?.Invoke(q.Id);
        var giver = card is null ? null : lookup!.Places?.Invoke(card, w.Host.Position).FirstOrDefault(p => p.Kind == QuestPlaceKind.Giver);
        return WithoutNulls(new JObject
        {
            ["id"] = q.Id,
            ["name"] = q.Name,
            ["giverNpcTid"] = q.GiverNpc,
            ["giverAt"] = giver?.At is { } at ? Place(giver, w, lookup) : null,
            ["timeLimitSec"] = q.TimeLimitInside > 0 ? q.TimeLimitInside : null,
            ["reward"] = card?.Award is { } award ? Reward(award) : null,
        });
    }));

    /// <summary>
    /// Карточка задания для агента: что сделать, текст, кто даёт и кому сдать, требования, правила, награда, подзадания и места
    /// (ближайшая точка, расстояние). <paramref name="refusal"/> — почему взять нельзя (null — можно или не проверяли).
    /// </summary>
    public static JObject Card(QuestCard c, IReadOnlyList<QuestPlace> places, WorldState w, AgentLookup? lookup, string? refusal,
        bool? canTake)
    {
        var q = c.Quest;
        string? Name(uint tid) => tid == 0 ? null : lookup?.Name(tid);
        JArray? Items(IReadOnlyList<QuestTarget>? items) => items is { Count: > 0 }
            ? new JArray(items.Select(i => new JObject { ["tid"] = i.Tid, ["name"] = Name(i.Tid), ["count"] = i.Need }))
            : null;
        var goal = QuestBase(q, w, full: true, lookup);
        var card = new JObject
        {
            ["id"] = q.Id,
            ["name"] = q.Name,
            ["goal"] = QuestGoals.Text(q.Goal),
            ["canTake"] = canTake,
            ["whyNot"] = refusal,
            ["text"] = c.Text,
            ["giver"] = q.GiverNpc == 0 ? null : new JObject { ["tid"] = q.GiverNpc, ["name"] = Name(q.GiverNpc) },
            ["delivery"] = c.AutoDeliver == true ? c.DeliverZones is { Count: > 0 } ? "само, в зоне" : "само" : null,
            ["turnIn"] = c.ByNpc switch
            {
                false => "само",
                _ when q.AwardNpc != 0 => new JObject { ["tid"] = q.AwardNpc, ["name"] = Name(q.AwardNpc) },
                _ => null,
            },
            ["level"] = c.MinLevel is null ? null : new JObject
            {
                ["min"] = c.MinLevel > 0 ? c.MinLevel : null,
                ["max"] = c.MaxLevel > 0 ? c.MaxLevel : null,
                ["suggested"] = c.SuggestedLevel > 0 ? c.SuggestedLevel : null,
            },
            ["needs"] = new JObject
            {
                ["quests"] = c.PreviousQuests is { Count: > 0 } previous
                    ? new JArray(previous.Select(id => new JObject { ["id"] = id, ["name"] = lookup?.Card?.Invoke(id)?.Quest.Name }))
                    : null,
                ["items"] = Items(c.NeedItems),
                ["money"] = c.NeedMoney > 0 ? c.NeedMoney : null,
                ["reputation"] = c.NeedReputation > 0 ? c.NeedReputation : null,
                ["classes"] = c.Classes is { Count: > 0 } classes ? new JArray(classes.Select(k => PlayerClasses.Name(k) ?? k.ToString())) : null,
                ["cultivation"] = c.NeedPeriod > 0 ? c.NeedPeriod : null,
            },
            ["given"] = Items(c.GivenItems),
            ["rules"] = new JArray(new[]
            {
                c.FrequencyText, c.CanGiveUp == true ? "можно отказаться" : null, c.CanRedo == true ? "можно повторить" : null,
                c.FailOnDeath == true ? "провал при смерти" : null, q.TimeLimit > 0 ? $"лимит {q.TimeLimit} с" : null,
            }.Where(r => r is not null).Concat(c.PartyRules)),
            ["monsters"] = goal["monsters"],
            ["items"] = goal["items"],
            ["moneyWanted"] = c.MoneyWanted > 0 ? c.MoneyWanted : null,
            ["waitSeconds"] = q.Goal == QuestGoals.Instant ? c.WaitSeconds : null,
            ["reward"] = c.Award is { } award ? Reward(award) : null,
            ["thenQuest"] = c.Award is { NextQuest: not 0 and var then }
                ? new JObject { ["id"] = then, ["name"] = lookup?.Card?.Invoke(then)?.Quest.Name } : null,
            ["rewardChoices"] = goal["rewardChoices"],
            ["parts"] = c.Parts.Count == 0 ? null : new JArray(c.Parts.Select(p => new JObject
                { ["id"] = p.Id, ["name"] = p.Name, ["goal"] = QuestGoals.Text(p.Goal) })),
            ["oneOf"] = q.Options.Count == 0 ? null : new JArray(q.Options.Select(o => new JObject { ["id"] = o.Id, ["name"] = o.Name })),
            ["places"] = new JArray(places.Select(p => Place(p, w, lookup))),
        };
        var view = (JObject)WithoutNulls(card);
        // Пустые блоки (нет требований, уровень без границ) — не отдавать
        foreach (var empty in view.Properties().Where(p => p.Value is JContainer { Count: 0 }).ToList())
            empty.Remove();
        return view;
    }

    /// <summary>План заданий для агента: шаги по порядку (что, задание, где, сколько идти от прошлого шага) и заметки.</summary>
    public static JObject Plan(QuestPlan plan, WorldState w, AgentLookup? lookup) => (JObject)WithoutNulls(new JObject
    {
        ["steps"] = new JArray(plan.Steps.Select((s, i) => new JObject
        {
            ["n"] = i + 1,
            ["step"] = s.Kind switch
            {
                QuestStepKind.Take => "взять", QuestStepKind.TurnIn => "сдать", QuestStepKind.Wait => "подождать", _ => "выполнить",
            },
            ["what"] = s.What,
            ["questId"] = s.Quest.Id,
            ["place"] = s.Place is { } p ? Place(p, w, lookup) : null,
            ["walk"] = s.Distance is { } d ? Math.Round(d) : null,
        })),
        ["notes"] = plan.Notes.Count == 0 ? null : new JArray(plan.Notes),
    });

    // Место задания: что там, кто, ближайшая точка и сколько до неё; мест не знаем — known 0
    private static JObject Place(QuestPlace p, WorldState w, AgentLookup? lookup) => new()
    {
        ["what"] = p.Kind switch
        {
            QuestPlaceKind.Giver => "даёт", QuestPlaceKind.Award => "сдать", QuestPlaceKind.Monster => "моб",
            QuestPlaceKind.Resource => "ресурс", QuestPlaceKind.Delivery => "выдача", QuestPlaceKind.Vendor => "продаёт", _ => "зона",
        },
        ["tid"] = p.Tid == 0 ? null : p.Tid,
        ["name"] = p.Tid == 0 ? null : lookup?.Name(p.Tid),
        ["forItem"] = p.ForItem == 0 ? null : p.ForItem,
        ["at"] = p.At is { } at ? At(at) : null,
        // На другой карте — до двери к ней
        ["distance"] = p.Near is { } point ? Round(point.HorizontalDistanceTo(w.Host.Position)) : null,
        ["known"] = p.Known,
        ["map"] = p.Map is { } map && map != 1 ? map : null,
    };

    // Награда одной строкой: что не ноль
    private static string Reward(QuestAward a) => string.Join(", ", new[]
    {
        a.Exp > 0 ? $"опыт {a.Exp}" : null, a.Money > 0 ? $"деньги {a.Money}" : null, a.Spirit > 0 ? $"дух {a.Spirit}" : null,
        a.Reputation > 0 ? $"репутация {a.Reputation}" : null,
    }.Where(t => t is not null)) is { Length: > 0 } text ? text : "нет";

    // Ближайшее место цели принятого задания: мобы, ресурсы, зона; нет их — кому сдать
    private static JObject? Next(QuestCard card, WorldState w, AgentLookup lookup)
    {
        if (lookup.Places?.Invoke(card, w.Host.Position) is not { } places)
            return null;
        var target = places.Where(p => p.At is not null && p.Kind is QuestPlaceKind.Monster or QuestPlaceKind.Resource or QuestPlaceKind.Zone)
            .OrderBy(p => p.At!.Value.HorizontalDistanceTo(w.Host.Position)).FirstOrDefault()
            ?? places.FirstOrDefault(p => p.Kind == QuestPlaceKind.Award && p.At is not null);
        return target is null ? null : Place(target, w, lookup);
    }

    // Принятое задание с прогрессом; обычно награды на выбор — только сколько вариантов (сами — в подробном виде)
    // Названия целей, которых нет рядом, и награды (название, вещь против надетого) — из справочника игры (lookup)
    private static JObject Quest(QuestInfo q, WorldState w, bool full, AgentLookup? lookup)
    {
        var card = lookup?.Card?.Invoke(q.Id);
        var view = QuestBase(q, w, full, lookup);
        if (card is null)
            return view;
        if (card.ByNpc == false)
            view["turnIn"] = "само";
        if (card.Award is { } award)
            view["reward"] = Reward(award);
        if (Next(card, w, lookup!) is { } next)
            view["next"] = next;
        return view;
    }

    private static JObject QuestBase(QuestInfo q, WorldState w, bool full, AgentLookup? lookup) => new()
    {
        ["id"] = q.Id,
        ["name"] = q.Name,
        ["parentId"] = q.ParentId == 0 ? null : q.ParentId,
        ["goal"] = QuestGoals.Text(q.Goal),
        ["giverNpcTid"] = full && q.GiverNpc != 0 ? q.GiverNpc : null,
        ["awardNpcTid"] = q.AwardNpc == 0 ? null : q.AwardNpc,
        ["timeLimitSec"] = full && q.TimeLimit > 0 ? q.TimeLimit : null,
        ["secondsLeft"] = q.SecondsLeft(DateTimeOffset.UtcNow),
        ["monsters"] = q.Monsters.Count == 0 ? null : new JArray(q.Monsters.Select(m => new JObject
        {
            ["tid"] = m.Tid,
            ["name"] = w.Npcs.FirstOrDefault(n => n.Tid == m.Tid)?.Name ?? lookup?.Name(m.Tid),
            ["need"] = m.Need,
            ["done"] = m.Done,
            ["dropItemTid"] = m.DropItem == 0 ? null : m.DropItem,
            ["dropItemName"] = m.DropItem == 0 ? null : lookup?.Name(m.DropItem),
            ["dropNeed"] = m.DropItem == 0 ? null : m.DropNeed,
            ["dropHave"] = m.DropItem == 0 ? null : w.QuestItemCount(m.DropItem),
        })),
        ["items"] = q.Items.Count == 0 ? null : new JArray(q.Items.Select(i => new JObject
        {
            ["tid"] = i.Tid,
            ["name"] = lookup?.Name(i.Tid),
            ["need"] = i.Need,
            ["have"] = ItemHave(i, w),
        })),
        ["rewardChoices"] = q.RewardChoices is not { Count: > 0 } choices ? null
            : !full ? new JValue(choices.Count)
            : new JArray(choices.Select((c, i) => new JObject
            {
                ["choice"] = i + 1,
                ["items"] = new JArray(c.Select(r => new JObject
                {
                    ["tid"] = r.Tid,
                    ["name"] = lookup?.Name(r.Tid),
                    ["count"] = r.Count,
                    ["gear"] = lookup?.Gear(r.Tid, w) is { } offer ? Gear(offer) : null,
                })),
            })),
    };

    private static JObject Item(InventoryItem i) => Item(i, null);

    // Ценная вещь — с причиной (её бот не продаёт); у оружия и брони в сумке (подробно) — против надетого
    private static JObject Item(InventoryItem i, GearCatalog? catalog, GearOffer? gear = null) => new()
    {
        ["slot"] = i.Slot,
        ["name"] = i.Name,
        ["tid"] = i.Tid,
        ["count"] = i.Count,
        ["group"] = i.Group,
        ["durability"] = i.MaxDurability > 0 ? $"{i.Durability}/{i.MaxDurability}" : null,
        ["valuable"] = catalog is null ? null : GearCompare.Valuable(i, catalog),
        ["gear"] = gear is null ? null : Gear(gear),
    };

    private static JObject At(Position p) => new() { ["x"] = Round(p.X), ["y"] = Round(p.Y), ["h"] = Round(p.Height) };

    private static double Round(float value) => Math.Round(value, 1);

    private static string? Hex(uint wid) => wid == 0 ? null : $"0x{wid:X8}";
}
