using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>Что бот купит для заданий сам (<see cref="QuestGoods"/>): по всем заданиям клиента. Только чтение памяти и файлов клиента.</summary>
internal static class QuestGoodsCommand
{
    public const string Usage = "  quest-goods      что бот купит для заданий сам: задание, цель или «чтобы взять», предмет, сколько, цена, у кого";

    public static int Run(ServerProfile profile, GameProcess game)
    {
        var data = profile.Data;
        var directory = Path.GetDirectoryName(game.MainModulePath)!;
        var roots = GameRoots.Find(game, game.MainModuleBase, data);
        var guide = GuidePoints.LoadFromGameDirectory(directory, data.GameFiles, out var problem, out _);
        if (problem is not null)
            Console.WriteLine($"Места: {problem}");
        var shops = new ShopReader(game, roots, data);
        var sample = guide.Tids.FirstOrDefault(shops.IsNpc);
        var vendors = guide.Tids.Select(tid => (Tid: tid, Goods: sample == 0 ? [] : shops.GoodsOf(tid, sample) ?? []))
            .Where(v => v.Goods.Count > 0).SelectMany(v => guide.WorldPlaces(v.Tid).Select(at => new Vendor(v.Tid, shops.Name((uint)v.Tid), at, v.Goods))).ToList();
        var goods = new QuestGoods(vendors);
        var reader = new WorldReader(game, roots, data);
        // Полная таблица игры; чего в ней нет — из дерева «всех»
        var templates = (reader.ReadQuestTable() ?? new Dictionary<int, uint>()).ToDictionary(t => t.Key, t => t.Value);
        foreach (var (id, address, _) in reader.QuestTemplates().Where(t => !templates.ContainsKey(t.Id)))
            templates[id] = address;
        Console.WriteLine($"Торговцев {vendors.Count}, заданий {templates.Count}");
        Console.WriteLine("задание | верхнее | от уровня | кто даёт стоит | когда | предмет | нужно | монет | продают | названия");
        foreach (var (id, address) in templates.Select(t => (t.Key, t.Value)))
        {
            if (reader.ReadQuestCard(address) is not { } card)
                continue;
            var top = card;
            while (top.Quest.ParentId != 0 && templates.TryGetValue(top.Quest.ParentId, out var up) && reader.ReadQuestCard(up) is { } parent)
                top = parent;
            var needs = (card.Quest.Goal == QuestGoals.Collect ? card.Quest.Items : []).Select(i => (When: "цель", Item: i))
                .Concat((card.NeedItems ?? []).Select(i => (When: "взять", Item: i)));
            foreach (var (when, item) in needs)
                if (goods.Sellers(item.Tid, item.Need) is { Count: > 0 } sellers)
                    Console.WriteLine($"{id} | {top.Quest.Id} | {top.MinLevel} | {(top.Quest.GiverNpc == 0 ? "-" : guide.WorldPlaces((int)top.Quest.GiverNpc).Count > 0 ? "да" : "нет")} | {when} | {item.Tid} | {item.Need} | "
                                      + $"{sellers[0].Goods.First(g => g.Tid == item.Tid && !g.NeedsMore).Cost * item.Need} | {sellers.Count} | {top.Quest.Name} — {shops.Name(item.Tid)}");
        }
        return 0;
    }
}
