using System;
using System.Collections.Generic;
using System.Globalization;
using Notes.Core.Custom.Jade;
using Xunit;

namespace Notes.Tests.Custom.Jade;

/// <summary>
/// Сценарные тесты автояшмы без клиента, сети и движения. FakeClock и
/// ScriptedJadeEngine управляют сессией, сумкой, диалогом и лавкой; MoveTo
/// телепортирует. Перенос jade_test_suite.cpp, партия 1 (Probe/Take и базовые).
/// </summary>
public class JadeScenarioTests
{
    // ── Часы ────────────────────────────────────────────────────────────────

    private sealed class FakeClock : IClock
    {
        private ulong _nowMs = 1_000_000;
        private string _day = "20261109";

        public ulong NowMs => _nowMs;

        public string DayText() => _day;

        public string DayText(int offsetHours)
        {
            if (offsetHours == 0 || _day.Length != 8)
                return _day;

            int year = int.Parse(_day.Substring(0, 4), CultureInfo.InvariantCulture);
            int month = int.Parse(_day.Substring(4, 2), CultureInfo.InvariantCulture);
            int day = int.Parse(_day.Substring(6, 2), CultureInfo.InvariantCulture);
            // Тестовые сутки — на границе смены дня, как в C++ FakeClock.
            DateTime local = new DateTime(year, month, day, 23, 30, 0)
                .AddHours(offsetHours);
            return local.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        public void Advance(ulong milliseconds) => _nowMs += milliseconds;

        public void SetDay(string day) => _day = day;
    }

    // ── Управляемый движок ──────────────────────────────────────────────────

    private sealed class ScriptedJadeEngine : JadeEngineBase
    {
        public SessionInfo Session = new();
        public PlayerView Player = new();
        public BagView Bag = new();
        public QuestView Quest = new();
        public DialogView Dialog = new();
        public List<List<DialogOption>> TalkDialogs = new();
        public List<DialogOption> AfterTaskMenu = new();
        public List<DialogOption> AfterTaskRow = new();
        public List<DialogOption> AfterQuestOffer = new();
        public bool AcceptOnConfirm;
        public bool ConfirmAccepted;
        public bool SettleAfterQuestOffer;
        public bool CloseOnReward;
        public int SelectSettleRefusals;
        public bool DeliverOnConfirm;
        public bool TaskListLoading;
        public int TaskListLoadingReads;
        public List<DialogOption> TaskListLoadingOptions = new();
        public List<DialogOption> TaskListAfterLoading = new();
        public List<PlayerShopView> Shops = new();
        public OpenShopView Shop = new();
        public List<NpcCandidate> Npcs = new();

        public uint ShopId = 777;
        public bool FailPlayer;
        public bool FailBag;
        public bool FailQuest;
        public bool FailWorld;
        public bool FailShops;
        public bool ShopOpen;
        public bool ShopReadable = true;
        public bool GrantPurchase;
        public bool TeleportOnMove = true;
        public int ShopUnstableReads;
        public int TalkMisses;
        public uint OpenCatRoleId;
        public uint LastOption;
        public uint LastBuySlot;
        public uint LastBuyPrice;
        public Vec3 LastMovePoint;

        public int InvalidateCalls;
        public int BuyCalls;
        public int ShopReadCalls;
        public int OpenShopCalls;
        public int CloseShopCalls;
        public int TalkCalls;
        public int TalkRefusals;
        public int SelectCalls;
        public int MoveCalls;
        public int AbortCalls;

        public override bool ReadSessionInfo(out SessionInfo session, out string error)
        {
            session = Session;
            error = "";
            return true;
        }

        public override bool ReadPlayer(out PlayerView player, out string error)
        {
            player = Player;
            if (FailPlayer)
            {
                error = "scripted player read failure";
                return false;
            }
            error = "";
            return true;
        }

        public override bool ReadInventory(out List<BagItemView> items, out string error)
        {
            items = Bag.Items;
            error = "";
            return !FailBag;
        }

        public override bool ReadBag(out BagView bag, out string error)
        {
            bag = Bag;
            if (FailBag)
            {
                error = "scripted bag read failure";
                return false;
            }
            error = "";
            return true;
        }

        public override bool ReadQuest(out QuestView quest, out string error)
        {
            quest = Quest;
            if (FailQuest)
            {
                error = "scripted quest read failure";
                return false;
            }
            error = "";
            return true;
        }

        public override bool ReadPlayerShops(out List<PlayerShopView> shops, out string error)
        {
            shops = Shops;
            if (FailShops)
            {
                error = "scripted market read failure";
                return false;
            }
            error = "";
            return true;
        }

        public override bool FindNpcCandidates(JadeNpc npc, out List<NpcCandidate> candidates,
            out string error)
        {
            candidates = Npcs;
            if (FailWorld || Npcs.Count == 0)
            {
                error = "scripted world read failure";
                return false;
            }
            error = "";
            return true;
        }

        public override bool MoveTo(Vec3 point, float arriveRadius, out string error)
        {
            MoveCalls++;
            LastMovePoint = point;
            if (TeleportOnMove)
            {
                // Телепорт: пост-условие NearPoint выполняется на следующем тике.
                Player.Position = point;
            }
            error = "";
            return true;
        }

        public override bool TalkNpc(uint wid, out string error)
        {
            TalkCalls++;
            if (TalkRefusals > 0)
            {
                TalkRefusals--;
                error = "settle: клиент ещё закрывает диалог";
                return false;
            }
            if (TalkMisses > 0)
            {
                // Пакет ушёл, но диалог ещё не открылся.
                TalkMisses--;
                error = "";
                return true;
            }
            Dialog.Open = true;
            if (TalkDialogs.Count > 0)
            {
                Dialog.Options = TalkDialogs[0];
                TalkDialogs.RemoveAt(0);
            }
            error = "";
            return true;
        }

        public override bool SelectDialogOption(uint index, out string error)
        {
            SelectCalls++;
            LastOption = index;
            DialogKind selected = DialogKind.Unknown;
            if (index < Dialog.Options.Count)
                selected = JadeDialog.ClassifyDialogText(Dialog.Options[(int)index].Text);

            if (selected == DialogKind.TaskMenu && AfterTaskMenu.Count > 0)
            {
                if (TaskListLoading)
                {
                    TaskListAfterLoading = AfterTaskMenu;
                    TaskListLoadingReads = 2;
                    Dialog.Options = TaskListLoadingOptions;
                }
                else
                {
                    Dialog.Options = AfterTaskMenu;
                }
                error = "";
                return true;
            }
            if (selected == DialogKind.TaskRowJade && AfterTaskRow.Count > 0)
            {
                Dialog.Options = AfterTaskRow;
                error = "";
                return true;
            }
            if (selected == DialogKind.QuestOffer && AfterQuestOffer.Count > 0)
            {
                Dialog.Options = AfterQuestOffer;
                if (SettleAfterQuestOffer)
                    SelectSettleRefusals = 1;
                error = "";
                return true;
            }
            if (selected == DialogKind.Confirm && AcceptOnConfirm)
            {
                ConfirmAccepted = true;
                Quest.Phase = QuestPhase.Accepted;
                Quest.Verified = true;
                Quest.JournalAccepted = true;
                Dialog.Open = false;
                error = "";
                return true;
            }
            if ((selected == DialogKind.Reward ||
                 selected == DialogKind.QuestOrReward) && CloseOnReward)
            {
                Dialog.Open = false;
                error = "";
                return true;
            }
            if (selected == DialogKind.Confirm && DeliverOnConfirm)
            {
                for (int color = 0; color < JadeIds.ColorCount; color++)
                {
                    uint tid = JadeIds.Tid(3, (JadeColor)color);
                    Bag.Items.RemoveAll(item => item.Tid == tid);
                }
                Dialog.Open = false;
                error = "";
                return true;
            }
            error = "";
            return true;
        }

        public override bool SelectDialogOptionChecked(uint index, ulong fingerprint,
            out string error)
        {
            if (SelectSettleRefusals > 0)
            {
                // Как JadeEngine после успешного клика: окно ещё перестраивается.
                SelectSettleRefusals--;
                error = "settle: окно диалога ещё перестраивается";
                return false;
            }
            return base.SelectDialogOptionChecked(index, fingerprint, out error);
        }

