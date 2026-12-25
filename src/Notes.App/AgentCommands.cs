using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Newtonsoft.Json.Linq;

namespace Notes.App;

/// <summary>
/// Команды агента (эксперимент: персонажа ведёт агент извне, бот — его руки в бою). Смотреть (world, find) можно в любом окне;
/// действовать — только в окне агента (settings.json → connection.agent) и только пока бот на вкладке стоит. Ждут игру секундами
/// — выполняются в потоке канала, в поток окна ходят только за вкладкой и её состоянием.
/// </summary>
internal sealed class AgentCommands(ControlCommands owner, bool enabled)
{
    // Идти — по умолчанию и не дольше: агент повторит, если не дошёл
    private static readonly TimeSpan GoDefault = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GoMax = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan WaitMax = TimeSpan.FromSeconds(60);
    // Подойти к NPC или мобу: остановиться, не доходя столько метров
    private const float ApproachStop = 2.5f;
    // Обход агра при «идти» с avoidMobs: запас к радиусу агра, м
    private const float AggroMargin = 5f;

    private static readonly HashSet<string> ReadOnly = ["world", "find", "shop", "quest", "quest_plan", "gear"];

    private static readonly HashSet<string> Acting =
    [
        "go", "approach", "target", "skill", "attack", "talk", "quest_take", "quest_return", "learn", "close_dialog", "dialog_choose",
        "revive", "pickup", "gather", "equip", "stats", "hunt", "hunt_stop", "wait", "stop_move", "teleport", "buy", "sell",
        "shop_upgrade",
    ];

    // Открытые окна NPC и «Умения» — разговор: сервер отвечает «Служба недоступна» на скиллы, задания и услуги. Бой — закрыть оба;
    // разговор с NPC — окно «Умения» (своё окно NPC команда откроет сама)
    private static readonly HashSet<string> Fighting = ["skill", "attack", "hunt", "equip"];
    private static readonly HashSet<string> Talking = ["talk", "quest_take", "quest_return", "buy", "sell", "shop_upgrade", "teleport", "dialog_choose"];

    private sealed class Place(CharacterTab tab, int number, ClientConnection connection)
    {
        public CharacterTab Tab { get; } = tab;
        public int Number { get; } = number;
        public ClientConnection Connection { get; } = connection;
    }

    public bool Handles(string command) => ReadOnly.Contains(command) || Acting.Contains(command);

    public JToken Handle(string command, JObject request)
    {
        if (Acting.Contains(command) && !enabled)
            throw new ControlException("Это не окно агента: игровые команды выключены (settings.json → connection.agent)");

        var place = ControlCommands.OnUi(() =>
        {
            var (tab, number) = owner.TabOf(request);
            var connection = tab.Connection ?? throw new ControlException($"{tab.TabTitle}: клиент не подключён");
            return new Place(tab, number, connection);
        });
        // Окну агента задания нужны всегда: читать их в каждый снимок
        if (enabled)
            place.Connection.Requests.Quests = true;
        if (Fighting.Contains(command) || Talking.Contains(command))
            CloseWindows(place, npc: Fighting.Contains(command));

        return command switch
        {
            "world" => World(place, WorldQuery.From(request), enabled),
            "find" => Find(place, Int(request, "tid")),
            "quest" => Quest(place, Int(request, "id"), enabled),
            "quest_plan" => QuestPlan(place, enabled),
            "shop" => Shop(place, request),
            "gear" => AgentView.Upgrades(WithQuests(place), place.Connection.GearCatalog()),
            "buy" => Buy(place, request),
            "sell" => Sell(place, request),
            "shop_upgrade" => ShopUpgrade(place, request),
            "stop_move" => new JObject { ["ok"] = true, ["text"] = place.Connection.StopMove() ? "остановлено" : "никуда не шёл" },
            "teleport" => Teleport(place, request),
            "go" => Go(place, new Position(Float(request, "x"), Float(request, "h"), Float(request, "y")), request),
            "approach" => Approach(place, request),
            "target" => Act(place, new SelectTargetAction(Npc(place, request))),
            "skill" => Skill(place, request),
            "attack" => Act(place, new NormalAttackAction()),
            "talk" => Talk(place, Npc(place, request)),
            "quest_take" => QuestTake(place, request),
            "quest_return" => QuestReturn(place, request),
            "learn" => Learn(place, Int(request, "id")),
            "close_dialog" => Act(place, new NpcDialogCloseAction()),
            "dialog_choose" => Choose(place, Int(request, "option")),
            "revive" => Act(place, new ReviveInTownAction()),
            "pickup" => Act(place, new PickupAction(Ground(place, request))),
            "gather" => Act(place, new GatherAction(Ground(place, request))),
            "equip" => Equip(place, request),
            "stats" => Act(place, new AddStatsAction(Opt(request, "vitality"), Opt(request, "energy"), Opt(request, "strength"), Opt(request, "agility"), hold: place.Connection.StatHold)),
            "hunt" => Hunt(place, request),
            "hunt_stop" => HuntStop(place),
            "wait" => Wait(place, request),
            _ => throw new ControlException($"Нет такой команды: {command}"),
        };
    }

