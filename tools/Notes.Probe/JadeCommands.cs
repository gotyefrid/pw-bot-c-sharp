using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Notes.Core.Calls;
using Notes.Core.Clients;
using Notes.Core.Custom.Jade;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Проверки автояшмы на живом клиенте. jade-market ходит в сеть по команде; jade-shops/jade-read
/// только читают память; jade-open/jade-buy/jade-close шлют пакеты игры (запускает владелец).
/// </summary>
internal static class JadeCommands
{
    public const string Usage = """
      jade-shops             коты рядом, которые торгуют: role id, имя, shop id, число товаров, место
      jade-open ROLEID       открыть лавку кота пакетом 0x23 (role id — из jade-shops, можно 0x…)
      jade-read [ROLEID] [--wait СЕК]  прочитать открытую лавку: товары, tid, цена, остаток, полка
      jade-buy ПОЛКА TID ЦЕНА  купить 1 яшму пакетом 0x25; перед покупкой сверяет лавку и сумку
      jade-close             закрыть лавку пакетом 0x24 и окно Escape
      jade-dialog            прочитать открытое окно NPC: текст и варианты (номер, вид)
      jade-bot [--mask N] [--seconds С]  живой прогон режима «Автояшма» без окна бота
    """;

    public static int Run(ServerProfile profile, string[] args, string command)
    {
        bool action = command is "jade-open" or "jade-buy" or "jade-close";
        using GameProcess game = Program.OpenClient(args,
            action ? GameProcessRights.Execute : GameProcessRights.Read);
        ProfileData data = profile.Data;
        GameRoots roots = GameRoots.Find(game, game.MainModuleBase, data);

        GameCalls? calls = null;
        if (action)
        {
            calls = GameCalls.Open(game, roots, data, CallTransport.Window, out string problem);
            if (calls is null)
            {
                Console.WriteLine($"❌ вызовы игры не подключились: {problem}");
                return 3;
            }
        }

        using (calls)
        {
            var runtime = new JadeRuntime(game, roots, data, calls?.Caller,
                game.MainModuleBase, (uint)game.MainModuleSize, keys: new WindowKeys(game.Pid));

            return command switch
            {
                "jade-shops" => Shops(runtime, game, roots, data),
                "jade-open" => Open(runtime, args),
                "jade-read" => Read(runtime, game, roots, data, args),
                "jade-buy" => Buy(runtime, game, roots, data, args),
                "jade-close" => Close(runtime),
                "jade-dialog" => Dialog(runtime),
                _ => 2,
            };
        }
    }

    private static int Shops(JadeRuntime runtime, GameProcess game, GameRoots roots, ProfileData data)
    {
        var reader = new WorldReader(game, roots, data);
        WorldState world = reader.Read();
        List<PlayerShopView> shops = runtime.ReadPlayerShops(world);
        if (shops.Count == 0)
        {
            Console.WriteLine("Рядом нет котов с открытой лавкой (shopMode != 2).");
            return 0;
        }

        var player = new Vec3(world.Host.Position.X, world.Host.Position.Height, world.Host.Position.Y);
        Console.WriteLine($"Котов с лавками: {shops.Count}");
        foreach (PlayerShopView shop in shops.OrderBy(s => player.DistanceXZ(s.Position)))
        {
            Console.WriteLine($"  role 0x{shop.RoleId:X8} «{shop.Name}»: shop id 0x{shop.ShopId:X8}, "
                              + $"товаров {shop.ItemCount}, место ({shop.Position.X:0.#}; {shop.Position.Z:0.#}), "
                              + $"по земле {player.DistanceXZ(shop.Position):0.0} м, запись 0x{shop.Address:X8}");
        }
        return 0;
    }

    private static int Open(JadeRuntime runtime, string[] args)
    {
        if (args.Length == 0 || !TryNumber(args[0], out uint roleId))
        {
            Console.WriteLine("❌ нужно: jade-open ROLEID");
            return 2;
        }

        bool ok = runtime.Open(roleId, out string error);
        Console.WriteLine(ok
            ? $"✅ пакет 0x23 отправлен: role 0x{roleId:X8}. Дальше — jade-read"
            : $"❌ лавка не открыта: {error}");
        return ok ? 0 : 4;
    }

