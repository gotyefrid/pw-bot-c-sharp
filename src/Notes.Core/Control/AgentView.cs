using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.World;
using Newtonsoft.Json.Linq;

namespace Notes.Core.Control;

/// <summary>
/// Снимок мира для агента (команды извне): что видит бот, коротко и в JSON — перс, цель, кто рядом с координатами, задания с
/// прогрессом, сумки, скиллы. Расстояния и координаты — в метрах мира, как у <see cref="Position"/> (x, y — по земле, h — высота).
/// </summary>
public static class AgentView
{
    /// <summary>Сколько мобов и NPC отдавать — ближайших.</summary>
    public const int NpcLimit = 40;

    public static JObject World(WorldState w)
    {
        var h = w.Host;
        var view = new JObject
        {
            ["host"] = new JObject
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
                ["stats"] = h.Stats is { } s ? new JObject
                {
                    ["vitality"] = s.Vitality, ["energy"] = s.Energy, ["strength"] = s.Strength, ["agility"] = s.Agility,
                } : null,
                ["at"] = At(h.Position),
                ["flying"] = h.Flying,
                ["inWater"] = h.InWater,
                ["sitting"] = h.Sitting,
                ["dead"] = h.IsDead,
                ["casting"] = h.IsCasting,
                ["targetWid"] = Hex(h.TargetWid),
            },
            ["target"] = w.Target is { } t ? Npc(t, h) : null,
            ["npcs"] = new JArray(w.Npcs.Where(n => !n.IsDead || n.Kind != NpcKind.Mob).OrderBy(n => n.Offset.Horizontal).Take(NpcLimit)
                .Select(n => Npc(n, h))),
            ["ground"] = new JArray(w.GroundItems.OrderBy(i => i.Offset.Horizontal).Take(20).Select(i => new JObject
            {
                ["name"] = i.Name,
                ["tid"] = i.Tid,
                ["kind"] = i.Kind.ToString(),
                ["distance"] = Round(i.Offset.Horizontal),
                ["at"] = At(i.Position),
            })),
            ["quests"] = w.Quests is { } quests ? new JArray(quests.Select(q => Quest(q, w))) : null,
            ["availableQuests"] = w.AvailableQuests is { } available
                ? new JArray(available.Select(q => new JObject
                {
                    ["id"] = q.Id,
                    ["name"] = q.Name,
                    ["giverNpcTid"] = q.GiverNpc,
                    ["timeLimitSec"] = q.TimeLimitInside > 0 ? q.TimeLimitInside : null,
                }))
                : null,
            ["questItems"] = w.QuestItems is { } items ? new JArray(items.Select(Item)) : null,
            ["bag"] = new JArray(w.Inventory.Select(Item)),
            ["bagSlots"] = w.InventorySlots,
            ["equipment"] = new JArray(w.Equipment.Select(Item)),
            // Пассивные — в том же списке, с отметкой passive (нажать нельзя, перезарядки нет)
            ["skills"] = new JArray(w.Skills.Concat(w.PassiveSkills).Select(s => new JObject
            {
                ["id"] = s.Id,
                ["name"] = s.Name,
                ["level"] = s.Level,
                ["cooldownMs"] = s.Passive ? null : s.CooldownLeftMs,
                ["passive"] = s.Passive ? true : null,
            })),
            ["dialog"] = Dialog(w),
        };
        return view;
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