    private static WorldState Now(Place place)
        => place.Connection.LastWorld ?? throw new ControlException($"{place.Tab.TabTitle}: мир ещё не прочитан");

    private static JToken World(Place place, WorldQuery query, bool agent)
    {
        var world = WithQuests(place);
        var lookup = place.Connection.Lookup();
        var view = AgentView.World(world, query, lookup);
        // «Доступные» в окне агента — как строит окно игры (проверка игры), без «не брать»; в чужом окне игру не зовём
        if (agent && query.Has("available") && world.QuestCandidates is not null)
        {
            var settings = ControlCommands.OnUi(() => place.Tab.Settings.Quests);
            if (QuestOffers.Takeable(world, place.Connection.QuestChecks, settings, out var problem) is { } takeable)
                view["available"] = AgentView.Available(takeable, world, lookup);
            if (problem is not null)
                view["availableProblem"] = $"проверка игры не вышла ({problem}) — список игры, бывает устаревшим";
        }
        if (query.Has("bot"))
            view["bot"] = ControlCommands.OnUi(() => ControlCommands.TabStatus(place.Tab, place.Number));
        return view;
    }

    // Задания попросили только что — дождаться снимка с ними (снимки раз в 250 мс)
    private static WorldState WithQuests(Place place)
    {
        var world = Now(place);
        var clock = Stopwatch.StartNew();
        while (world.Quests is null && place.Connection.Requests.Quests && clock.Elapsed < TimeSpan.FromSeconds(1.5))
        {
            Thread.Sleep(100);
            world = Now(place);
        }
        return world;
    }

    // Карточка задания: всё из его записи, места; в окне агента — ещё и можно ли взять сейчас (проверка игры) и почему нет
    private static JToken Quest(Place place, int id, bool agent)
    {
        var card = place.Connection.QuestCard(id)
            ?? throw new ControlException($"Задания {id} нет (или записи заданий на этом сервере не читаются)");
        var world = WithQuests(place);
        bool? canTake = null;
        string? why = null;
        // Уже в журнале — «можно ли взять» не спрашивать (игра ответила бы «уже взято» или «подзадание»)
        var taken = world.Quests?.Any(q => q.Id == id) == true;
        // Подзадание «одно из» берётся у NPC, но можно ли — игра решает по родителю
        var owner = QuestChoices.Owner(id, place.Connection.QuestCard);
        if (agent && !taken && place.Connection.QuestChecks([owner]) is { Ok: true, Values: { Count: 1 } codes })
            (canTake, why) = (codes[0] == QuestRefusals.Allowed, codes[0] == 3 && owner != id ? "взят другой вариант этого задания"
                : QuestRefusals.Text(codes[0], owner == id ? card : place.Connection.QuestCard(owner)));
        var view = AgentView.Card(card, place.Connection.QuestPlaces(card, world.Host.Position), world, place.Connection.Lookup(), why, canTake);
        if (taken)
            view.AddFirst(new JProperty("taken", true));
        return view;
    }

