using System;
using Notes.Core.Custom.Jade;
using Xunit;

namespace Notes.Tests.Custom.Jade;

public class CoreTests
{
    private const ulong Now = 1000;
    private const uint Epoch = 1;

    [Fact]
    public void NormalizeRemovesColorCodesAndPunctuation()
    {
        Assert.Equal("Ценный камень - Лучшая награда",
            JadeDialog.NormalizeDialogText("^ffffffЦенный камень - ^ffffffЛучшая награда"));
        Assert.Equal("Хорошо Пойду к ней",
            JadeDialog.NormalizeDialogText("Хорошо.\tПойду  к ней. \u00A0"));
        Assert.Equal("Задание", JadeDialog.NormalizeDialogText("\uFEFFЗадание\u200B"));
        Assert.Equal("Ценный камень - Лучшая награда",
            JadeDialog.NormalizeDialogText("Ценный камень \u2014 Лучшая награда"));
        Assert.Contains("^fff", JadeDialog.NormalizeDialogText("^fffЗадание"));
    }

    [Fact]
    public void ClassifyUsesWholeTextNotSubstring()
    {
        Assert.Equal(DialogKind.Reward, JadeDialog.ClassifyDialogText("Лучшая награда"));
        Assert.Equal(DialogKind.Reward, JadeDialog.ClassifyDialogText("Получить награду."));
        Assert.Equal(DialogKind.QuestOffer, JadeDialog.ClassifyDialogText("^00ff00Ценный камень"));
        Assert.Equal(DialogKind.QuestOffer, JadeDialog.ClassifyDialogText("Безумный камень"));
        Assert.Equal(DialogKind.QuestOrReward,
            JadeDialog.ClassifyDialogText("Ценный камень - Лучшая награда"));
        Assert.Equal(DialogKind.TaskMenu, JadeDialog.ClassifyDialogText("^ff0000Задание"));
        Assert.Equal(DialogKind.TaskRowJade,
            JadeDialog.ClassifyDialogText("Ценный камень - Сила пяти элементов"));
        Assert.Equal(DialogKind.Confirm, JadeDialog.ClassifyDialogText("^ffffffХорошо"));
        Assert.Equal(DialogKind.Confirm, JadeDialog.ClassifyDialogText("Хорошо. Пойду к ней."));
        Assert.Equal(DialogKind.Confirm, JadeDialog.ClassifyDialogText("Хорошо, пойду к нему"));
        Assert.Equal(DialogKind.Confirm, JadeDialog.ClassifyDialogText("ХОРОШО"));
        Assert.Equal(DialogKind.RewardConfirm, JadeDialog.ClassifyDialogText("Ну не скажи"));
        Assert.Equal(DialogKind.Decline, JadeDialog.ClassifyDialogText("Не сейчас."));
        Assert.Equal(DialogKind.Farewell, JadeDialog.ClassifyDialogText("До встречи."));
        Assert.Equal(DialogKind.Unknown, JadeDialog.ClassifyDialogText("Просто строка"));
        Assert.Equal(DialogKind.Unknown, JadeDialog.ClassifyDialogText(""));
    }

    [Fact]
    public void FnvMatches31Values()
    {
        Assert.Equal(1469598103934665603UL, JadeDialog.Fnv1a64(""));
        Assert.Equal(4953267810257967366UL, JadeDialog.Fnv1a64("a"));
        Assert.Equal(16242233503745875709UL, JadeDialog.Fnv1a64("abc"));
        Assert.Equal(12273041922249424366UL, JadeDialog.Fnv1a64("яшма"));
    }

    [Fact]
    public void FingerprintIsStableAndSensitive()
    {
        var options = new[]
        {
            Option(0, "Ценный камень", DialogKind.QuestOffer),
            Option(1, "Лучшая награда", DialogKind.Reward),
        };

        ulong fingerprint = JadeDialog.DialogFingerprint(42, 1, options);
        Assert.Equal(2959904800157437738UL, fingerprint);
        Assert.Equal(fingerprint, JadeDialog.DialogFingerprint(42, 1, options));

        Assert.NotEqual(fingerprint, JadeDialog.DialogFingerprint(43, 1, options));
        Assert.NotEqual(fingerprint, JadeDialog.DialogFingerprint(42, 2, options));
        Assert.NotEqual(fingerprint, JadeDialog.DialogFingerprint(42, 1, Array.Empty<DialogOption>()));

        var changed = new[]
        {
            Option(0, "Ценный камень", DialogKind.QuestOffer),
            Option(2, "Лучшая награда", DialogKind.Reward),
        };
        Assert.NotEqual(fingerprint, JadeDialog.DialogFingerprint(42, 1, changed));
    }

