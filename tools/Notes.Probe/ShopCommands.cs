using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Develop;
using Notes.Core.Clients;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>Справочник игры и торговцы: запись по номеру, товары NPC рядом.</summary>
internal static class ShopCommands
{
    /// <summary>
    /// Лавка ближайшего торговца (в имени — «имя»): товары по вкладкам, цена (у открытой лавки — как в ней, иначе у оружия и брони
    /// — из справочника), у оружия и брони — что даёт и лучше ли надетого. shop [имя]; без имени — все торговцы рядом.
    /// </summary>
    public static int Shop(ServerProfile profile, GameProcess game, string[] args)
    {
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var world = new WorldReader(game, roots, profile.Data).Read();
        var name = args.FirstOrDefault(a => a != "--server" && !uint.TryParse(a, out _) && a != profile.Id) ?? "";
        if (name.Length == 0)
        {
            // Без имени — все торговцы рядом: где и что продают (названия вкладок)
            foreach (var n in world.Npcs.Where(n => n.Shop is { Count: > 0 }).OrderBy(n => n.Offset.Horizontal))
                Console.WriteLine($"{n.Offset.Horizontal,6:0.0} м  {n.Name} (tid {n.Tid}, в {n.Position.X:0.0} {n.Position.Y:0.0} h {n.Position.Height:0.0}): " +
                                  string.Join(", ", n.Shop!.Select(g => g.PageTitle).Distinct()) + $" — {n.Shop!.Count} товаров");
            return 0;
        }
        var seller = world.Npcs.Where(n => n.Shop is { Count: > 0 } && n.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderBy(n => n.Offset.Horizontal).FirstOrDefault();
        if (seller is null)
        {
            Console.WriteLine(name.Length == 0 ? "Рядом нет торговцев" : $"Рядом нет торговца «{name}»");
            return 1;
        }

        var shops = new ShopReader(game, roots, profile.Data);
        var goods = shops.WithPrices(seller.Shop!, world.Host.Address);
        var catalog = GearCatalog.FromGame(shops, System.IO.Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles);
        var offers = GearCompare.Offers(goods, world, catalog).ToDictionary(o => o.Good.Index);
        Console.WriteLine($"{seller.Name} (tid {seller.Tid}), {seller.Offset.Horizontal:0.0} м; деньги {world.Host.Money}, ур. {world.Host.Level}, " +
                          $"класс {PlayerClasses.Name(world.Host.Class)}");
        foreach (var page in goods.GroupBy(g => g.Page))
        {
            Console.WriteLine($"Вкладка {page.Key} «{page.First().PageTitle}»");
            foreach (var g in page)
            {
                var line = $"  {g.Slot,2} (в пакете {g.Index,3})  tid {g.Tid,6}  {g.Price?.ToString() ?? "?",7}  {g.Name}";
                if (offers.TryGetValue(g.Index, out var o))
                    line += $"  [{o.Score}; {Verdict(o)}]";
                Console.WriteLine(line);
            }
        }
        var best = GearCompare.Best(offers.Values, world.Host.Money ?? 0);
        Console.WriteLine(best.Count == 0 ? "Лучше надетого по карману: ничего"
            : "Купить и надеть: " + string.Join("; ", best.Select(o => $"{o.Good.Name} (tid {o.Good.Tid}, {o.Good.Price}) → место {o.Gear.EquipSlot}")));
        return 0;
    }

    /// <summary>
    /// Что из сумки и наград принятых заданий лучше надетого у этого перса (как инструмент агента gear): что важно классу, надетое
    /// (ценное — с причиной), оружие и броня в сумке и в наградах — можно ли надеть, лучше / хуже / спорно и почему; какую награду на
    /// выбор бот возьмёт по классу. gear TID TID… — какую из этих вещей бот взял бы, будь они вариантами награды. Только чтение.
    /// </summary>
    public static int Gear(ServerProfile profile, GameProcess game, string[] args)
    {
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var reader = new WorldReader(game, roots, profile.Data);
        reader.Requests.Quests = true;
        var world = reader.Read();
        var shops = new ShopReader(game, roots, profile.Data);
        var clients = NativeWindows.FindClientProcesses();
        // Камни — по умолчанию настроек заданий: у бота список свой у каждого персонажа
        var stones = new Notes.Core.Settings.QuestSettings().StoneNames;
        var tids = args.TakeWhile(a => a != "--server").Select(a => uint.TryParse(a, out var n) ? n : 0)
            .Where(n => n > 0 && n != game.Pid && !clients.Contains((int)n)).ToList();
        if (tids.Count > 0)
        {
            Console.WriteLine($"Класс {PlayerClasses.Name(world.Host.Class) ?? "?"}");
            foreach (var tid in tids)
            {
                var g = shops.Wearable(tid);
                Console.WriteLine(g is null ? $"  {tid}: не оружие, не броня, не украшение, не знак атаки, не камень души"
                    : $"  {tid} «{g.Name}»: {g.Kind}, вид {g.Group}, ур. {g.Level}, классы 0x{g.Classes:X}, урон {g.DamageLow}–{g.DamageHigh}, " +
                      $"маг. {g.MagicDamageLow}–{g.MagicDamageHigh}, защита {g.Defence}, маг. {g.MagicDefence}, уклонение {g.Dodge}");
            }
            var (pick, why) = QuestRewards.Pick(tids.Select(t => (IReadOnlyList<RewardItem>)[new RewardItem(t, 1)]).ToList(), world.Host.Class,
                shops.Wearable, profile.Data.RewardGear, stones);
            Console.WriteLine($"Взял бы {pick + 1}: {why}");
            return 0;
        }
        var catalog = GearCatalog.FromGame(shops, System.IO.Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles);
        var important = GearCompare.Important(world.Host.Class);
        Console.WriteLine($"Класс {PlayerClasses.Name(world.Host.Class) ?? "?"}, ур. {world.Host.Level}; важно: {(important is null ? "?" : string.Join(", ", important))}");
        Console.WriteLine("Надето:");
        foreach (var i in world.Equipment)
            Console.WriteLine($"  место {i.Slot,2}: {i.Name} (tid {i.Tid}){(GearCompare.Valuable(i, catalog) is { } why ? " — ЦЕННАЯ: " + why : "")}");
        Console.WriteLine("Сумка:");
        foreach (var o in GearCompare.Bag(world, catalog))
            Console.WriteLine($"  ячейка {o.Item!.Slot,2}: {o.Good.Name} (tid {o.Good.Tid}) [{o.Score}; {Verdict(o)}]"
                              + (GearCompare.Valuable(o.Item, catalog) is { } why ? $" — ценная: {why}" : ""));
        Console.WriteLine(world.Quests is null ? "Награды: задания не читаются" : "Награды заданий:");
        foreach (var (quest, choice, o) in GearCompare.Rewards(world, catalog))
            Console.WriteLine($"  {quest.Id} «{quest.Name}», вариант {choice}: {o.Good.Name} (tid {o.Good.Tid}) [{o.Score}; {Verdict(o)}]");
        foreach (var quest in world.Quests ?? [])
        {
            if (quest.RewardChoices is { Count: > 1 } choices)
            {
                var (pick, why) = QuestRewards.Pick(choices, world.Host.Class, shops.Wearable, profile.Data.RewardGear, stones);
                Console.WriteLine($"  {quest.Id} «{quest.Name}»: взял бы награду {pick + 1} из {choices.Count} — {why}");
            }
        }
        return 0;
    }

    // Итог против надетого: нельзя надеть — почему; иначе ЛУЧШЕ / хуже / спорно и разница
    private static string Verdict(GearOffer o)
        => o.CannotWear is { } why ? "нельзя: " + why
            : $"{(o.Better ? "ЛУЧШЕ" : GearCompare.Word(o.Verdict))} — {o.Why}{(o.CurrentValuable is { } v ? $" (надетая ценная: {v})" : "")}";

    /// <summary>
    /// Запись справочника по номеру (tid вещи, NPC, номер услуги): вид, размер и числа — int, float и строка UTF-16 там, где она
    /// похожа на текст. elem НОМЕР [0xОТ 0xДО].
    /// </summary>
    public static int Element(ServerProfile profile, GameProcess game, string[] args)
    {
        var clients = NativeWindows.FindClientProcesses();
        var id = args.TakeWhile(a => a != "--server").Select(a => uint.TryParse(a, out var n) ? n : 0)
            .FirstOrDefault(n => n > 0 && !clients.Contains((int)n));
        var range = args.Where(a => a.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(a => Convert.ToUInt32(a.Substring(2), 16)).ToList();
        var records = new ElementRecords(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data);
        if (id == 0 || records.Find(id, out var kind) is not { } address)
        {
            Console.WriteLine(id == 0 ? "Нужно: elem НОМЕР [0xОТ 0xДО]" : $"Записи {id} в справочнике нет");
            return 1;
        }

        var size = records.SizeOf(kind);
        var from = range.Count > 0 ? range[0] : 0;
        var to = range.Count > 1 ? range[1] : Math.Min(size, 0x400) - 4;
        Console.WriteLine($"Запись {id}: вид 0x{kind:X} ({kind}), адрес 0x{address:X8}, размер 0x{size:X}");
        var block = game.ReadBytes(address + from, (int)(to - from) + 4);
        for (var offset = from; offset <= to; offset += 4)
        {
            var at = (int)(offset - from);
            var u = BitConverter.ToUInt32(block, at);
            var c1 = (char)(u & 0xFFFF);
            var c2 = (char)(u >> 16);
            var text = char.IsLetter(c1) && (c2 == 0 || char.IsLetterOrDigit(c2) || c2 == ' ') ? $"  «{c1}{(c2 == 0 ? "" : c2.ToString())}»" : "";
            Console.WriteLine($"+0x{offset:X3}: 0x{u:X8} {unchecked((int)u),12} {BitConverter.ToSingle(block, at),12:0.##}{text}");
        }
        return 0;
    }

    /// <summary>
    /// Все записи справочника одного вида (номер списка, как «вид» у elem): номер и название — обходом всех корзин таблицы поиска.
    /// elems ВИД.
    /// </summary>
    public static int Elements(ServerProfile profile, GameProcess game, string[] args)
    {
        var clients = NativeWindows.FindClientProcesses();
        var wanted = args.TakeWhile(a => a != "--server").Select(a => uint.TryParse(a, out var n) ? (uint?)n : null)
            .FirstOrDefault(n => n is { } k && !clients.Contains((int)k));
        var e = profile.Data.ElementData;
        if (wanted is not { } kind || e.Manager == 0)
        {
            Console.WriteLine(e.Manager == 0 ? "Справочника нет в профиле" : "Нужно: elems ВИД");
            return 1;
        }
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var shops = new ShopReader(game, roots, profile.Data);
        var keys = new SortedSet<uint>(new ElementRecords(game, roots, profile.Data).Keys(kind));
        foreach (var key in keys)
            Console.WriteLine($"{key,6}  {shops.Name(key)}");
        Console.WriteLine($"Записей вида {kind}: {keys.Count}");
        return 0;
    }
    /// <summary>
    /// Очки «под вещи» (<see cref="StatFloor"/>) для класса перса (или класса из аргумента) по уровням: пол (наибольшие требования вещей
    /// класса не выше уровня и какая вещь), что вложит бот и влезает ли пол в очки уровня; вещи «под другую раскачку», которые не в
    /// счёт. statfloor [КЛАСС]. Только чтение.
    /// </summary>
    public static int StatFloors(ServerProfile profile, GameProcess game, string[] args)
    {
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var world = new WorldReader(game, roots, profile.Data).Read();
        var shops = new ShopReader(game, roots, profile.Data);
        var clients = NativeWindows.FindClientProcesses();
        var cls = args.TakeWhile(a => a != "--server").Select(a => int.TryParse(a, out var n) ? (int?)n : null)
            .FirstOrDefault(n => n is >= 0 and <= 9 && n != game.Pid && !clients.Contains(n.Value)) ?? world.Host.Class;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var gear = shops.AllGear();
        Console.WriteLine($"Вещей в справочнике: {gear.Count} (прочитано за {watch.ElapsedMilliseconds} мс)");
        if (cls is not { } c)
        {
            Console.WriteLine("Класс неизвестен");
            return 1;
        }
        var floor = StatFloor.Make(gear, c, profile.Data.RewardGear);
        if (!floor.Known)
        {
            Console.WriteLine($"Класс {PlayerClasses.Name(c)}: что носит класс, профиль не знает (rewardGear) — пола нет, бот не вкладывает");
            return 1;
        }
        // Влезает: на каждом уровне пол не больше своих очков уровня
        var over = Enumerable.Range(1, StatFloor.MaxLevel).Where(l => Sum(floor.Stats(l)!) > StatBuild.Total(l)).ToList();
        Console.WriteLine(over.Count == 0
            ? $"Класс {PlayerClasses.Name(c)}: пол влезает в очки на всех уровнях 1–{StatFloor.MaxLevel}"
            : $"Класс {PlayerClasses.Name(c)}: пол НЕ влезает в очки на {over.Count} уровнях (с {over[0]}-го: нужно {Sum(floor.Stats(over[0])!)} из {StatBuild.Total(over[0])})");
        Console.WriteLine("Сила/ловкость/выносливость/интеллект, очков нужно / есть:");
        foreach (var level in new[] { 1, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 100, 105 })
        {
            var f = floor.Stats(level)!;
            static string Row(HostStats s) => $"{s.Strength,3}/{s.Agility,3}/{s.Vitality,3}/{s.Energy,3}";
            Console.WriteLine($"{level,3}: пол {Row(f)} ({Sum(f)}/{StatBuild.Total(level)})  бот {Row(StatSheet.Expected(level, floor))}"
                              + (floor.At(level) is { Count: > 0 } needs ? "  " + StatFloor.Text(needs, level) : ""));
        }
        Console.WriteLine($"Не в счёт («под другую раскачку»): {floor.Skipped.Count}");
        foreach (var g in floor.Skipped.OrderBy(g => g.Level).Take(40))
            Console.WriteLine($"  {g.Level,3} ур. «{g.Name}» (tid {g.Tid}): сила {g.Strength}, ловкость {g.Agility}, выносливость {g.Vitality}, интеллект {g.Energy}");
        return 0;
    }

    private static int Sum(HostStats s) => s.Strength + s.Agility + s.Vitality + s.Energy;
}
