using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Custom.Jade;
using Xunit;

namespace Notes.Tests.Custom.Jade;

/// <summary>
/// Котобаза без сети: сценарии цен из jade_test_suite.cpp, разбор синтетических
/// страниц /cats/item/&lt;tid&gt; и проверка, что обновление не блокирует вызывающий
/// поток и не теряет прошлый план при сбое.
/// </summary>
public class MarketTests
{
    private const uint WhiteLevel3 = 5294;

    private static JadeOffer Offer(uint catId, uint price, uint tid = WhiteLevel3,
        uint count = 1)
    {
        return new JadeOffer
        {
            CatId = catId,
            Tid = tid,
            Price = price,
            Count = count,
            X = 533,
            Z = 643,
        };
    }

    private static JadeShoppingPlan Plan(IEnumerable<JadeOffer> offers)
    {
        return JadeMarket.BuildPlan(62, new Vec3(0, 0, 0), offers);
    }

    // ── 5 сценариев из jade_test_suite.cpp ───────────────────────────────────

    [Fact]
    public void OutlierPrice()
    {
        var offers = new List<JadeOffer>();
        for (uint index = 1; index <= 9; index++)
            offers.Add(Offer(index, 100));
        offers.Add(Offer(99, 10000));

        JadeShoppingPlan plan = Plan(offers);

        Assert.Equal(110u, plan.Items[0].AvgPrice);
        Assert.Equal(9, plan.Items[0].Offers.Count);
    }

    [Fact]
    public void MedianEven()
    {
        var offers = new List<JadeOffer>
        {
            Offer(1, 100),
            Offer(2, 200),
            Offer(3, 300),
            Offer(4, 1000),
        };

        JadeShoppingPlan plan = Plan(offers);

        Assert.Equal(275u, plan.Items[0].AvgPrice);
    }

    [Fact]
    public void PerCatMin()
    {
        var offers = new List<JadeOffer>
        {
            Offer(1, 100),
            Offer(1, 1000),
        };

        JadeShoppingPlan plan = Plan(offers);

        Assert.Equal(110u, plan.Items[0].AvgPrice);
        Assert.Single(plan.Items[0].Offers);
    }

    [Fact]
    public void ThinMarketMin()
    {
        var offers = new List<JadeOffer>
        {
            Offer(1, 100),
            Offer(2, 1000),
        };

        JadeShoppingPlan plan = Plan(offers);

        Assert.Equal(110u, plan.Items[0].AvgPrice);
    }

    [Fact]
    public void NoMarketBlocks()
    {
        JadeShoppingPlan plan = Plan(new List<JadeOffer>());

        Assert.Equal(0u, plan.Items[0].AvgPrice);
        Assert.Empty(plan.Items[0].Offers);
        Assert.Equal(-1, plan.Items[0].Chosen);
    }

    // ── Разбор HTML ──────────────────────────────────────────────────────────

    private static string Row(string owner, uint catId, string coordinates, string price,
        string count, string title = "Лавка")
    {
        string link = "https://dbase.pwclassic.net/cats/cat/" + catId + "?server=classic";
        return "<tr>" +
               "<td><a href=\"" + link + "\">" + owner + "</a></td>" +
               "<td><a href=\"" + link + "\">" + title + "</a>" +
               "<span style=\"cursor: pointer\" data-clipboard-text=\"" + coordinates + "\">(" +
               coordinates + ")</span></td>" +
               "<td>яшма</td>" +
               "<td style=\"white-space: nowrap\" class=\"text-center\">" + price + "</td>" +
               "<td style=\"white-space: nowrap\" class=\"text-center\">" + count + "</td>" +
               "<td class=\"text-center\">-</td>" +
               "<td class=\"text-center\">-</td>" +
               "</tr>";
    }

    [Fact]
    public void ParseItemPageReadsSpacesAndNbsp()
    {
        string html =
            "<table><tbody>" +
            Row("Продавец-1", 11, "533 643", "4 890", "12", "Лавка-1") +
            Row("Продавец-2", 12, "536 649", "14&nbsp;490", "3", "Лавка&amp;2") +
            Row("Продавец-3", 13, "540 660", "&nbsp;2&nbsp;000&nbsp;", "7", "Лавка-3") +
            "</tbody></table>";

        Assert.True(JadeMarket.ParseItemPage(html, WhiteLevel3,
            out List<JadeOffer> offers, out string error), error);

        Assert.Equal(3, offers.Count);
        Assert.Equal(4890u, offers[0].Price);
        Assert.Equal(12u, offers[0].Count);
        Assert.Equal(11u, offers[0].CatId);
        Assert.Equal("Продавец-1", offers[0].Owner);
        Assert.Equal("Лавка-1", offers[0].Title);
        Assert.Equal(533f, offers[0].X);
        Assert.Equal(643f, offers[0].Z);
        Assert.Equal(WhiteLevel3, offers[0].Tid);

        Assert.Equal(14490u, offers[1].Price);
        Assert.Equal("Лавка&2", offers[1].Title);

        Assert.Equal(2000u, offers[2].Price);
        Assert.Equal(7u, offers[2].Count);
    }