    // План заданий: принятые и те, что можно взять (в окне агента — по проверке игры, иначе — список игры), без «не брать»
    private static JToken QuestPlan(Place place, bool agent)
    {
        var world = WithQuests(place);
        if (world.Quests is not { } taken)
            throw new ControlException("Задания не читаются");
        var settings = ControlCommands.OnUi(() => place.Tab.Settings.Quests);
        var offers = (agent ? QuestOffers.Takeable(world, place.Connection.QuestChecks, settings, out _) : world.AvailableQuests) ?? [];
        var connection = place.Connection;
        var plan = QuestRules.Plan(world, taken, offers.Where(o => !settings.Skips(o.Name)), connection.QuestCard, connection.QuestPlaces,
            settings);
        return AgentView.Plan(plan, world, connection.Lookup());
    }

    private static JToken Find(Place place, int tid) => AgentView.Find(place.Connection.Guide, tid, Now(place).Host.Position);

    private static JToken Go(Place place, Position goal, JObject request)
    {
        var seconds = (double?)request["seconds"] is { } s ? TimeSpan.FromSeconds(s) : GoDefault;
        var limit = seconds > GoMax ? GoMax : seconds;
        var margin = (bool?)request["avoidMobs"] == true ? AggroMargin : (float?)null;
        // Телепорт по дороге — по настройке «Телепорт в дальнем пути», запрос может её перебить
        var teleport = (bool?)request["teleport"] ?? ControlCommands.OnUi(() => (object)place.Tab.Settings.Walk.Teleport) is true;
        // Прыжки и «напрямик, пока строится карта» — по галочкам «Автопуть» вкладки
        var costs = (NavCosts)ControlCommands.OnUi(() => DriveWalk.Costs(place.Tab.Settings.Walk));
        Log(place, $"идти в ({goal.X:0.0}; {goal.Y:0.0}; h {goal.Height:0.0})");
        return Result(place, place.Connection.Go(goal, limit, margin, ControlRequest.Aborted.Value, teleport, costs));
    }

    // К NPC или мобу: точка на линии от перса к нему, не доходя ApproachStop м; высота — его
    private static JToken Approach(Place place, JObject request)
    {
        var npc = Npc(place, request);
        var from = Now(place).Host.Position;
        var stop = (float?)request["stop"] ?? ApproachStop;
        var dx = npc.Position.X - from.X;
        var dy = npc.Position.Y - from.Y;
        var length = (float)Math.Sqrt(dx * dx + dy * dy);
        var keep = length <= stop ? 0f : (length - stop) / length;
        var goal = new Position(from.X + dx * keep, npc.Position.Height, from.Y + dy * keep);
        // К NPC рядом — без телепорта
        request["teleport"] ??= false;
        return Go(place, goal, request);
    }

    private static JToken Skill(Place place, JObject request)
    {
        var id = Int(request, "id");
        var approach = (bool?)request["approach"] == true;
        var self = (bool?)request["self"] == true;
        var target = self ? 0 : Now(place).Host.TargetWid;
        if (!self && !approach && target == 0)
            throw new ControlException("Нет цели: сначала target (или self: true — на себя, approach: true — игра подведёт к цели сама)");
        return Act(place, new SkillAction(id, approach ? 0 : target, approach));
    }

    // Ценное надетое меняем только на то, что лучше по всему важному для класса (не наугад); снятое больше не продаётся
    private static JToken Equip(Place place, JObject request)
    {
        var slot = Int(request, "slot");
        var world = Now(place);
        var item = world.Inventory.FirstOrDefault(i => i.Slot == slot)
            ?? throw new ControlException($"В ячейке сумки {slot} ничего нет");
        var equipSlot = Opt(request, "equipSlot");
        var catalog = place.Connection.GearCatalog();
        var worn = world.Equipment.FirstOrDefault(i => i.Slot == equipSlot);
        if (worn is not null && GearCompare.Valuable(worn, catalog) is { } valuable)
        {
            var offer = catalog.Gear(item.Tid) is { } gear && gear.EquipSlot == equipSlot
                ? GearCompare.Judge(new ShopGood(0, null, item.Slot, item.Slot, item.Tid, item.Name) { Gear = gear }, gear, item, world, catalog)
                : null;
            if (offer is not { Better: true })
                throw new ControlException($"Надета ценная «{worn.Name}» ({valuable}), а «{item.Name}» не лучше её"
                    + (offer is null ? "" : $" ({GearCompare.Word(offer.Verdict)}: {offer.Why})") + " — не меняю");
        }
        var result = Act(place, new EquipItemAction(item, equipSlot));
        if (worn is not null)
            catalog.TakenOff.Add(worn.Tid);
        return result;
    }

