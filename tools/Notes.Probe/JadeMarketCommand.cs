using System;
using System.Globalization;
using System.Linq;
using Notes.Core.Custom.Jade;

namespace Notes.Probe;

/// <summary>
/// Живая котобаза без клиента игры: 20 страниц https://dbase.pwclassic.net/cats, разбор,
/// потолки цен и ближайшие лавки. Сеть — только по этой команде.
/// </summary>
internal static class JadeMarketCommand
{
    public const string Usage =
        "  jade-market УРОВЕНЬ [--at X Z]  котобаза: 20 страниц, потолки цен и ближайшие лавки по цветам";

    public static int Run(string[] args)
    {
        if (args.Length == 0 || !TryNumber(args[0], out uint level))
        {
            Console.WriteLine("❌ нужно: jade-market УРОВЕНЬ [--at X Z]");
            return 2;
        }

        Vec3 at = new(0, 0, 0);
        int atIndex = Array.IndexOf(args, "--at");
        if (atIndex >= 0 && atIndex + 2 < args.Length
            && float.TryParse(args[atIndex + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            && float.TryParse(args[atIndex + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
        {
            at = new Vec3(x, 0, z);
        }

        var market = new JadeMarket();
        JadeShoppingPlan plan;
        try
        {
            plan = market.RefreshIfStaleAsync((int)level, at).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Console.WriteLine($"❌ котобаза: {e.Message}");
            return 4;
        }

        Console.WriteLine($"Котобаза: страниц {market.LastPagesRequested}, с ошибкой {market.LastPagesFailed}, "
                          + $"предложений {market.Offers.Count}, обновлено {(market.Ready ? "да" : "нет")}");
        if (market.LastWarning.Length > 0)
            Console.WriteLine($"⚠️ {market.LastWarning}");
        if (!plan.Valid)
        {
            Console.WriteLine($"❌ для уровня персонажа {level} автояшма недоступна (нужен 30+)");
            return 2;
        }

        Console.WriteLine($"Уровень персонажа {level} → яшма уровня {plan.JadeLevel}; "
                          + $"ближайшие лавки считаются от ({at.X:0.#}; {at.Z:0.#})");
        foreach (JadeItemPlan item in plan.Items)
        {
            int total = market.Offers.Count(o => o.Tid == item.Tid);
            Console.WriteLine();
            Console.WriteLine($"{JadeIds.ColorTitle(item.Color)}: tid {item.Tid}, потолок {item.AvgPrice}, "
                              + $"предложений {total} (в плане {item.Offers.Count})");
            foreach (JadeOffer offer in item.Offers.Take(2))
            {
                Console.WriteLine($"  лавка: {offer.Owner}, цена {offer.Price}, остаток {offer.Count}, "
                                  + $"({offer.X:0.#}; {offer.Z:0.#}), cat id {offer.CatId}");
            }
        }

        return market.Offers.Count > 0 ? 0 : 4;
    }

    private static bool TryNumber(string text, out uint value)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