        public override bool CloseDialog(out string error)
        {
            Dialog.Open = false;
            error = "";
            return true;
        }

        public override bool ReadDialogOptions(out List<string> options, out string error)
        {
            options = new List<string>();
            if (!Dialog.Open)
            {
                error = "dialog closed";
                return false;
            }
            foreach (DialogOption option in Dialog.Options)
                options.Add(option.Text);
            error = "";
            return true;
        }

        public override bool ReadDialogView(out DialogView dialog, out string error)
        {
            if (Dialog.Open && TaskListLoadingReads > 0)
            {
                Dialog.Options = TaskListLoadingOptions;
                TaskListLoadingReads--;
                if (TaskListLoadingReads == 0)
                    Dialog.Options = TaskListAfterLoading;
            }

            dialog = new DialogView
            {
                Open = Dialog.Open,
                WindowId = 1,
                WindowKind = 1,
                Options = new List<DialogOption>(),
            };
            foreach (DialogOption source in Dialog.Options)
            {
                dialog.Options.Add(new DialogOption
                {
                    Index = (uint)dialog.Options.Count,
                    Text = source.Text,
                    TextHash = JadeDialog.Fnv1a64(
                        JadeDialog.NormalizeDialogText(source.Text)),
                    Kind = JadeDialog.ClassifyDialogText(source.Text),
                });
            }
            if (dialog.Open)
            {
                dialog.Fingerprint = JadeDialog.DialogFingerprint(dialog.WindowId,
                    dialog.WindowKind, dialog.Options);
            }
            error = "";
            return true;
        }

        public override bool OpenPlayerShop(uint catRoleId, out string error)
        {
            OpenShopCalls++;
            ShopOpen = true;
            OpenCatRoleId = catRoleId;
            error = "";
            return true;
        }

        public override bool ReadOpenShop(uint catRoleId, out OpenShopView shop, out string error)
        {
            return ReadShop(catRoleId, out shop, out error);
        }

        public override bool ReadShop(uint catRoleId, out OpenShopView shop, out string error)
        {
            ShopReadCalls++;
            shop = new OpenShopView();
            if (!ShopOpen || !ShopReadable)
            {
                error = "shop not open";
                return false;
            }
            if (ShopUnstableReads > 0)
            {
                ShopUnstableReads--;
                error = "shop unstable";
                return false;
            }
            shop.CatWid = catRoleId;
            shop.ShopId = ShopId;
            foreach (ShopItemView item in Shop.Items)
            {
                shop.Items.Add(new ShopItemView
                {
                    Tid = item.Tid,
                    Price = item.Price,
                    Count = item.Count,
                    Slot = item.Slot,
                    SlotKnown = item.SlotKnown,
                });
            }
            error = "";
            return shop.Items.Count > 0;
        }

        public override bool ReadShopId(out uint shopId, out string error)
        {
            shopId = ShopId;
            error = "";
            return true;
        }

        public override bool ReadShopWindowOpen(out bool open, out string error)
        {
            open = ShopOpen;
            error = "";
            return true;
        }

        public override bool BuyItemFromPlayerShop(ShopItemView item, uint count, out string error)
        {
            BuyCalls++;
            LastBuySlot = item.Slot;
            LastBuyPrice = item.Price;
            if (GrantPurchase)
            {
                bool merged = false;
                for (int index = 0; index < Bag.Items.Count; index++)
                {
                    BagItemView existing = Bag.Items[index];
                    if (existing.Tid == item.Tid)
                    {
                        existing.Count += 1;
                        Bag.Items[index] = existing;
                        merged = true;
                        break;
                    }
                }
                if (!merged)
                    Bag.Items.Add(new BagItemView(item.Tid, 1));
                // После покупки счётчик товара меняется: два чтения подряд не
                // совпадут, как в живом ReadOpenShop.
                ShopUnstableReads = 2;
            }
            error = "";
            return true;
        }

        public override bool BuyJadeDirect(uint tid, uint slot, uint count, uint price,
            out string error)
        {
            BuyCalls++;
            LastBuySlot = slot;
            LastBuyPrice = price;
            if (GrantPurchase)
                Bag.Items.Add(new BagItemView(tid, 1));
            error = "";
            return true;
        }

        public override void ClosePlayerShop()
        {
            CloseShopCalls++;
            ShopOpen = false;
            ShopId = 0;
        }

        public override void InvalidateCaches() => InvalidateCalls++;

        public override void AbortAction() => AbortCalls++;
    }

    // ── Общая сцена ─────────────────────────────────────────────────────────

    private sealed class Scenario
    {
        public readonly FakeClock Clock = new();
        public readonly ScriptedJadeEngine Engine = new();
        public readonly Options Options = new();
        public readonly InMemoryJadeStateStore Store = new();
        public JadeOrchestrator Bot = null!;

        public Scenario()
        {
            Options.PersistState = false;
            Options.DirectBuy = false;
            Options.ResyncCooldownMs = 500;
            Options.RejectTtlMs = 10000;
            Options.BuyConfirmTimeoutMs = 10000;

            Engine.Session.Pid = 4242;
            Engine.Session.RoleId = 42;
            Engine.Session.Host = 0x1000;
            Engine.Session.Session = 0x2000;
            Engine.Session.World = 0x3000;
            Engine.Session.Character = "Тестовый";

            Engine.Player.Host = 0x1000;
            Engine.Player.Level = 62;
            Engine.Player.Position = new Vec3(0, 0, 0);

            Engine.Bag.Complete = true;
            Engine.Bag.Capacity = 40;

            Engine.Quest.Phase = QuestPhase.Accepted;
            Engine.Quest.Verified = true;

            Engine.Npcs.Add(new NpcCandidate
            {
                Wid = 500,
                Position = new Vec3(0, 0, 0),
                Distance = 0,
            });

            Engine.Shops.Add(new PlayerShopView
            {
                Wid = 900,
                Name = "Кот",
                Position = new Vec3(0, 0, 0),
                InShopMode = true,
            });

            Engine.Shop.Items.Add(new ShopItemView
            {
                Tid = 5294,
                Price = 1,
                Count = 5,
                Slot = 2,
                SlotKnown = true,
            });

            Engine.Dialog.Options.Add(Option("До встречи", DialogKind.Farewell));
            Engine.Dialog.Open = false;
        }

        public void Start()
        {
            Bot = new JadeOrchestrator(Engine, Store, Options, Clock);
            var plan = new JadeShoppingPlan
            {
                Valid = true,
                CharacterLevel = Engine.Player.Level,
                JadeLevel = (int)JadeIds.LevelForCharacterLevel(Engine.Player.Level),
            };
            for (int color = 0; color < JadeIds.ColorCount; color++)
            {
                plan.Items[color].Tid = JadeIds.Tid(plan.JadeLevel, (JadeColor)color);
                plan.Items[color].AvgPrice = 1000;
            }
            Bot.SetShoppingPlan(plan);
            Bot.Start();
        }

        public void Pump(int ticks, ulong stepMs = 300)
        {
            for (int index = 0; index < ticks; index++)
            {
                Clock.Advance(stepMs);
                Bot.Update();
            }
        }

        /// <summary>Быстрый довод до отправленной покупки: сессия + сверка + Buy.</summary>
        public bool DriveToPurchase()
        {
            Start();
            Pump(3);
            Bot.SeedMemoryForTest(new JadeMemoryState
            {
                DayKey = Clock.DayText(),
                Reconciled = true,
                Stage = Stage.Reconciling,
            });
            for (int index = 0; index < 40 && Engine.BuyCalls == 0 && Bot.Running; index++)
            {
                Clock.Advance(250);
                Bot.Update();
            }
            return Engine.BuyCalls == 1;
        }