    // Лавка торговца рядом: товары с ценами, у оружия и брони — лучше ли надетого
    private static JToken Shop(Place place, JObject request)
    {
        var npc = Seller(place, request);
        var world = Now(place);
        var deal = place.Connection.Shop();
        return AgentView.Shop(npc, deal.Goods(npc, world), deal.Offers(npc, world));
    }

    private static JToken Buy(Place place, JObject request)
    {
        var npc = Seller(place, request);
        var tid = (uint)Int(request, "tid");
        var count = (int?)request["count"] ?? 1;
        Log(place, $"купить {count} × tid {tid} у {npc.Name}");
        return Deal(place, place.Connection.Shop().Buy(npc, tid, count));
    }

    // Продать из ячейки сумки slot: count штук (по умолчанию всю стопку)
    private static JToken Sell(Place place, JObject request)
    {
        var npc = Seller(place, request);
        var slot = Int(request, "slot");
        var item = Now(place).Inventory.FirstOrDefault(i => i.Slot == slot)
            ?? throw new ControlException($"В ячейке сумки {slot} ничего нет");
        var count = (int?)request["count"] ?? item.Count;
        if (count <= 0 || count > item.Count)
            throw new ControlException($"В ячейке {slot} {item.Count} шт., а продать {count}");
        Log(place, $"продать {count} × {item.Name ?? item.Tid.ToString()} {npc.Name}");
        return Deal(place, place.Connection.Shop().Sell(npc, [(item, count)]));
    }

    // Заменить надетое лучшим из лавки: buy false — только показать
    private static JToken ShopUpgrade(Place place, JObject request)
    {
        var npc = Seller(place, request);
        var buy = (bool?)request["buy"] == true;
        if (buy)
            Log(place, $"заменить надетое лучшим у {npc.Name}");
        var result = place.Connection.Shop().Upgrade(npc, buy, (int?)request["maxPrice"]);
        if (!result.Ok)
            throw new ControlException(result.Text);
        return new JObject
        {
            ["ok"] = true,
            ["text"] = result.Text,
            ["better"] = new JArray(result.Offers.Where(o => o.Better).Select(AgentView.Offer)),
            ["steps"] = result.Steps.Count == 0 ? null : new JArray(result.Steps),
        };
    }

    private static JToken Deal(Place place, ShopDealResult result)
    {
        if (!result.Ok)
            throw new ControlException(result.Text);
        return new JObject { ["ok"] = true, ["text"] = result.Text, ["money"] = Now(place).Host.Money };
    }

    // Торговец из запроса (wid или name); не торгует — ошибка
    private static NpcInfo Seller(Place place, JObject request)
    {
        var npc = Npc(place, request);
        return npc.Shop is { Count: > 0 } ? npc : throw new ControlException($"{npc.Name}: не торговец (лавки нет)");
    }

    // Подойти и заговорить; подтверждение — окно открылось, в ответе — что в нём
    private static JToken Talk(Place place, NpcInfo npc)
    {
        Log(place, $"заговорить с {npc.Name}");
        return Deal(place, place.Connection.Quests().Talk(npc));
    }

    // Взять задание с проверкой по списку принятых; не взялось прямой просьбой — через окно NPC
    private static JToken QuestTake(Place place, JObject request)
    {
        var id = Int(request, "id");
        var npc = HasNpc(request) ? Npc(place, request) : null;
        Log(place, $"взять задание {id}");
        return Deal(place, place.Connection.Quests().Take(id, npc));
    }