    [Fact]
    public void DialogOfferTakesQuest()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Dialog = Known(new DialogView
        {
            Open = true,
            Options = { Option(0, "Ценный камень", DialogKind.QuestOffer) },
        }, Now);

        Intent intent = JadePolicy.DecideAction(snapshot, ReconciledMemory());

        Assert.Equal(IntentKind.TakeQuest, intent.Kind);
        Assert.Contains("предложение", intent.Detail);
    }

    [Fact]
    public void AmbiguousRewardIsClaimed()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Dialog = Known(new DialogView
        {
            Open = true,
            Options =
            {
                Option(0, "Ценный камень - Лучшая награда", DialogKind.QuestOrReward),
            },
        }, Now);

        Intent intent = JadePolicy.DecideAction(snapshot, ReconciledMemory());

        Assert.Equal(IntentKind.ClaimReward, intent.Kind);
    }

    [Fact]
    public void DialogOfferWinsOverYesterdayReward()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Dialog = Known(new DialogView
        {
            Open = true,
            Options = { Option(0, "Ценный камень", DialogKind.QuestOffer) },
        }, Now);
        var memory = ReconciledMemory();
        memory.RewardExpected = true;

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.TakeQuest, intent.Kind);
    }

    [Fact]
    public void AcceptedQuestBuysMissingJade()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.Accepted, Verified = true }, Now);

        var shop = new PlayerShopView
        {
            RoleId = 900,
            Wid = 900,
            Name = "Кот",
            Position = new Vec3(10, 0, 0),
        };
        snapshot.Market = Known(new MarketView { Shops = { shop } }, Now);

        JadeMemoryState memory = ReconciledMemory();
        memory.Plan.JadeLevel = 3;
        JadeItemPlan white = memory.Plan.Items[(int)JadeColor.White];
        white.Tid = 5294;
        white.AvgPrice = 9000;
        white.Offers.Add(new JadeOffer
        {
            CatId = 1,
            CatWid = shop.Wid,
            Owner = shop.Name,
            Tid = 5294,
            Price = 8000,
            Count = 1,
        });

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.BuyJade, intent.Kind);
        Assert.Equal(5294u, intent.Tid);
        Assert.Equal(9000u, intent.MaxPrice);
        Assert.Equal(900u, intent.CatRoleId);
        Assert.Equal(0, intent.ColorIndex);
        Assert.Contains("белую яшму 3 ур.", intent.Detail);
    }

    [Fact]
    public void YellowJadeAlreadyInBagIsNotBoughtAgain()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.Accepted, Verified = true }, Now);
        snapshot.Bag.Value.Items.Add(
            new BagItemView(JadeIds.Tid(JadeLevel.Level3, JadeColor.Yellow), 1));

        var shop = new PlayerShopView
        {
            RoleId = 900,
            Wid = 900,
            Name = "Кот",
            Position = new Vec3(10, 0, 0),
        };
        snapshot.Market = Known(new MarketView { Shops = { shop } }, Now);

        JadeMemoryState memory = ReconciledMemory();
        memory.Plan.JadeLevel = 3;
        for (int color = 0; color < JadeIds.ColorCount; color++)
        {
            JadeItemPlan item = memory.Plan.Items[color];
            item.Tid = JadeIds.Tid(JadeLevel.Level3, (JadeColor)color);
            item.AvgPrice = 1000;
            item.Offers.Add(new JadeOffer
            {
                CatId = (uint)(color + 1),
                CatWid = shop.Wid,
                Owner = shop.Name,
                Tid = item.Tid,
                Price = 500,
                Count = 1,
            });
        }

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.BuyJade, intent.Kind);
        Assert.NotEqual((int)JadeColor.Yellow, intent.ColorIndex);
        Assert.NotEqual(JadeIds.Tid(JadeLevel.Level3, JadeColor.Yellow), intent.Tid);
        Assert.DoesNotContain("жёлт", intent.Detail);
    }

    [Fact]
    public void AllJadesPresentDelivers()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.Accepted, Verified = true }, Now);
        AddAllJades(snapshot, JadeLevel.Level3);

        JadeMemoryState memory = ReconciledMemory();
        memory.Plan.JadeLevel = 3;

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.DeliverJade, intent.Kind);
        Assert.Contains("все 5 яшм", intent.Detail);
    }

    [Fact]
    public void YesterdayRewardIsClaimed()
    {
        JadeSnapshot snapshot = Snapshot();
        var memory = ReconciledMemory();
        memory.RewardExpected = true;
        memory.RewardClaimedToday = false;
        memory.DeliveredDayKey = "20261209";

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.ClaimReward, intent.Kind);
        Assert.Contains("награду", intent.Detail);
    }

    [Fact]
    public void ClaimRewardOffLeavesRewardInDialog()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Options.ClaimReward = false;
        snapshot.Dialog = Known(new DialogView
        {
            Open = true,
            Options = { Option(0, "Лучшая награда", DialogKind.Reward) },
        }, Now);

        Intent intent = JadePolicy.DecideAction(snapshot, ReconciledMemory());

        Assert.Equal(IntentKind.Done, intent.Kind);
        Assert.Contains("награда не забрана — по настройке", intent.Detail);
    }

    [Fact]
    public void ClaimRewardOffLeavesYesterdayReward()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Options.ClaimReward = false;
        var memory = ReconciledMemory();
        memory.RewardExpected = true;
        memory.RewardClaimedToday = false;

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.Done, intent.Kind);
        Assert.Contains("по настройке", intent.Detail);
    }

    [Fact]
    public void ClaimRewardOffFinishesFinalReady()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Options.ClaimReward = false;
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.FinalReady, Verified = true }, Now);

        Intent intent = JadePolicy.DecideAction(snapshot, ReconciledMemory());

        Assert.Equal(IntentKind.Done, intent.Kind);
        Assert.Contains("по настройке", intent.Detail);
    }

    [Fact]
    public void DisabledMissingColorBlocksInsteadOfBuying()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.Accepted, Verified = true }, Now);
        snapshot.Options.AllowedColorMask = 0x1Fu & ~(1u << (int)JadeColor.Red);
        foreach (JadeColor color in new[]
                 {
                     JadeColor.White, JadeColor.Green, JadeColor.Black, JadeColor.Yellow,
                 })
        {
            snapshot.Bag.Value.Items.Add(new BagItemView(JadeIds.Tid(JadeLevel.Level3, color), 1));
        }

        var shop = new PlayerShopView
        {
            RoleId = 900,
            Wid = 900,
            Name = "Кот",
            Position = new Vec3(10, 0, 0),
        };
        snapshot.Market = Known(new MarketView { Shops = { shop } }, Now);

        JadeMemoryState memory = ReconciledMemory();
        memory.Plan.JadeLevel = 3;
        for (int color = 0; color < JadeIds.ColorCount; color++)
        {
            JadeItemPlan item = memory.Plan.Items[color];
            item.Tid = JadeIds.Tid(JadeLevel.Level3, (JadeColor)color);
            item.AvgPrice = 1000;
            item.Offers.Add(new JadeOffer
            {
                CatWid = shop.Wid,
                Owner = shop.Name,
                Tid = item.Tid,
                Price = 500,
                Count = 1,
            });
        }

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.Blocked, intent.Kind);
        Assert.Contains("красная", intent.Detail);
        Assert.Contains("выключена", intent.Detail);
        Assert.Contains("все 5", intent.Detail);
    }

    [Fact]
    public void DisabledColorAlreadyInBagStillDelivers()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.Accepted, Verified = true }, Now);
        snapshot.Options.AllowedColorMask = 0x1Fu & ~(1u << (int)JadeColor.Red);
        AddAllJades(snapshot, JadeLevel.Level3);

        JadeMemoryState memory = ReconciledMemory();
        memory.Plan.JadeLevel = 3;

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.DeliverJade, intent.Kind);
        Assert.Contains("все 5 яшм", intent.Detail);
    }

    [Fact]
    public void FinalReadyClaimsReward()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.FinalReady, Verified = true }, Now);

        Intent intent = JadePolicy.DecideAction(snapshot, ReconciledMemory());

        Assert.Equal(IntentKind.ClaimReward, intent.Kind);
    }

    [Fact]
    public void DeliveredTodayIsDone()
    {
        JadeSnapshot snapshot = Snapshot();
        JadeMemoryState memory = ReconciledMemory();
        memory.DeliveredDayKey = "20261210";

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.Done, intent.Kind);
        Assert.Contains("награда ждёт", intent.Detail);
    }

    [Fact]
    public void DeliveredTodayRewardWaitsForTomorrowOrManual()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Dialog = Known(new DialogView
        {
            Open = true,
            Options = { Option(0, "Ценный камень - Лучшая награда", DialogKind.QuestOrReward) },
        }, Now);
        JadeMemoryState memory = ReconciledMemory();
        memory.DeliveredDayKey = "20261210";
        memory.RewardExpected = true;
        memory.RewardClaimedToday = false;

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.Done, intent.Kind);
        Assert.Contains("вручную или завтра", intent.Detail);
    }

    [Fact]
    public void CompletedTodayIsDone()
    {
        JadeSnapshot snapshot = Snapshot();
        JadeMemoryState memory = ReconciledMemory();
        memory.CompletedDayKey = "20261210";

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.Done, intent.Kind);
        Assert.Contains("выполнен", intent.Detail);
    }

    [Fact]
    public void LowLevelIsBlocked()
    {
        JadeSnapshot snapshot = Snapshot(level: 29);

        Intent intent = JadePolicy.DecideAction(snapshot, new JadeMemoryState());

        Assert.Equal(IntentKind.Blocked, intent.Kind);
        Assert.Contains("30", intent.Detail);
    }

    [Fact]
    public void StaleMarketBlocksOnWrongCatBase()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.Accepted, Verified = true }, Now);
        snapshot.Market = Known(new MarketView(), Now);
        JadeMemoryState memory = ReconciledMemory();
        memory.WrongMarketCats = 5;

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.Blocked, intent.Kind);
        Assert.Contains("котобаза", intent.Detail);
    }

    [Fact]
    public void UnreconciledQuestNeedsProbe()
    {
        JadeSnapshot snapshot = Snapshot();
        var memory = new JadeMemoryState { DayKey = "20261210" };

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.EnsureQuestState, intent.Kind);
        Assert.Contains("сверка", intent.Detail);
    }

    [Fact]
    public void StaleDialogDoesNotTakeQuest()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Dialog = new Fact<DialogView>
        {
            Value = new DialogView
            {
                Open = true,
                Options = { Option(0, "Ценный камень", DialogKind.QuestOffer) },
            },
            IsKnown = true,
            ObservedAtMs = 0,
            SessionEpoch = Epoch,
        };

        Intent intent = JadePolicy.DecideAction(snapshot, ReconciledMemory());

        Assert.Equal(IntentKind.EnsureQuestState, intent.Kind);
    }

    [Fact]
    public void MissingPlayerWaits()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Player = new Fact<PlayerView> { IsKnown = false };

        Intent intent = JadePolicy.DecideAction(snapshot, ReconciledMemory());

        Assert.Equal(IntentKind.Wait, intent.Kind);
    }

    [Fact]
    public void MissingMarketWaitsBeforeBuying()
    {
        JadeSnapshot snapshot = Snapshot();
        snapshot.Quest = Known(new QuestView { Phase = QuestPhase.Accepted, Verified = true }, Now);
        snapshot.Market = new Fact<MarketView> { IsKnown = false };
        JadeMemoryState memory = ReconciledMemory();
        memory.Plan.JadeLevel = 3;

        Intent intent = JadePolicy.DecideAction(snapshot, memory);

        Assert.Equal(IntentKind.Wait, intent.Kind);
        Assert.Contains("рынка яшмы", intent.Detail);
    }

    [Fact]
    public void FactFreshnessChecksTtlAndEpoch()
    {
        var fact = new Fact<int> { Value = 1, IsKnown = true, ObservedAtMs = 100, SessionEpoch = 2 };

        Assert.True(fact.IsFresh(150, 50, 2));
        Assert.False(fact.IsFresh(151, 50, 2));
        Assert.False(fact.IsFresh(150, 50, 3));
        Assert.False(fact.IsFresh(99, 50, 2));
    }

    [Fact]
    public void StateStoreStartsNewDayAndKeepsYesterdayReward()
    {
        var store = new InMemoryJadeStateStore();
        JadeMemoryState memory = store.Load(1001, 20261210);
        memory.CompletedDayKey = "20261210";
        memory.DeliveredDayKey = "20261210";
        memory.RewardClaimedToday = false;
        memory.Reconciled = true;

        JadeMemoryState nextDay = store.Load(1001, 20261211);

        Assert.Same(memory, nextDay);
        Assert.Equal("20261211", nextDay.DayKey);
        Assert.Equal("", nextDay.CompletedDayKey);
        Assert.True(nextDay.RewardExpected);
        Assert.False(nextDay.Reconciled);
        Assert.Equal(Stage.Reconciling, nextDay.Stage);
    }

    [Fact]
    public void StateStoreDoesNotReuseRoleStateAcrossCharacters()
    {
        var store = new InMemoryJadeStateStore();
        JadeMemoryState first = store.Load(1001, 20261210);
        first.CompletedDayKey = "20261210";

        JadeMemoryState second = store.Load(1002, 20261210);

        Assert.NotSame(first, second);
        Assert.Equal("", second.CompletedDayKey);
        Assert.Equal("20261210", second.DayKey);
    }

    [Fact]
    public void IdsMatch31()
    {
        Assert.Equal(5292u, JadeIds.Tid(1, JadeColor.White));
        Assert.Equal(5294u, JadeIds.Tid(3, JadeColor.White));
        Assert.Equal(5301u, JadeIds.Tid(3, JadeColor.Green));
        Assert.Equal(5315u, JadeIds.Tid(3, JadeColor.Red));
        Assert.Equal(5308u, JadeIds.Tid(3, JadeColor.Black));
        Assert.Equal(5322u, JadeIds.Tid(3, JadeColor.Yellow));
        Assert.Equal(0u, JadeIds.Tid(5, JadeColor.White));

        Assert.Equal(JadeLevel.None, JadeIds.LevelForCharacterLevel(29));
        Assert.Equal(JadeLevel.Level1, JadeIds.LevelForCharacterLevel(30));
        Assert.Equal(JadeLevel.Level2, JadeIds.LevelForCharacterLevel(41));
        Assert.Equal(JadeLevel.Level3, JadeIds.LevelForCharacterLevel(61));
        Assert.Equal(JadeLevel.Level4, JadeIds.LevelForCharacterLevel(81));

        Assert.Equal("Хоу Жень Си", JadeIds.StartNpcForLevel(30)?.Name);
        Assert.Equal("Ду Жо", JadeIds.StartNpcForLevel(61)?.Name);
        Assert.Equal("Кузнец Тан Цзянь", JadeIds.DeliveryNpcForLevel(63)?.Name);
        Assert.True(JadeIds.IsCatZone(530, 650));
        Assert.False(JadeIds.IsCatZone(500, 650));
    }

    [Fact]
    public void StateStoreSavesAndRemovesByRole()
    {
        var store = new InMemoryJadeStateStore();
        var memory = new JadeMemoryState { DayKey = "20261210" };

        store.Save(7, memory);

        Assert.Same(memory, store.Load(7, 20261210));
        store.Remove(7);
        Assert.NotSame(memory, store.Load(7, 20261210));
    }

    [Fact]
    public void StubEngineReportsClosedDialog()
    {
        var engine = new StubJadeEngine();

        Assert.True(engine.ReadDialogView(out DialogView dialog, out _));
        Assert.False(dialog.Open);
        Assert.False(engine.ReadPlayer(out _, out string error));
        Assert.Contains("ReadPlayer", error);
        Assert.Contains("не реализован", error);
    }

    private static JadeSnapshot Snapshot(int level = 62)
    {
        var snapshot = new JadeSnapshot
        {
            NowMs = Now,
            DayKey = 20261210,
            SessionEpoch = Epoch,
        };
        snapshot.Session = Known(new SessionInfo
        {
            Pid = 10,
            RoleId = 1001,
            Host = 0x1000,
        }, Now);
        snapshot.Player = Known(new PlayerView
        {
            Level = level,
            Position = new Vec3(0, 0, 0),
            Environment = PlayerEnvironment.Ground,
        }, Now);
        snapshot.Quest = Known(default(QuestView), Now);
        snapshot.Bag = Known(new BagView { Complete = true, Capacity = 40 }, Now);
        snapshot.Market = Known(new MarketView(), Now);
        snapshot.Dialog = Known(new DialogView { Open = false }, Now);
        return snapshot;
    }

    private static JadeMemoryState ReconciledMemory()
    {
        return new JadeMemoryState { DayKey = "20261210", Reconciled = true };
    }

    private static void AddAllJades(JadeSnapshot snapshot, JadeLevel level)
    {
        foreach (JadeColor color in new[]
                 {
                     JadeColor.White, JadeColor.Green, JadeColor.Red,
                     JadeColor.Black, JadeColor.Yellow,
                 })
        {
            snapshot.Bag.Value.Items.Add(new BagItemView(JadeIds.Tid(level, color), 1));
        }
    }

    private static DialogOption Option(uint index, string text, DialogKind kind)
    {
        return new DialogOption
        {
            Index = index,
            Text = text,
            TextHash = JadeDialog.Fnv1a64(JadeDialog.NormalizeDialogText(text)),
            Kind = kind,
        };
    }

    private static Fact<T> Known<T>(T value, ulong observedAtMs)
    {
        return new Fact<T>
        {
            Value = value,
            IsKnown = true,
            ObservedAtMs = observedAtMs,
            SessionEpoch = Epoch,
        };
    }
}