    private static int Read(JadeRuntime runtime, GameProcess game, GameRoots roots, ProfileData data,
        string[] args)
    {
        uint roleId = 0;
        foreach (string arg in args.TakeWhile(a => a != "--wait"))
        {
            if (TryNumber(arg, out uint value))
            {
                roleId = value;
                break;
            }
        }

        int wait = 8;
        int waitIndex = Array.IndexOf(args, "--wait");
        if (waitIndex >= 0 && waitIndex + 1 < args.Length
            && int.TryParse(args[waitIndex + 1], out int seconds))
            wait = Math.Max(1, seconds);

        var reader = new WorldReader(game, roots, data);
        WorldState world = reader.Read();
        if (world.Host.Address == 0)
        {
            Console.WriteLine("❌ персонаж не в мире");
            return 2;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        string lastError = "";
        while (watch.Elapsed < TimeSpan.FromSeconds(wait))
        {
            if (runtime.ReadOpenShop(world.Host.Address, roleId, out OpenShopView shop, out string error))
            {
                PrintShop(shop);
                return 0;
            }

            lastError = error;
            Thread.Sleep(100);
        }

        Console.WriteLine($"❌ лавка не прочиталась за {wait} с: {lastError}");
        return 4;
    }

    private static int Buy(JadeRuntime runtime, GameProcess game, GameRoots roots, ProfileData data,
        string[] args)
    {
        if (args.Length < 3
            || !TryNumber(args[0], out uint slot)
            || !TryNumber(args[1], out uint tid)
            || !TryNumber(args[2], out uint price))
        {
            Console.WriteLine("❌ нужно: jade-buy ПОЛКА TID ЦЕНА");
            return 2;
        }

        var reader = new WorldReader(game, roots, data);
        WorldState world = reader.Read();
        if (world.Host.Address == 0)
        {
            Console.WriteLine("❌ персонаж не в мире");
            return 2;
        }

        // Перед покупкой сверяем лавку: тот же tid, полка и цена. Чужой товар не покупаем.
        if (!ReadStable(runtime, world.Host.Address, out OpenShopView shop, out string shopError))
        {
            Console.WriteLine($"❌ лавка не подтвердилась перед покупкой: {shopError}");
            return 4;
        }

        ShopItemView? item = shop.Items.FirstOrDefault(i => i.SlotKnown && i.Slot == slot
                                                              && i.Tid == tid && i.Price == price);
        if (item is null || item.Count == 0)
        {
            Console.WriteLine($"❌ в открытой лавке нет товара в наличии: полка {slot}, tid {tid}, цена {price}");
            return 2;
        }

        uint shopId = shop.ShopId;
        uint before = CountInBag(world, tid);
        bool ok = runtime.Buy(shopId, slot, tid, price, out string error);
        if (!ok)
        {
            Console.WriteLine($"❌ покупка не отправлена: {error}");
            return 4;
        }

        Console.WriteLine($"✅ пакет 0x25 отправлен: shop 0x{shopId:X8}, полка {slot}, tid {tid}, цена {price}; "
                          + $"в сумке было {before}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            Thread.Sleep(150);
            world = reader.Read();
            uint after = CountInBag(world, tid);
            if (after > before)
            {
                Console.WriteLine($"✅ в сумке стало {after} (+{after - before}). Лавку закрыть: jade-close");
                return 0;
            }
        }

        world = reader.Read();
        Console.WriteLine($"❌ за 5 с в сумке не прибавилось (tid {tid}: {CountInBag(world, tid)}). "
                          + "Проверьте окно лавки и деньги");
        return 4;
    }

    private static int Dialog(JadeRuntime runtime)
    {
        if (!runtime.ReadDialog(out DialogView dialog, out string error))
        {
            Console.WriteLine($"Окно NPC не прочитано: {error}");
            return 0;
        }

        Console.WriteLine($"Окно NPC 0x{dialog.WindowId:X8}, отпечаток 0x{dialog.Fingerprint:X16}, "
                          + $"вариантов {dialog.Options.Count}");
        foreach (DialogOption option in dialog.Options)
        {
            string text = JadeDialog.NormalizeDialogText(option.Text);
            Console.WriteLine($"  [{option.Index}] {option.Kind}: {text}");
        }
        return 0;
    }

    private static int Close(JadeRuntime runtime)
    {
        bool ok = runtime.Close(out string error);
        Console.WriteLine(ok
            ? "✅ пакет 0x24 отправлен, окно лавки закрыто (Esc)"
            : $"❌ лавка не закрыта: {error}");
        return ok ? 0 : 4;
    }

    private static bool ReadStable(JadeRuntime runtime, uint host, out OpenShopView shop, out string error)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        error = "";
        while (watch.Elapsed < TimeSpan.FromSeconds(6))
        {
            if (runtime.ReadOpenShop(host, 0, out shop, out error))
                return true;
            Thread.Sleep(100);
        }
        shop = new OpenShopView();
        return false;
    }

    private static void PrintShop(OpenShopView shop)
    {
        Console.WriteLine($"✅ лавка прочитана: shop id 0x{shop.ShopId:X8}, кот role 0x{shop.CatWid:X8}, "
                          + $"товаров {shop.Items.Count}");
        for (int i = 0; i < shop.Items.Count; i++)
        {
            ShopItemView item = shop.Items[i];
            string jade = JadeName(item.Tid);
            Console.WriteLine($"  [{i}] tid {item.Tid}{(jade.Length > 0 ? " (" + jade + ")" : "")}, "
                              + $"цена {item.Price}, остаток {item.Count}, "
                              + (item.SlotKnown ? $"полка {item.Slot}" : "полка не прочитана"));
        }
    }

    private static uint CountInBag(WorldState world, uint tid)
    {
        return (uint)world.Inventory.Where(i => i.Tid == tid).Sum(i => Math.Max(0, i.Count));
    }

    private static string JadeName(uint tid)
    {
        for (int level = 1; level <= JadeIds.LevelCount; level++)
            for (int color = 0; color < JadeIds.ColorCount; color++)
                if (JadeIds.Tid(level, (JadeColor)color) == tid)
                    return JadeIds.ColorTitle((JadeColor)color) + ", уровень " + level;
        return "";
    }

    private static bool TryNumber(string text, out uint value)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