    // Сдать задание с проверкой: успех — его нет в списке принятых или сменился шаг
    private static JToken QuestReturn(Place place, JObject request)
    {
        var id = Int(request, "id");
        var choice = Math.Max(1, (int?)request["choice"] ?? 1) - 1;
        var npc = HasNpc(request) ? Npc(place, request) : null;
        Log(place, $"сдать задание {id}");
        return Deal(place, place.Connection.Quests().Return(id, choice, npc));
    }

    private static bool HasNpc(JObject request) => Wid(request) is not null || !string.IsNullOrWhiteSpace((string?)request["name"]);

    // Итог разговора или дела с заданием: что в окне NPC после него; не вышло — ошибка с шагами
    private static JToken Deal(Place place, QuestDealResult result)
    {
        if (!result.Ok)
            throw new ControlException(result.Steps.Count == 0 ? result.Text : $"{result.Text}. Шаги: {string.Join("; ", result.Steps)}");
        var world = Now(place);
        return new JObject
        {
            ["ok"] = true,
            ["text"] = result.Text,
            ["at"] = AgentView.HostAt(world),
            ["dialog"] = AgentView.Dialog(world),
        };
    }

    // Ответ вариантом окна NPC (номер с 1, как в world.dialog); вернуть, что в окне стало
    private static JToken Choose(Place place, int option)
    {
        var world = Now(place);
        if (world.NpcDialogOpen != true)
            throw new ControlException("Окно NPC закрыто");
        var options = world.NpcTalk?.Options;
        if (options is not null && (option < 1 || option > options.Count))
            throw new ControlException($"В окне нет варианта {option}: вариантов {options.Count}");

        var result = (JObject)Act(place, new NpcDialogChooseAction(option - 1, options?[option - 1]));
        // Ответ сервера (задание, предмет, новое окно) приходит не сразу, снимок — раз в 250 мс
        Thread.Sleep(500);
        result["dialog"] = AgentView.Dialog(Now(place));
        return result;
    }

    // Сервер учит только у учителя (Capability.LearnAnywhere нет) — сначала talk с ним, иначе действие само откажет. Учит где
    // угодно — без разговора с NPC и при открытом окне «Умения», иначе «Служба недоступна»: закрыть окно NPC, открыть окно
    // умений, если оно закрыто (открытое не трогать: та же функция игры его прячет), и только потом учить
    private static JToken Learn(Place place, int id)
    {
        if (!place.Tab.SelectedServer.Capabilities.Has(Capability.LearnAnywhere))
            return Act(place, new LearnSkillAction(id));
        Act(place, new NpcDialogCloseAction());
        if (Now(place).SkillDialogOpen == false)
        {
            Act(place, new OpenSkillDialogAction());
            // Окно показывается сразу, а ответ сервера на разговор с «учителем умений» — следом
            Thread.Sleep(300);
        }
        try
        {
            return Act(place, new LearnSkillAction(id));
        }
        finally
        {
            // Открытое окно «Умения» держит разговор с «учителем умений» — NPC потом не принимают задания
            if (Now(place).SkillDialogOpen == true)
                place.Connection.Act(new CloseSkillDialogAction());
        }
    }

    private static void CloseWindows(Place place, bool npc)
    {
        var w = Now(place);
        if (npc && w.NpcDialogOpen == true)
            Act(place, new NpcDialogCloseAction());
        if (w.SkillDialogOpen == true)
            Act(place, new CloseSkillDialogAction());
    }

    private static int Opt(JObject request, string name) => (int?)request[name] ?? 0;

    private static JToken Act(Place place, GameAction action)
    {
        Log(place, action.Name);
        return Result(place, place.Connection.Act(action));
    }

    private static JToken Result(Place place, AgentResult result)
    {
        if (!result.Ok)
            throw new ControlException(result.Text);
        return new JObject { ["ok"] = true, ["text"] = result.Text, ["at"] = AgentView.HostAt(Now(place)) };
    }