        /// <summary>Довести до «награда получена».</summary>
        public bool DriveToRewardClaim()
        {
            Start();
            Pump(1);
            Bot.SeedMemoryForTest(new JadeMemoryState
            {
                DayKey = Clock.DayText(),
                Reconciled = true,
                RewardExpected = true,
                RewardClaimedToday = false,
                DeliveredDayKey = "20261108",
                Stage = Stage.Reconciling,
            });

            Engine.Dialog.Options = new List<DialogOption>
            {
                Option("^ffffffЦенный камень - ^ffffffЛучшая награда",
                    DialogKind.QuestOrReward),
            };
            Engine.Dialog.Open = true;

            Pump(1); // ClaimReward: выбор намерения
            Pump(1); // TickClaim Start -> ReadDialog
            Pump(1); // нажать пункт награды
            Engine.Dialog.Open = false;
            Pump(2);
            Clock.Advance(Options.RewardConfirmMs + 1);
            Bot.Update();
            return Bot.Running && Bot.State == Stage.Reconciling &&
                   Bot.Memory.RewardClaimedToday;
        }
    }

    private static DialogOption Option(string text, DialogKind kind)
    {
        return new DialogOption
        {
            Text = text,
            Kind = kind,
            TextHash = JadeDialog.Fnv1a64(JadeDialog.NormalizeDialogText(text)),
        };
    }

    private static void FillShopWithAllJades(Scenario scenario, bool grantPurchase)
    {
        scenario.Engine.GrantPurchase = grantPurchase;
        scenario.Engine.Shop.Items.Clear();
        for (int color = 0; color < JadeIds.ColorCount; color++)
        {
            scenario.Engine.Shop.Items.Add(new ShopItemView
            {
                Tid = JadeIds.Tid(3, (JadeColor)color),
                Price = 10,
                Count = 1,
                Slot = (uint)(color + 1),
                SlotKnown = true,
            });
        }
    }

    private static void AddAllJades(Scenario scenario)
    {
        for (int color = 0; color < JadeIds.ColorCount; color++)
            scenario.Engine.Bag.Items.Add(new BagItemView(JadeIds.Tid(3, (JadeColor)color), 1));
    }

    // ── 1. Полночь и смена сессии ────────────────────────────────────────────

    [Fact]
    public void MidnightAndSessionReset()
    {
        var scenario = new Scenario();
        scenario.Clock.SetDay("20261109");
        scenario.Start();
        scenario.Pump(3);

        int epochBefore = scenario.Bot.SessionEpoch;
        int invalidateBefore = scenario.Engine.InvalidateCalls;

        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = "20261109",
            CompletedDayKey = "20261109",
            Reconciled = false,
            Stage = Stage.Reconciling,
        });
        scenario.Engine.FailWorld = true;

        scenario.Clock.Advance(5 * 60 * 1000);
        scenario.Clock.SetDay("20261110");
        scenario.Engine.FailWorld = false;
        scenario.Bot.Update();