    private static JObject Npc(NpcInfo n, HostState host) => new()
    {
        ["kind"] = n.Kind.ToString(),
        ["name"] = n.Name,
        ["tid"] = n.Tid,
        ["wid"] = Hex(n.Wid),
        ["level"] = n.Level,
        ["hp"] = n.Hp,
        ["maxHp"] = n.MaxHp,
        ["state"] = n.State.ToString(),
        ["distance"] = Round(n.Offset.Horizontal),
        ["at"] = At(n.Position),
        ["aggressive"] = n.Aggressive,
        ["aggroRadius"] = n.Aggressive == true ? n.AggroRadius : null,
        ["attacksHost"] = n.TargetWid != 0 && n.TargetWid == host.Wid ? true : null,
        ["teleports"] = n.Teleports is { Count: > 0 } points
            ? new JArray(points.Select(p => new JObject { ["name"] = p.Name, ["fee"] = p.Fee, ["at"] = At(p.Position) }))
            : null,
        // Торговец: вкладки лавки и сколько товаров; сами товары с ценами — командой shop
        ["shop"] = n.Shop is { Count: > 0 } goods
            ? new JObject { ["pages"] = new JArray(goods.Select(g => g.PageTitle).Distinct()), ["goods"] = goods.Count }
            : null,
    };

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
    public static JObject Offer(GearOffer o) => new()
    {
        ["tid"] = o.Good.Tid,
        ["name"] = o.Good.Name,
        ["price"] = o.Good.Price,
        ["equipSlot"] = o.Gear.EquipSlot,
        ["gives"] = o.Score.ToString(),
        ["cannotWear"] = o.CannotWear,
        ["better"] = o.Better,
        ["why"] = o.Why,
    };

    private static JObject Good(ShopGood g, GearOffer? offer)
    {
        var good = new JObject { ["tid"] = g.Tid, ["name"] = g.Name, ["price"] = g.Price };
        if (offer is not null)
        {
            good["gear"] = new JObject
            {
                ["kind"] = offer.Gear.Kind == GearKind.Weapon ? "оружие" : "броня",
                ["equipSlot"] = offer.Gear.EquipSlot,
                ["level"] = offer.Gear.Level,
                ["gives"] = offer.Score.ToString(),
                ["cannotWear"] = offer.CannotWear,
                ["better"] = offer.Better,
                ["why"] = offer.Why,
            };
        }
        return good;
    }

    private static JObject Quest(QuestInfo q, WorldState w) => new()
    {
        ["id"] = q.Id,
        ["name"] = q.Name,
        ["parentId"] = q.ParentId == 0 ? null : q.ParentId,
        ["goal"] = QuestGoals.Text(q.Goal),
        ["giverNpcTid"] = q.GiverNpc == 0 ? null : q.GiverNpc,
        ["awardNpcTid"] = q.AwardNpc == 0 ? null : q.AwardNpc,
        ["timeLimitSec"] = q.TimeLimit > 0 ? q.TimeLimit : null,
        ["secondsLeft"] = q.SecondsLeft(DateTimeOffset.UtcNow),
        ["monsters"] = q.Monsters.Count == 0 ? null : new JArray(q.Monsters.Select(m => new JObject
        {
            ["tid"] = m.Tid,
            ["name"] = w.Npcs.FirstOrDefault(n => n.Tid == m.Tid)?.Name,
            ["need"] = m.Need,
            ["done"] = m.Done,
            ["dropItemTid"] = m.DropItem == 0 ? null : m.DropItem,
            ["dropNeed"] = m.DropItem == 0 ? null : m.DropNeed,
            ["dropHave"] = m.DropItem == 0 ? null : w.QuestItemCount(m.DropItem),
        })),
        ["items"] = q.Items.Count == 0 ? null : new JArray(q.Items.Select(i => new JObject
        {
            ["tid"] = i.Tid,
            ["need"] = i.Need,
            ["have"] = i.Done ?? w.QuestItemCount(i.Tid) + w.Inventory.Where(b => b.Tid == i.Tid).Sum(b => b.Count),
        })),
        ["rewardChoices"] = q.RewardChoices is { Count: > 0 } choices
            ? new JArray(choices.Select((c, i) => new JObject
            {
                ["choice"] = i + 1,
                ["items"] = new JArray(c.Select(r => new JObject { ["tid"] = r.Tid, ["count"] = r.Count })),
            }))
            : null,
    };

    private static JObject Item(InventoryItem i) => new()
    {
        ["slot"] = i.Slot,
        ["name"] = i.Name,
        ["tid"] = i.Tid,
        ["count"] = i.Count,
        ["group"] = i.Group,
        ["durability"] = i.MaxDurability > 0 ? $"{i.Durability}/{i.MaxDurability}" : null,
    };

    private static JObject At(Position p) => new() { ["x"] = Round(p.X), ["y"] = Round(p.Y), ["h"] = Round(p.Height) };

    private static double Round(float value) => Math.Round(value, 1);

    private static string? Hex(uint wid) => wid == 0 ? null : $"0x{wid:X8}";
}