    [Fact]
    public void ParseItemPageSkipsOutOfZoneAndEmptyStacks()
    {
        string html =
            "<table><tbody>" +
            Row("Вне-зоны", 21, "500 600", "100", "5") +
            Row("Нет-остатка", 22, "533 643", "100", "0") +
            Row("Нет-цены", 23, "534 644", "0", "5") +
            Row("Годный", 24, "535 645", "100", "5") +
            "</tbody></table>";

        Assert.True(JadeMarket.ParseItemPage(html, WhiteLevel3,
            out List<JadeOffer> offers, out string error), error);

        JadeOffer only = Assert.Single(offers);
        Assert.Equal(24u, only.CatId);
        Assert.Equal("Годный", only.Owner);
    }

    [Fact]
    public void ParseItemPageEmptyPageFails()
    {
        Assert.False(JadeMarket.ParseItemPage("<html><body>пусто</body></html>",
            WhiteLevel3, out List<JadeOffer> offers, out string error));
        Assert.Empty(offers);
        Assert.Contains("нет лавок", error);

        Assert.False(JadeMarket.ParseItemPage("", WhiteLevel3,
            out List<JadeOffer> empty, out string emptyError));
        Assert.Empty(empty);
        Assert.Contains("пустой HTML", emptyError);
    }

    [Fact]
    public void ParseItemPageBrokenMarkupDoesNotThrow()
    {
        string brokenRows =
            "<tr><td><a href=\"/cats/cat/31\">Без конца строки" +
            "<tr><td>совсем без ссылки</td></tr>" +
            "<tr><td><a href=\"/cats/cat/32\">Есть ссылка</a></td></tr>";

        Assert.False(JadeMarket.ParseItemPage(brokenRows, WhiteLevel3,
            out List<JadeOffer> offers, out _));
        Assert.Empty(offers);

        string mixed =
            "<table><tbody>" +
            "<tr><td><a href=\"/cats/cat/41\">Битая</a></td></tr>" +
            Row("Целая", 42, "533 643", "100", "5") +
            "</tbody></table>";

        Assert.True(JadeMarket.ParseItemPage(mixed, WhiteLevel3,
            out List<JadeOffer> mixedOffers, out string error), error);
        Assert.Single(mixedOffers);
        Assert.Equal(42u, mixedOffers[0].CatId);
    }

    // ── Кэш, асинхронность и сохранение плана ───────────────────────────────

    private static string OneShopPage(uint tid)
    {
        // Цена одна для всех tid: для плана важно только совпадение tid.
        return "<table><tbody>" +
               Row("Продавец", 1000 + tid, "533 643", "4 890", "5") +
               "</tbody></table>";
    }

    [Fact]
    public async Task RefreshNowIgnoresFreshCache()
    {
        ulong now = 1000;
        int fetches = 0;
        var market = new JadeMarket(null, () => now, tid =>
        {
            Interlocked.Increment(ref fetches);
            return OneShopPage(tid);
        });

        await market.RefreshIfStaleAsync(62, new Vec3(0, 0, 0));
        Assert.Equal(20, fetches);

        // Кэш ещё свежий, но кнопка «Обновить котобазу» должна сходить в сеть.
        now += 1000;
        JadeShoppingPlan forced = await market.RefreshNowAsync(62, new Vec3(0, 0, 0));

        Assert.Equal(40, fetches);
        Assert.True(forced.Valid);
        Assert.NotEmpty(forced.Items[0].Offers);
    }

    [Fact]
    public async Task RefreshIfStaleDoesNotBlockAndKeepsPlanOnFailure()
    {
        ulong now = 1000;
        var gate = new ManualResetEventSlim(false);
        bool fail = false;
        int fetches = 0;
        var market = new JadeMarket(null, () => now, tid =>
        {
            Interlocked.Increment(ref fetches);
            if (!gate.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("тест не открыл ворота");
            if (fail)
                throw new InvalidOperationException("нет связи с котобазой (тест)");
            return OneShopPage(tid);
        });

        Task<JadeShoppingPlan> refresh = market.RefreshIfStaleAsync(62, new Vec3(0, 0, 0));

        // Вызов вернулся, пока HTTP-загрузка ещё стоит на воротах: Tick не ждёт сеть.
        Assert.False(refresh.IsCompleted);
        gate.Set();

        JadeShoppingPlan first = await refresh;
        Assert.True(market.Ready);
        Assert.Equal(20, fetches);
        Assert.NotEmpty(first.Items[0].Offers);
        uint capBefore = first.Items[0].AvgPrice;
        int offersBefore = first.Items[0].Offers.Count;
        Assert.True(capBefore > 0);

        // Кэш свежий: повторный вызов не ходит в сеть.
        now += 1000;
        JadeShoppingPlan cached = await market.RefreshIfStaleAsync(62, new Vec3(0, 0, 0));
        Assert.Equal(20, fetches);
        Assert.Equal(capBefore, cached.Items[0].AvgPrice);

        // Кэш истёк, сеть упала: прежние предложения и потолок сохраняются.
        now += 300001;
        fail = true;
        JadeShoppingPlan afterFailure = await market.RefreshIfStaleAsync(62, new Vec3(0, 0, 0));

        Assert.True(fetches > 20);
        Assert.True(market.Ready);
        Assert.Equal(capBefore, afterFailure.Items[0].AvgPrice);
        Assert.Equal(offersBefore, afterFailure.Items[0].Offers.Count);
        Assert.Contains("предложения яшмы не получены", market.LastWarning);
    }
}