    // Бой — боту: режим «Бить мобов» только по списку, центр — где стоит перс, и «Старт»
    private static JToken Hunt(Place place, JObject request)
    {
        var mobs = request["mobs"] is JArray list ? list.Select(m => ((string?)m)?.Trim()).Where(m => !string.IsNullOrEmpty(m)).ToList() : [];
        if (mobs.Count == 0)
            throw new ControlException("Нет списка mobs: названия мобов, как в world");
        var radius = (int?)request["radius"] ?? 30;
        return ControlCommands.OnUi(() =>
        {
            var tab = place.Tab;
            if (tab.IsRunning || tab.IsStopping)
                throw new ControlException($"{tab.TabTitle}: бот уже работает — сначала hunt_stop");

            var s = tab.Settings;
            SettingsPath.Write(s, "target.killMobs", true);
            SettingsPath.Write(s, "target.useMobList", true);
            SettingsPath.Write(s, "target.mobNames", new JArray(mobs));
            SettingsPath.Write(s, "target.farmRadius", radius);
            SettingsPath.Write(s, "target.farmCenter", "");
            SettingsPath.Write(s, "target.returnToCenter", true);
            // Не выбран ни скилл, ни меч, ни пет — бот стоял бы «нечем бить»: обычная атака есть у любого класса
            var sword = !s.Combat.UseSkill && !s.Combat.UseSword && !s.Pet.Enabled;
            if (sword)
                SettingsPath.Write(s, "combat.useSword", true);
            tab.Mode = BotMode.FarmMobs;
            tab.SettingsChangedOutside();
            tab.WindowLog.Info($"Агент: бить {string.Join(", ", mobs)} в радиусе {radius} м" + (sword ? " (скилл не выбран — обычной атакой)" : ""));
            if (tab.StartQuietly() is { } problem)
                throw new ControlException($"{tab.TabTitle}: не запустился — {problem}");
            return ControlCommands.TabStatus(tab, place.Number);
        });
    }