        Assert.True(scenario.Bot.SessionEpoch > epochBefore);
        Assert.True(scenario.Engine.InvalidateCalls > invalidateBefore);
        Assert.Equal("", scenario.Bot.Memory.CompletedDayKey);
        Assert.Equal("20261110", scenario.Bot.Memory.DayKey);
        Assert.True(scenario.Bot.State is Stage.Reconciling or Stage.NeedsQuest);
    }

    // ── 2. Слот не прочитан (P0-5) ───────────────────────────────────────────

    [Fact]
    public void SlotUnknownAbortsPurchase()
    {
        var scenario = new Scenario();
        scenario.Engine.Shop.Items[0].SlotKnown = false;
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        scenario.Pump(30, 250);

        Assert.Equal(0, scenario.Engine.BuyCalls);
        Assert.True(scenario.Engine.CloseShopCalls > 0);
        Assert.True(scenario.Bot.Memory.CatRejected(900, scenario.Clock.NowMs));
        Assert.True(scenario.Bot.State is Stage.Reconciling or Stage.NeedsJades);
    }

    // ── 3. Лавка не подтверждается — кот в TTL-карантине ─────────────────────

    [Fact]
    public void ShopOpenTimeoutQuarantinesCat()
    {
        var scenario = new Scenario();
        scenario.Options.ShopOpenTimeoutMs = 2000;
        scenario.Engine.ShopReadable = false;
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        scenario.Pump(50, 300);

        Assert.Equal(0, scenario.Engine.BuyCalls);
        Assert.True(scenario.Bot.Memory.CatRejected(900, scenario.Clock.NowMs));
        Assert.True(scenario.Bot.Running);
    }

    // ── 3.1. Медленный ответ сервера на открытие лавки ───────────────────────

    [Fact]
    public void SlowShopConfirmation()
    {
        var scenario = new Scenario();
        scenario.Options.ShopOpenTimeoutMs = 30000;
        scenario.Engine.ShopReadable = false;
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        for (int index = 0; index < 80 && scenario.Engine.OpenShopCalls == 0; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        Assert.Equal(1, scenario.Engine.OpenShopCalls);

        scenario.Pump(40, 300);
        Assert.False(scenario.Bot.Memory.CatRejected(900, scenario.Clock.NowMs));
        Assert.Equal(0, scenario.Engine.BuyCalls);

        scenario.Engine.ShopReadable = true;
        scenario.Pump(20, 300);

        Assert.True(scenario.Engine.BuyCalls > 0);
    }

    // ── 4. Лаг сервера при покупке ───────────────────────────────────────────

    [Fact]
    public void BuyTimeoutStartsTtlQuarantine()
    {
        var scenario = new Scenario();
        scenario.Engine.Shop.Items[0].SlotKnown = true;
        scenario.Engine.GrantPurchase = false;
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        for (int index = 0; index < 40 && scenario.Engine.BuyCalls == 0; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        Assert.Equal(1, scenario.Engine.BuyCalls);

        scenario.Clock.Advance(scenario.Options.BuyConfirmTimeoutMs + 1);
        scenario.Bot.Update();

        Assert.Equal(1, scenario.Engine.BuyCalls);
        Assert.True(scenario.Bot.ResyncStreak >= 1);
        Assert.True(scenario.Bot.Memory.CatRejected(900, scenario.Clock.NowMs));
        Assert.Equal(Stage.Reconciling, scenario.Bot.State);
        Assert.True(scenario.Bot.Running);
    }

    // ── 4.1. Сбой чтения сумки в WaitBag ─────────────────────────────────────

    [Fact]
    public void BagReadFailureDuringWaitBag()
    {
        var scenario = new Scenario();
        Assert.True(scenario.DriveToPurchase());

        scenario.Engine.FailBag = true;
        scenario.Clock.Advance(200);
        scenario.Bot.Update();

        Assert.True(scenario.Bot.Running);
        Assert.False(scenario.Bot.Snapshot.Bag.IsKnown);

        scenario.Clock.Advance(scenario.Options.BuyConfirmTimeoutMs + 1);
        scenario.Bot.Update();

        Assert.True(scenario.Bot.ResyncStreak >= 1);
        Assert.True(scenario.Bot.Running);
    }

    // ── 5. Секундная потеря мира (P0-6) ──────────────────────────────────────

    [Fact]
    public void WorldLossIsNotPermanentFail()
    {
        var scenario = new Scenario();
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });

        scenario.Engine.FailWorld = true;
        scenario.Clock.Advance(300);
        scenario.Bot.Update();
        scenario.Clock.Advance(300);
        scenario.Bot.Update();

        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);

        scenario.Engine.FailWorld = false;
        scenario.Clock.Advance(scenario.Options.RejectTtlMs + 1);
        scenario.Pump(4);

        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 6. Половина дедлайна — повторной покупки нет ─────────────────────────

    [Fact]
    public void NoDoubleBuyAtHalfDeadline()
    {
        var scenario = new Scenario();
        Assert.True(scenario.DriveToPurchase());
        Assert.Equal(1, scenario.Engine.BuyCalls);

        scenario.Clock.Advance(scenario.Options.BuyConfirmTimeoutMs / 2);
        scenario.Bot.Update();

        Assert.Equal(1, scenario.Engine.BuyCalls);
        Assert.True(scenario.Bot.Running);
    }

    // ── 7. Смена хоста/релог посреди покупки (P0-8) ──────────────────────────

    [Fact]
    public void HostChangeAbortsTransaction()
    {
        var scenario = new Scenario();
        Assert.True(scenario.DriveToPurchase());

        int epochBefore = scenario.Bot.SessionEpoch;
        int invalidateBefore = scenario.Engine.InvalidateCalls;
        int buyBefore = scenario.Engine.BuyCalls;

        scenario.Engine.Session.Host = 0x2000;
        scenario.Engine.Session.RoleId = 43;
        scenario.Engine.Player.Host = 0x2000;
        scenario.Clock.Advance(200);
        scenario.Bot.Update();

        Assert.True(scenario.Bot.SessionEpoch > epochBefore);
        Assert.True(scenario.Engine.InvalidateCalls > invalidateBefore);
        Assert.Equal(buyBefore, scenario.Engine.BuyCalls);
        Assert.Equal(Stage.Reconciling, scenario.Bot.State);
        Assert.True(scenario.Bot.Running);
    }

    // ── 8. Хранилище состояния по RoleID (адаптация файлового теста) ─────────

    [Fact]
    public void StateStoreUsesRoleIdOnly()
    {
        var store = new InMemoryJadeStateStore();
        JadeMemoryState first = store.Load(1001, 20261109);
        first.DeliveredDayKey = "20261109";
        store.Save(1001, first);
        JadeMemoryState second = store.Load(1002, 20261109);
        JadeMemoryState firstAgain = store.Load(1001, 20261109);

        Assert.Same(first, firstAgain);
        Assert.NotSame(first, second);
        Assert.Equal("20261109", second.DayKey);
        Assert.Equal("", second.DeliveredDayKey);
    }

    // ── 9. Несколько копий NPC / таймаут навигации ───────────────────────────

    [Fact]
    public void NearestNpcAndNavigationTimeout()
    {
        var scenario = new Scenario();
        scenario.Options.MoveTimeoutMs = 1000;
        scenario.Engine.TeleportOnMove = false;
        scenario.Engine.Npcs.Clear();
        scenario.Engine.Npcs.Add(new NpcCandidate
        {
            Wid = 700,
            Position = new Vec3(10000, 0, 0),
            Distance = 0,
        });
        scenario.Engine.Npcs.Add(new NpcCandidate
        {
            Wid = 701,
            Position = new Vec3(100, 0, 0),
            Distance = 0,
        });

        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });

        for (int index = 0; index < 30 && scenario.Bot.ResyncStreak == 0; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }

        Assert.True(scenario.Engine.MoveCalls > 0);
        Assert.True(scenario.Engine.LastMovePoint.X > 9000);
        Assert.True(scenario.Bot.ResyncStreak >= 1);
        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 9.1. Сторожевой таймер: движение — прогресс, стойка — зависание ───────

    private static Scenario StartBuyMoveToFarCat()
    {
        var scenario = new Scenario();
        scenario.Engine.TeleportOnMove = false;
        scenario.Engine.Shops[0].RoleId = 900;
        scenario.Engine.Shops[0].Position = new Vec3(200, 0, 200);
        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        for (int index = 0; index < 40 && scenario.Engine.MoveCalls == 0; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        return scenario;
    }

    [Fact]
    public void LongMoveWithRealMovementDoesNotResync()
    {
        Scenario scenario = StartBuyMoveToFarCat();
        Assert.True(scenario.Engine.MoveCalls > 0);

        Vec3 position = scenario.Engine.Player.Position;
        for (int index = 0; index < 170; index++)
        {
            scenario.Clock.Advance(300);
            position = new Vec3(position.X + 1.0f, position.Y, position.Z);
            scenario.Engine.Player.Position = position;
            scenario.Bot.Update();
        }

        Assert.Equal(0, scenario.Bot.ResyncStreak);
        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    [Fact]
    public void MoveWithoutMovementResyncsAfterWatchdog()
    {
        Scenario scenario = StartBuyMoveToFarCat();
        Assert.True(scenario.Engine.MoveCalls > 0);

        for (int index = 0; index < 200 && scenario.Bot.ResyncStreak == 0; index++)
        {
            scenario.Clock.Advance(300);
            scenario.Bot.Update();
        }

        Assert.True(scenario.Bot.ResyncStreak >= 1);
        Assert.True(scenario.Bot.Running);
    }

    [Fact]
    public void BuyMoveTimeoutQuarantinesCat()
    {
        Scenario scenario = StartBuyMoveToFarCat();
        Assert.True(scenario.Engine.MoveCalls > 0);

        for (int index = 0; index < 200 && scenario.Bot.ResyncStreak == 0; index++)
        {
            scenario.Clock.Advance(300);
            scenario.Bot.Update();
        }

        Assert.True(scenario.Bot.ResyncStreak >= 1);
        Assert.True(scenario.Bot.Memory.CatRejected(900, scenario.Clock.NowMs));
    }

    // ── 10. Дальний NPC: движение вместо полёта, без Blocked ─────────────────

    [Fact]
    public void FarOnlyNpcMovesNotBlocks()
    {
        var scenario = new Scenario();
        scenario.Engine.Npcs.Clear();
        scenario.Engine.Npcs.Add(new NpcCandidate
        {
            Wid = 0,
            Position = new Vec3(10000, 0, 0),
            Distance = 0,
        });

        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });

        scenario.Pump(6);

        Assert.True(scenario.Engine.MoveCalls > 0);
        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 11. Очень дальний NPC: подход через MoveTo, посадки нет ──────────────

    [Fact]
    public void FarNpcMovesAndArrives()
    {
        var scenario = new Scenario();
        scenario.Engine.Npcs.Clear();
        scenario.Engine.Npcs.Add(new NpcCandidate
        {
            Wid = 0,
            Position = new Vec3(2500, 0, 0),
            Distance = 0,
        });

        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });

        scenario.Pump(6, 300);

        Assert.True(scenario.Engine.MoveCalls > 0);
        Assert.True(scenario.Engine.MoveCalls <= 1);
        Assert.True(scenario.Engine.LastMovePoint.DistanceXZ(new Vec3(2500, 0, 0)) <= 5.5f);
        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 12. В воздухе нет полёта: диалог открывается напрямую ────────────────

    [Fact]
    public void AirEnvironmentTalksDirectly()
    {
        var scenario = new Scenario();
        scenario.Engine.Npcs.Clear();
        scenario.Engine.Npcs.Add(new NpcCandidate
        {
            Wid = 500,
            Position = new Vec3(0, 0, 0),
            Distance = 0,
        });
        scenario.Engine.Player.Environment = PlayerEnvironment.Air;

        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });

        scenario.Pump(10, 250);

        Assert.True(scenario.Engine.TalkCalls > 0);
        Assert.True(scenario.Bot.Running);
    }

    // ── 13. Диалог важнее памяти о вчерашней награде (чистая политика) ───────

    [Fact]
    public void DialogPriorityOverRewardMemory()
    {
        var snapshot = new JadeSnapshot
        {
            NowMs = 1000,
            SessionEpoch = 1,
            Options = new Options(),
        };
        snapshot.Session = Known(new SessionInfo { RoleId = 1, Pid = 1 }, 1000);
        snapshot.Player = Known(new PlayerView { Level = 62 }, 1000);
        snapshot.Bag = Known(new BagView { Complete = true, Capacity = 40 }, 1000);
        snapshot.Dialog = Known(new DialogView
        {
            Open = true,
            Options = { Option("^ffffffЦенный камень", DialogKind.QuestOffer) },
        }, 1000);
        var memory = new JadeMemoryState { Reconciled = true, RewardExpected = true };

        Intent take = JadePolicy.DecideAction(snapshot, memory);
        Assert.Equal(IntentKind.TakeQuest, take.Kind);

        snapshot.Dialog.Value.Options = new List<DialogOption>
        {
            Option("^ffffffЦенный камень - ^ffffffЛучшая награда",
                DialogKind.QuestOrReward),
        };
        Intent claim = JadePolicy.DecideAction(snapshot, memory);
        Assert.Equal(IntentKind.ClaimReward, claim.Kind);
    }

    private static Fact<T> Known<T>(T value, ulong observedAtMs)
    {
        return new Fact<T>
        {
            Value = value,
            IsKnown = true,
            ObservedAtMs = observedAtMs,
            SessionEpoch = 1,
        };
    }

    // ── 14. После награды за сегодняшнюю сдачу нужен новый квест ─────────────

    [Fact]
    public void RewardThenNewQuest()
    {
        var scenario = new Scenario();
        Assert.True(scenario.DriveToRewardClaim());
        Assert.Equal("", scenario.Bot.Memory.CompletedDayKey);

        scenario.Engine.Dialog.Options = new List<DialogOption>
        {
            Option("^00ff00Ценный камень", DialogKind.QuestOffer),
        };
        scenario.Engine.Dialog.Open = false;

        scenario.Pump(30);

        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.DoneToday, scenario.Bot.State);
        Assert.True(scenario.Engine.TalkCalls > 0);
        Assert.True(scenario.Engine.SelectCalls >= 2);
        Assert.Equal("", scenario.Bot.Memory.CompletedDayKey);
    }

    [Fact]
    public void RewardWithoutNewQuest()
    {
        var scenario = new Scenario();
        Assert.True(scenario.DriveToRewardClaim());

        scenario.Engine.Dialog.Options = new List<DialogOption>
        {
            Option("До встречи", DialogKind.Farewell),
        };
        scenario.Engine.Dialog.Open = false;

        scenario.Pump(30);

        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.Contains("нового квеста нет", scenario.Bot.Status);
    }

    // ── 15. Сдвиг дня на часовой пояс сервера ────────────────────────────────

    [Fact]
    public void ServerDayOffset()
    {
        var scenario = new Scenario();
        scenario.Clock.SetDay("20261113");
        scenario.Options.ServerDayOffsetHours = 1;
        Assert.Equal("20261113", scenario.Clock.DayText());
        Assert.Equal("20261114", scenario.Clock.DayText(1));

        scenario.Start();
        Assert.Equal("20261114", scenario.Bot.Memory.DayKey);

        JadeMemoryState seed = scenario.Bot.Memory;
        seed.CompletedDayKey = "20261113";
        seed.Reconciled = true;
        seed.Stage = Stage.Reconciling;
        scenario.Bot.SeedMemoryForTest(seed);
        scenario.Pump(5, 250);

        Assert.NotEqual(Stage.DoneToday, scenario.Bot.State);
    }

    // ── 16. Переходное окно списка задач не считается пустым ─────────────────

    [Fact]
    public void ProbeTaskListLoading()
    {
        var scenario = new Scenario();
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("Задание", DialogKind.TaskMenu) },
        };
        scenario.Engine.AfterTaskMenu = new List<DialogOption>
        {
            Option("Ценный камень - Сила пяти элементов", DialogKind.TaskRowJade),
        };
        scenario.Engine.TaskListLoading = true;
        scenario.Engine.TaskListLoadingOptions = new List<DialogOption>
        {
            Option("До встречи", DialogKind.Farewell),
        };

        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });
        scenario.Bot.StartProbeDeliveryForTest();

        scenario.Pump(60, 250);

        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
        Assert.True(scenario.Engine.BuyCalls > 0);
    }

    // ── 17. Сдача без яшм не подтверждается ──────────────────────────────────

    [Fact]
    public void DeliverWithoutJadesDoesNotConfirm()
    {
        var scenario = new Scenario();
        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.StartDeliverForTest();
        scenario.Clock.Advance(500);
        scenario.Bot.Update();

        Assert.Equal("", scenario.Bot.Memory.DeliveredDayKey);
        Assert.Equal(0, scenario.Engine.BuyCalls);
        Assert.NotEqual(Stage.DoneToday, scenario.Bot.State);
    }

    // ── 18. Частичная сумка покупает, а не идёт сдавать ──────────────────────

    [Fact]
    public void OneJadeBuysNotDelivers()
    {
        var scenario = new Scenario();
        FillShopWithAllJades(scenario, false);
        scenario.Engine.Bag.Items.Add(
            new BagItemView(JadeIds.Tid(3, JadeColor.White), 1));
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("До встречи", DialogKind.Farewell) },
        };

        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            AcceptedProvisional = false,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(40, 250);

        Assert.True(scenario.Engine.BuyCalls > 0);
        Assert.Equal(1, scenario.Engine.TalkCalls);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 19. Трекер подтверждает квест при пустом диалоге стартового NPC ──────

    [Fact]
    public void TrackerConfirmsAfterEmptyStart()
    {
        var scenario = new Scenario();
        FillShopWithAllJades(scenario, false);
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("До встречи", DialogKind.Farewell) },
        };

        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            AcceptedProvisional = true,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(40, 250);

        Assert.True(scenario.Bot.Memory.AcceptedProvisional);
        Assert.True(scenario.Engine.BuyCalls > 0);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 20. Сдача без строки задания сохраняет яшму ──────────────────────────

    [Fact]
    public void DeliverWithoutRowKeepsJades()
    {
        var scenario = new Scenario();
        scenario.Engine.Quest.Verified = false;
        AddAllJades(scenario);
        scenario.Engine.Dialog.Options = new List<DialogOption>
        {
            Option("Задание", DialogKind.TaskMenu),
        };
        scenario.Engine.Dialog.Open = true;
        scenario.Engine.AfterTaskMenu = new List<DialogOption>
        {
            Option("До встречи", DialogKind.Farewell),
        };

        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.StartDeliverForTest();
        scenario.Clock.Advance(500);
        scenario.Pump(30, 250);

        Assert.NotEqual(Stage.DoneToday, scenario.Bot.State);
        Assert.Equal("", scenario.Bot.Memory.DeliveredDayKey);
        Assert.False(scenario.Bot.Memory.AcceptedProvisional);
        Assert.Equal(JadeIds.ColorCount, scenario.Engine.Bag.Items.Count);
    }

    // ── 21. Устаревший accepted=1 не покупает яшму ───────────────────────────

    [Fact]
    public void JournalAcceptedWithoutTrackerProceedsToBuy()
    {
        var scenario = new Scenario();
        scenario.Engine.Quest.Phase = QuestPhase.Accepted;
        scenario.Engine.Quest.Verified = false;
        scenario.Engine.Quest.JournalAccepted = true;

        scenario.Start();
        scenario.Pump(40, 250);

        Assert.True(scenario.Bot.Memory.AcceptedProvisional);
        Assert.True(scenario.Engine.BuyCalls > 0);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    [Fact]
    public void StaleAcceptedDoesNotBuy()
    {
        var scenario = new Scenario();
        FillShopWithAllJades(scenario, false);
        scenario.Engine.Quest.Verified = false;
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("До встречи", DialogKind.Farewell) },
        };
        scenario.Engine.Dialog.Options = new List<DialogOption>
        {
            Option("До встречи", DialogKind.Farewell),
        };
        scenario.Engine.Dialog.Open = true;
        scenario.Engine.AfterTaskMenu = new List<DialogOption>
        {
            Option("До встречи", DialogKind.Farewell),
        };

        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            AcceptedProvisional = true,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(80, 250);

        Assert.Equal(0, scenario.Engine.BuyCalls);
        Assert.False(scenario.Bot.Memory.AcceptedProvisional);
        Assert.Equal("", scenario.Bot.Memory.DeliveredDayKey);
        Assert.NotEqual(Stage.DoneToday, scenario.Bot.State);
    }

    // ── 22. Подтверждение «Хорошо. Пойду к ней.» завершает сдачу ─────────────

    [Fact]
    public void DeliveryConfirmWithPeriodCompletes()
    {
        var scenario = new Scenario();
        AddAllJades(scenario);
        scenario.Engine.Dialog.Options = new List<DialogOption>
        {
            Option("Задание", DialogKind.TaskMenu),
        };
        scenario.Engine.Dialog.Open = true;
        scenario.Engine.AfterTaskMenu = new List<DialogOption>
        {
            Option("Ценный камень - Сила пяти элементов", DialogKind.TaskRowJade),
            Option("До встречи", DialogKind.Farewell),
        };
        scenario.Engine.AfterTaskRow = new List<DialogOption>
        {
            Option("Хорошо. Пойду к ней.", DialogKind.Confirm),
        };
        scenario.Engine.DeliverOnConfirm = true;

        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.StartDeliverForTest();
        scenario.Clock.Advance(500);
        scenario.Pump(30, 250);

        Assert.Equal(scenario.Clock.DayText(), scenario.Bot.Memory.DeliveredDayKey);
        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.Empty(scenario.Engine.Bag.Items);
        Assert.Contains("сдана", scenario.Bot.Status);
    }

    // ── 23. Признак сдачи переживает Resync и окно без подтверждения ─────────

    [Fact]
    public void DeliveryPendingSurvivesResync()
    {
        var scenario = new Scenario();
        AddAllJades(scenario);
        scenario.Engine.Dialog.Options = new List<DialogOption>
        {
            Option("Задание", DialogKind.TaskMenu),
        };
        scenario.Engine.Dialog.Open = true;
        scenario.Engine.AfterTaskMenu = new List<DialogOption>
        {
            Option("Ценный камень - Сила пяти элементов", DialogKind.TaskRowJade),
            Option("До встречи", DialogKind.Farewell),
        };
        scenario.Engine.AfterTaskRow = new List<DialogOption>
        {
            Option("До встречи", DialogKind.Farewell),
        };

        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.StartDeliverForTest();
        scenario.Clock.Advance(500);

        for (int index = 0; index < 20 && scenario.Engine.SelectCalls < 2; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        Assert.True(scenario.Engine.SelectCalls >= 2);
        Assert.True(scenario.Bot.Memory.DeliveryPending);

        // Сервер применил сдачу уже после закрытия окна: яшма исчезла.
        scenario.Engine.Bag.Items.Clear();
        scenario.Pump(3, 250);

        Assert.Equal(scenario.Clock.DayText(), scenario.Bot.Memory.DeliveredDayKey);
        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.False(scenario.Bot.Running);
    }

    // ── 24. Пока идём к коту, лавка не читается ──────────────────────────────

    [Fact]
    public void ShopReadsNotCalledWhileMoving()
    {
        var scenario = new Scenario();
        scenario.Engine.TeleportOnMove = false;
        scenario.Engine.Shops[0].Position = new Vec3(200, 0, 200);
        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(8, 250);

        Assert.True(scenario.Engine.MoveCalls > 0);
        Assert.Equal(0, scenario.Engine.ShopReadCalls);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 25. Из двух котов выбирается ближайший ───────────────────────────────

    [Fact]
    public void NearestCatSelected()
    {
        var scenario = new Scenario();
        var near = new PlayerShopView
        {
            Wid = 901,
            RoleId = 901,
            Name = "Ближний",
            Position = new Vec3(82, 0, 0),
        };
        var far = new PlayerShopView
        {
            Wid = 902,
            RoleId = 902,
            Name = "Дальний",
            Position = new Vec3(212, 0, 0),
        };
        scenario.Engine.Shops = new List<PlayerShopView> { near, far };
        scenario.Engine.Shop.Items.Clear();
        scenario.Engine.Shop.Items.Add(new ShopItemView
        {
            Tid = 5294,
            Price = 10,
            Count = 1,
            Slot = 1,
            SlotKnown = true,
        });
        scenario.Start();

        var plan = new JadeShoppingPlan { Valid = true, JadeLevel = 3 };
        for (int color = 0; color < JadeIds.ColorCount; color++)
        {
            plan.Items[color].Tid = JadeIds.Tid(3, (JadeColor)color);
            plan.Items[color].AvgPrice = 1000;
        }
        plan.Items[0].Offers.Add(new JadeOffer
        {
            CatWid = near.Wid,
            Owner = near.Name,
            Tid = 5294,
            Price = 10,
        });
        plan.Items[0].Offers.Add(new JadeOffer
        {
            CatWid = far.Wid,
            Owner = far.Name,
            Tid = 5294,
            Price = 10,
        });
        scenario.Bot.SetShoppingPlan(plan);

        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });
        for (int index = 0; index < 30 && scenario.Engine.OpenShopCalls == 0 &&
                            scenario.Bot.Running; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }

        Assert.True(scenario.Engine.OpenShopCalls > 0);
        Assert.Equal(near.Wid, scenario.Engine.OpenCatRoleId);
    }

    // ── 26. Вчерашнее «выполнено» не блокирует сегодняшнюю проверку ──────────

    [Fact]
    public void StaleCompletedRechecksState()
    {
        var scenario = new Scenario();
        FillShopWithAllJades(scenario, false);
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("До встречи", DialogKind.Farewell) },
        };
        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            CompletedDayKey = "20261108",
            Reconciled = false,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(20, 250);

        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.DoneToday, scenario.Bot.State);
        Assert.Equal("", scenario.Bot.Memory.CompletedDayKey);
        Assert.Equal(1, scenario.Engine.TalkCalls);
        Assert.True(scenario.Engine.BuyCalls > 0);
    }

    // ── 27. «Выполнено сегодня» не покупает яшму повторно ────────────────────

    [Fact]
    public void CompletedTodayDoesNotRebuy()
    {
        var scenario = new Scenario();
        FillShopWithAllJades(scenario, false);
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            CompletedDayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(20, 250);

        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.False(scenario.Bot.Running);
        Assert.Equal(0, scenario.Engine.BuyCalls);
        Assert.Equal(0, scenario.Engine.TalkCalls);
    }

    // ── 28. «Сдано сегодня» не покупает яшму повторно ────────────────────────

    [Fact]
    public void DeliveredTodayDoesNotRebuy()
    {
        var scenario = new Scenario();
        FillShopWithAllJades(scenario, false);
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            DeliveredDayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(20, 250);

        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.False(scenario.Bot.Running);
        Assert.Equal(0, scenario.Engine.BuyCalls);
    }

    // ── 29. Одинаковый wid у разных котов не склеивает лавки ─────────────────

    [Fact]
    public void CatWidCollision()
    {
        var scenario = new Scenario();
        scenario.Engine.Shops.Clear();
        var first = new PlayerShopView
        {
            RoleId = 1001,
            Wid = 8422530,
            Address = 0x11110000,
            Name = "Первый",
            Position = new Vec3(0, 0, 0),
            InShopMode = true,
        };
        var second = new PlayerShopView
        {
            RoleId = 1002,
            Wid = 8422530,
            Address = 0x22220000,
            Name = "Второй",
            Position = new Vec3(0, 0, 0),
            InShopMode = true,
        };
        scenario.Engine.Shops.Add(first);
        scenario.Engine.Shops.Add(second);

        scenario.Start();
        scenario.Pump(3);

        var plan = new JadeShoppingPlan { Valid = true, JadeLevel = 3 };
        plan.Items[0].Tid = 5294;
        plan.Items[0].AvgPrice = 100;
        plan.Items[0].Offers.Add(new JadeOffer
        {
            CatWid = 8422530,
            Owner = "Второй",
            Tid = 5294,
            Price = 100,
            Count = 1,
        });
        scenario.Bot.SetShoppingPlan(plan);

        var seed = new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        };
        seed.RejectedCats.Add(new RejectedEntity
        {
            Id = 1001,
            ExpiresAtMs = scenario.Clock.NowMs + 60000,
            SessionEpoch = (uint)scenario.Bot.SessionEpoch,
        });
        scenario.Bot.SeedMemoryForTest(seed);

        for (int index = 0; index < 40 && scenario.Engine.OpenCatRoleId == 0 &&
                            scenario.Bot.Running; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }

        Assert.Equal(1002u, scenario.Engine.OpenCatRoleId);
        Assert.False(scenario.Bot.Memory.CatRejected(1002, scenario.Clock.NowMs));
    }

    // ── 30. Второй цвет покупается в уже открытой лавке ──────────────────────

    [Fact]
    public void BuySecondColorFromOpenShop()
    {
        var scenario = new Scenario();
        scenario.Engine.GrantPurchase = true;
        scenario.Engine.Shop.Items.Clear();
        scenario.Engine.Shop.Items.Add(new ShopItemView
        {
            Tid = 5294,
            Price = 10,
            Count = 1,
            Slot = 1,
            SlotKnown = true,
        });
        scenario.Engine.Shop.Items.Add(new ShopItemView
        {
            Tid = 5301,
            Price = 20,
            Count = 1,
            Slot = 2,
            SlotKnown = true,
        });

        scenario.Start();
        scenario.Pump(3);

        var plan = new JadeShoppingPlan { Valid = true, JadeLevel = 3 };
        plan.Items[0].Tid = 5294;
        plan.Items[0].AvgPrice = 100;
        plan.Items[1].Tid = 5301;
        plan.Items[1].AvgPrice = 100;
        scenario.Bot.SetShoppingPlan(plan);

        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        for (int index = 0; index < 80 && scenario.Engine.BuyCalls < 2 &&
                            scenario.Bot.Running; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }

        Assert.Equal(2, scenario.Engine.BuyCalls);
        Assert.Equal(1, scenario.Engine.OpenShopCalls);
    }

    // ── 31. Все 5 цветов покупаются в одной лавке ────────────────────────────

    [Fact]
    public void BuyAllColorsFromOpenShop()
    {
        var scenario = new Scenario();
        FillShopWithAllJades(scenario, true);
        scenario.Start();
        scenario.Pump(3);

        var plan = new JadeShoppingPlan { Valid = true, JadeLevel = 3 };
        for (int color = 0; color < JadeIds.ColorCount; color++)
        {
            plan.Items[color].Tid = JadeIds.Tid(3, (JadeColor)color);
            plan.Items[color].AvgPrice = 100;
        }
        scenario.Bot.SetShoppingPlan(plan);

        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        for (int index = 0; index < 160 && scenario.Engine.BuyCalls < 5 &&
                            scenario.Bot.Running; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }

        Assert.Equal(5, scenario.Engine.BuyCalls);
        Assert.Equal(1, scenario.Engine.OpenShopCalls);
        Assert.Equal(0, scenario.Bot.Memory.WrongMarketCats);
    }

    // ── 32. Абсолютный потолок цены 3 уровня ─────────────────────────────────

    private static void DriveOneBuy(Scenario scenario, uint tid, uint avgPrice)
    {
        scenario.Start();
        var plan = new JadeShoppingPlan
        {
            Valid = true,
            CharacterLevel = scenario.Engine.Player.Level,
            JadeLevel = (int)JadeIds.LevelForCharacterLevel(scenario.Engine.Player.Level),
        };
        plan.Items[0].Tid = tid;
        plan.Items[0].AvgPrice = avgPrice;
        scenario.Bot.SetShoppingPlan(plan);
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });
        for (int index = 0; index < 60 && scenario.Engine.BuyCalls == 0 &&
                            scenario.Bot.Running; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
    }

    [Fact]
    public void AbsoluteCapLevel3()
    {
        var scenario = new Scenario();
        scenario.Engine.Shop.Items[0].Tid = 5294;
        scenario.Engine.Shop.Items[0].Price = 12000;
        DriveOneBuy(scenario, 5294, 20000);

        Assert.Equal(0, scenario.Engine.BuyCalls);
    }

    [Fact]
    public void AbsoluteCapLevel4()
    {
        var scenario = new Scenario();
        scenario.Engine.Player.Level = 82;
        scenario.Engine.Shops[0].Wid = 901;
        scenario.Engine.Shop.Items[0].Tid = 5295;
        scenario.Engine.Shop.Items[0].Price = 31000;
        DriveOneBuy(scenario, 5295, 50000);

        Assert.Equal(0, scenario.Engine.BuyCalls);
    }

    // ── 33. Первый слот дороже: покупается дешёвый слот ──────────────────────

    [Fact]
    public void FirstSlotExpensive()
    {
        var scenario = new Scenario();
        scenario.Engine.GrantPurchase = true;
        scenario.Engine.Shop.Items.Clear();
        scenario.Engine.Shop.Items.Add(new ShopItemView
        {
            Tid = 5301,
            Price = 1000,
            Count = 1,
            Slot = 0,
            SlotKnown = true,
        });
        scenario.Engine.Shop.Items.Add(new ShopItemView
        {
            Tid = 5301,
            Price = 100,
            Count = 1,
            Slot = 2,
            SlotKnown = true,
        });
        DriveOneBuy(scenario, 5301, 100);

        Assert.Equal(1, scenario.Engine.BuyCalls);
        Assert.Equal(2u, scenario.Engine.LastBuySlot);
        Assert.Equal(100u, scenario.Engine.LastBuyPrice);
    }

    // ── 34. Живая цена выше рыночного потолка ────────────────────────────────

    [Fact]
    public void LivePriceAboveCap()
    {
        var scenario = new Scenario();
        scenario.Engine.Shop.Items[0].Tid = 5294;
        scenario.Engine.Shop.Items[0].Price = 120;
        DriveOneBuy(scenario, 5294, 100);

        Assert.Equal(0, scenario.Engine.BuyCalls);
    }

    // ── 35. Цветовые коды не ломают точную классификацию ─────────────────────

    [Fact]
    public void DialogColorCodes()
    {
        Assert.Equal(DialogKind.QuestOrReward,
            JadeDialog.ClassifyDialogText("^ffffffЦенный камень - ^ffffffЛучшая награда"));
        Assert.Equal(DialogKind.QuestOffer,
            JadeDialog.ClassifyDialogText("^00ff00Ценный камень"));
        Assert.Equal(DialogKind.TaskMenu,
            JadeDialog.ClassifyDialogText("^ff0000Задание"));
        Assert.Equal(DialogKind.Confirm, JadeDialog.ClassifyDialogText("^ffffffХорошо"));
        Assert.Equal(DialogKind.Confirm,
            JadeDialog.ClassifyDialogText("Хорошо. Пойду к ней."));
        Assert.Equal(DialogKind.Confirm,
            JadeDialog.ClassifyDialogText("Хорошо, пойду к нему"));
        Assert.Equal(DialogKind.Farewell, JadeDialog.ClassifyDialogText("До встречи."));
        Assert.DoesNotContain("ffffff",
            JadeDialog.NormalizeDialogText("^ffffffЦенный камень - ^ffffffЛучшая награда"));
    }

    // ── 36. Settle: мягкий повтор TalkNpc без Resync ─────────────────────────

    [Fact]
    public void TalkSettleRetry()
    {
        var scenario = new Scenario();
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("Задание", DialogKind.TaskMenu) },
        };
        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });

        scenario.Engine.TalkRefusals = 1;
        for (int index = 0; index < 20 && scenario.Engine.TalkCalls == 0; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        Assert.Equal(1, scenario.Engine.TalkCalls);
        Assert.True(scenario.Bot.Running);
        Assert.Equal(0, scenario.Bot.ResyncStreak);
        Assert.Contains("жду", scenario.Bot.Status);

        scenario.Clock.Advance(scenario.Options.TalkRetrySettleMs + 100);
        for (int index = 0; index < 20 && scenario.Engine.TalkCalls < 2; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        Assert.True(scenario.Engine.TalkCalls >= 2);
        Assert.True(scenario.Engine.Dialog.Open);

        scenario.Pump(3, 250);
        Assert.True(scenario.Bot.Memory.Reconciled);
        Assert.True(scenario.Bot.Running);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 37. Talk не открыл диалог за дедлайн — мягкий повтор ─────────────────

    [Fact]
    public void TalkTimeoutSoftRetry()
    {
        var scenario = new Scenario();
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("Задание", DialogKind.TaskMenu) },
        };
        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });

        scenario.Engine.TalkMisses = 1;
        for (int index = 0; index < 20 && scenario.Engine.TalkCalls == 0; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        Assert.Equal(1, scenario.Engine.TalkCalls);
        Assert.False(scenario.Engine.Dialog.Open);

        scenario.Clock.Advance(scenario.Options.TalkTimeoutMs + 100);
        scenario.Bot.Update();
        Assert.Equal(0, scenario.Bot.ResyncStreak);
        Assert.Contains("повторяю", scenario.Bot.Status);

        for (int index = 0; index < 20 && scenario.Engine.TalkCalls < 2; index++)
        {
            scenario.Clock.Advance(250);
            scenario.Bot.Update();
        }
        Assert.True(scenario.Engine.TalkCalls >= 2);
        Assert.True(scenario.Engine.Dialog.Open);
        Assert.Equal(0, scenario.Bot.ResyncStreak);
    }

    // ── 38. Маска этапов: разрешён только Probe ──────────────────────────────

    [Fact]
    public void TxMaskProbeOnly()
    {
        var scenario = new Scenario();
        scenario.Options.TxMask = 0x1u;
        scenario.Engine.Quest.Phase = QuestPhase.None;
        scenario.Engine.Quest.Verified = true;
        scenario.Engine.TalkDialogs = new List<List<DialogOption>>
        {
            new() { Option("Ценный камень", DialogKind.QuestOffer) },
        };

        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = false,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(20, 250);

        Assert.False(scenario.Bot.Running);
        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.Contains("маской", scenario.Bot.Status);
    }

    // ── 39. Маска этапов: покупка выключена ──────────────────────────────────

    [Fact]
    public void TxMaskBuyOff()
    {
        var scenario = new Scenario();
        scenario.Options.TxMask = 0xFFFFFFFFu & ~(1u << 2);
        scenario.Engine.Quest.Phase = QuestPhase.Accepted;
        scenario.Engine.Quest.Verified = true;

        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(10, 250);

        Assert.False(scenario.Bot.Running);
        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.Contains("маской", scenario.Bot.Status);
    }

    // ── 40. MissingMask показывает недостающие цвета ─────────────────────────

    [Fact]
    public void MissingMaskReportsMissingColors()
    {
        var scenario = new Scenario();
        scenario.Engine.Bag.Items.Add(
            new BagItemView(JadeIds.Tid(3, JadeColor.White), 1));
        scenario.Engine.Bag.Items.Add(
            new BagItemView(JadeIds.Tid(3, JadeColor.Red), 1));
        scenario.Engine.Bag.Items.Add(
            new BagItemView(JadeIds.Tid(3, JadeColor.Yellow), 1));
        scenario.Start();
        scenario.Pump(3);

        uint mask = scenario.Bot.MissingMask;

        Assert.Equal(0u, mask & (1u << (int)JadeColor.White));
        Assert.NotEqual(0u, mask & (1u << (int)JadeColor.Green));
        Assert.Equal(0u, mask & (1u << (int)JadeColor.Red));
        Assert.NotEqual(0u, mask & (1u << (int)JadeColor.Black));
        Assert.Equal(0u, mask & (1u << (int)JadeColor.Yellow));
    }

    // ── 41. Сбой чтений оставляет факты неизвестными, а не пустыми ───────────

    [Fact]
    public void ReadFailuresKeepFactsUnknown()
    {
        var scenario = new Scenario();
        scenario.Start();
        scenario.Pump(3);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            Reconciled = true,
            Stage = Stage.Reconciling,
        });

        scenario.Engine.FailPlayer = true;
        scenario.Engine.FailBag = true;
        scenario.Engine.FailQuest = true;
        scenario.Engine.FailShops = true;
        scenario.Clock.Advance(2000);
        scenario.Bot.Update();

        Assert.False(scenario.Bot.Snapshot.Player.IsKnown);
        Assert.False(scenario.Bot.Snapshot.Bag.IsKnown);
        Assert.False(scenario.Bot.Snapshot.Quest.IsKnown);
        Assert.False(scenario.Bot.Snapshot.Market.IsKnown);
    }

    // ── 42. Файловое состояние подключается через IJadeStateStore ────────────

    [Fact]
    public void PersistentStateReloadsOnNewSession()
    {
        var scenario = new Scenario();
        scenario.Options.PersistState = true;
        scenario.Start();
        scenario.Pump(3);

        string today = scenario.Clock.DayText();
        scenario.Bot.Memory.DeliveredDayKey = today;
        scenario.Bot.Stop();

        scenario.Clock.Advance(1000);
        scenario.Bot.Start();
        scenario.Pump(3);

        Assert.Equal(today, scenario.Bot.Memory.DeliveredDayKey);
    }

    // ── 43. Перезапуск во время сдачи: отсчёт подтверждения начинается заново ─

    [Fact]
    public void RestartDuringDeliveryStartsConfirmTimerAndFinishesByBag()
    {
        var scenario = new Scenario();
        scenario.Options.PersistState = true;
        scenario.Store.Save(scenario.Engine.Session.RoleId, new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            DeliveryPending = true,
            DeliveryBagBefore = 5,
            DeliveryStartedAtMs = 0,
        });
        // Сервер применил сдачу до перезапуска: яшмы в сумке уже нет.
        scenario.Engine.Bag.Items.Clear();

        scenario.Start();
        scenario.Pump(1); // сессия → BeginNewSession → LoadState

        Assert.True(scenario.Bot.Memory.DeliveryPending);
        Assert.NotEqual(0UL, scenario.Bot.Memory.DeliveryStartedAtMs);

        scenario.Pump(3, 250);

        Assert.Equal(scenario.Clock.DayText(), scenario.Bot.Memory.DeliveredDayKey);
        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.False(scenario.Bot.Running);
    }

    // ── 44. Перезапуск после сдачи не забирает награду в тот же день ─────────

    [Fact]
    public void RestartAfterDeliveryDoesNotClaimRewardSameDay()
    {
        var scenario = new Scenario();
        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            DeliveredDayKey = scenario.Clock.DayText(),
            DeliveredAtUnix = 1,
            RewardExpected = true,
            RewardClaimedToday = false,
            Reconciled = false,
            Stage = Stage.Reconciling,
        });
        scenario.Engine.Dialog.Options = new List<DialogOption>
        {
            Option("^ffffffЦенный камень - ^ffffffЛучшая награда",
                DialogKind.QuestOrReward),
        };
        scenario.Engine.Dialog.Open = true;

        scenario.Pump(5);

        Assert.Equal(Stage.DoneToday, scenario.Bot.State);
        Assert.False(scenario.Bot.Running);
        Assert.False(scenario.Bot.Memory.RewardClaimedToday);
        Assert.True(scenario.Bot.Memory.RewardExpected);
        Assert.Equal(0, scenario.Engine.SelectCalls);
    }

    // ── 45. Пауза окна не съедает клик подтверждения взятия ─────────────────

    [Fact]
    public void TakeConfirmRetriesAfterDialogSettle()
    {
        var scenario = new Scenario();
        scenario.Engine.Quest.Phase = QuestPhase.None;
        scenario.Engine.Quest.Verified = false;
        scenario.Engine.Quest.JournalAccepted = false;
        scenario.Engine.TalkDialogs.Add(new List<DialogOption>
        {
            Option("Ценный камень", DialogKind.QuestOffer),
            Option("До встречи", DialogKind.Farewell),
        });
        scenario.Engine.AfterQuestOffer = new List<DialogOption>
        {
            Option("Хорошо", DialogKind.Confirm),
            Option("Не сейчас", DialogKind.Decline),
        };
        scenario.Engine.AcceptOnConfirm = true;
        // Пауза после клика по предложению: подтверждение нельзя терять.
        scenario.Engine.SettleAfterQuestOffer = true;

        scenario.Start();
        scenario.Pump(60, 250);

        Assert.True(scenario.Engine.ConfirmAccepted);
        Assert.True(scenario.Engine.SelectCalls >= 2);
        Assert.NotEqual(Stage.Blocked, scenario.Bot.State);
    }

    // ── 46. Копия NPC без награды: закрыть окно и искать другую ─────────────

    [Fact]
    public void ClaimSkipsNpcCopyWithoutReward()
    {
        var scenario = new Scenario();
        scenario.Engine.Npcs.Clear();
        scenario.Engine.Npcs.Add(new NpcCandidate
        {
            Wid = 500,
            Position = new Vec3(0, 0, 0),
            Distance = 0,
        });
        scenario.Engine.Npcs.Add(new NpcCandidate
        {
            Wid = 501,
            Position = new Vec3(1, 0, 0),
            Distance = 1,
        });
        scenario.Engine.TalkDialogs.Add(new List<DialogOption>
        {
            Option("До встречи", DialogKind.Farewell),
        });
        scenario.Engine.TalkDialogs.Add(new List<DialogOption>
        {
            Option("Лучшая награда", DialogKind.Reward),
        });
        scenario.Engine.CloseOnReward = true;

        scenario.Start();
        scenario.Pump(1);
        scenario.Bot.SeedMemoryForTest(new JadeMemoryState
        {
            DayKey = scenario.Clock.DayText(),
            RewardExpected = true,
            RewardClaimedToday = false,
            Reconciled = true,
            Stage = Stage.Reconciling,
        });
        scenario.Pump(80, 250);

        Assert.True(scenario.Bot.Memory.RewardClaimedToday);
        Assert.True(scenario.Engine.TalkCalls >= 2);
    }
}