    private static JToken HuntStop(Place place)
    {
        ControlCommands.OnUi(() =>
        {
            if (!place.Tab.IsRunning)
                throw new ControlException($"{place.Tab.TabTitle}: бот не работает");
            place.Tab.WindowLog.Info("Агент: стоп боя");
            place.Tab.Stop();
            return new JObject();
        });
        // Остановка ждёт хода бота — вернуть, когда он уже стоит (агенту сразу действовать)
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(8) && ControlCommands.OnUi(() => (object)place.Tab.IsStopping) is true)
            Thread.Sleep(200);
        return ControlCommands.OnUi(() => ControlCommands.TabStatus(place.Tab, place.Number));
    }

    /// <summary>
    /// Ждать, пока что-то случится: прогресс задания, уровень, смерть, бот остановился — не дольше seconds (до 60). Вместо
    /// частых опросов world. Ответ — перс коротко и только то, что стало с заданиями за время ожидания.
    /// </summary>
    private static JToken Wait(Place place, JObject request)
    {
        var seconds = (double?)request["seconds"] ?? 30;
        var limit = TimeSpan.FromSeconds(Math.Min(seconds, WaitMax.TotalSeconds));
        var start = WithQuests(place);
        var progress = AgentView.QuestProgress(start);
        var running = ControlCommands.OnUi(() => (object)place.Tab.IsRunning) is true;
        var clock = Stopwatch.StartNew();
        string reason = "время вышло";
        while (clock.Elapsed < limit)
        {
            Thread.Sleep(500);
            var now = Now(place);
            if (now.Host.IsDead)
            {
                reason = "перс умер";
                break;
            }
            if (now.Host.Level != start.Host.Level)
            {
                reason = $"новый уровень {now.Host.Level}";
                break;
            }
            // Задания пришли только теперь (первый снимок с ними) — отсчёт от него, это не прогресс
            if (start.Quests is null && now.Quests is not null)
            {
                (start, progress) = (now, AgentView.QuestProgress(now));
                continue;
            }
            if (now.Quests is not null && AgentView.QuestProgress(now) != progress)
            {
                reason = "прогресс заданий";
                break;
            }
            if (running && ControlCommands.OnUi(() => (object)place.Tab.IsRunning) is false)
            {
                reason = "бот остановился";
                break;
            }
        }

        var end = Now(place);
        return new JObject
        {
            ["reason"] = reason,
            ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
            ["host"] = AgentView.HostBrief(end.Host),
            ["quests"] = AgentView.QuestChanges(start, end, place.Connection.Lookup()),
            ["bot"] = ControlCommands.OnUi(() => ControlCommands.TabStatus(place.Tab, place.Number)),
        };
    }

    // NPC или моб из запроса: wid (0x… или число) или name — ближайший живой с этим названием (часть названия)
    private static NpcInfo Npc(Place place, JObject request)
    {
        var world = Now(place);
        if (Wid(request) is { } wid)
            return world.Npcs.FirstOrDefault(n => n.Wid == wid) ?? throw new ControlException($"Рядом нет 0x{wid:X8}");
        var name = ((string?)request["name"])?.Trim();
        if (string.IsNullOrEmpty(name))
            throw new ControlException("Нужно wid или name");
        return world.Npcs.Where(n => !n.IsDead && n.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                   .OrderBy(n => n.Offset.Horizontal).FirstOrDefault()
               ?? throw new ControlException($"Рядом нет «{name}»");
    }

    // Телепорт у мастера телепортации рядом (тот же путь, что у ведомых в «Следовать»): «привет» мастеру, просим строку его списка,
    // ждём, что перс у точки. Деньги и уровень проверяет сервер — не хватило, перс остаётся на месте
    private static JToken Teleport(Place place, JObject request)
    {
        var npc = Npc(place, request);
        if (npc.Teleports is not { Count: > 0 } points)
            throw new ControlException($"{npc.Name}: не мастер телепортации (точек нет)");
        var to = ((string?)request["to"])?.Trim() ?? "";
        var point = points.FirstOrDefault(p => p.Name is { } n && n.IndexOf(to, StringComparison.OrdinalIgnoreCase) >= 0 && to.Length > 0)
                    ?? throw new ControlException($"У {npc.Name} нет «{to}»: {string.Join(", ", points.Select(p => p.Name))}");

        Act(place, new NpcHelloAction(npc.Wid));
        // Как у ведомых (NpcDeal.DialogWait): просьба до ответа сервера на «привет» — «Служба недоступна»
        Thread.Sleep(NpcDeal.DialogWait);
        Act(place, new NpcTeleportAction(point.Index, point.Name));
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(250);
            var here = Now(place).Host.Position;
            if (here.HorizontalDistanceTo(point.Position) <= 20)
            {
                // Окно мастера после телепорта остаётся открытым — закрыть, как ведомые
                place.Connection.Act(new NpcDialogCloseAction());
                return new JObject { ["ok"] = true, ["text"] = $"телепорт в «{point.Name}» (цена {point.Fee}): ✓", ["at"] = AgentView.HostAt(Now(place)) };
            }
        }
        throw new ControlException($"телепорт в «{point.Name}»: перс не у точки за 10 с — денег ({point.Fee}) или уровня не хватает?");
    }

    private static GroundItem Ground(Place place, JObject request)
    {
        var name = ((string?)request["name"])?.Trim() ?? "";
        return Now(place).GroundItems.Where(i => i.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                   .OrderBy(i => i.Offset.Horizontal).FirstOrDefault()
               ?? throw new ControlException(name.Length == 0 ? "На земле рядом ничего нет" : $"На земле рядом нет «{name}»");
    }

    private static uint? Wid(JObject request) => request["wid"] switch
    {
        JValue { Type: JTokenType.Integer } v => (uint)(long)v,
        JValue { Type: JTokenType.String } v when ((string)v!).Trim() is var t && t.Length > 0 =>
            uint.TryParse(t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t.Substring(2) : t,
                t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? NumberStyles.HexNumber : NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var w) ? w : throw new ControlException($"wid «{t}» — не число"),
        _ => null,
    };

    private static int Int(JObject request, string name)
        => (int?)request[name] ?? throw new ControlException($"Нет поля {name}");

    private static float Float(JObject request, string name)
        => (float?)request[name] ?? throw new ControlException($"Нет поля {name}");

    private static void Log(Place place, string what) => ControlCommands.OnUi(() =>
    {
        place.Tab.WindowLog.Info($"Агент: {what}");
        return new object();
    });
}
