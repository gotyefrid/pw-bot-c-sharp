using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Control;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Notes.Mcp;

/// <summary>Запущенные окна бота с каналом управления (в тестах — подставные).</summary>
public interface IBotWindows
{
    IReadOnlyList<int> Running();

    /// <summary>Запрос окну; ответ канала (<c>ok</c>, <c>result</c> / <c>error</c>).</summary>
    JObject Send(int pid, JObject request);
}

/// <summary>Окна бота по настоящим каналам (<see cref="ControlPipe"/>).</summary>
public sealed class PipeBotWindows : IBotWindows
{
    public IReadOnlyList<int> Running() => ControlPipe.Running();

    public JObject Send(int pid, JObject request) => ControlPipe.Send(pid, request, Wait((string?)request["command"]));

    // Сколько ждать ответа окна: идти — до 2 мин, ждать события — до минуты, действие в игру — до 30 с
    private static TimeSpan Wait(string? command) => command switch
    {
        "go" or "approach" => TimeSpan.FromSeconds(130),
        "stop_move" => TimeSpan.FromSeconds(5),
        "teleport" => TimeSpan.FromSeconds(20),
        // Разговор, прямая просьба и до 8 ответов в окне NPC — каждый ждёт снимков
        "quest_take" => TimeSpan.FromSeconds(90),
        "quest_return" => TimeSpan.FromSeconds(45),
        "shop_upgrade" => TimeSpan.FromSeconds(90),
        "wait" => TimeSpan.FromSeconds(70),
        "world" or "find" or "shop" or "gear" or "status" or "settings" => TimeSpan.FromSeconds(15),
        _ => TimeSpan.FromSeconds(30),
    };
}

/// <summary>
/// Инструменты MCP для окон бота. Какая вкладка — по нику персонажа (надпись вкладки) или PID окна и номеру вкладки; одна
/// вкладка на всех — можно не указывать.
/// </summary>
public static class BotTools
{
    public static IReadOnlyList<McpTool> All(IBotWindows windows) =>
    [
        new("status",
            "Запущенные окна бота «Заметки» (Notes.exe) с включённым управлением: PID, папка копии, версия, режимы; по каждой вкладке — "
            + "персонаж, сервер, подключён ли к клиенту, работает ли бот, режим, состояние, HP и цель. Только чтение.",
            Schema(), _ => Status(windows)),
        new("start",
            "Запустить бота на вкладке (как кнопка «Старт»): клиент должен быть подключён. Возвращает состояние вкладки.",
            Schema(TargetProperties()), a => Command(windows, a, "start")),
        new("stop",
            "Остановить бота на вкладке (как кнопка «Стоп»). Остановка дожидается хода бота — состояние «Останавливаю…» ещё несколько "
            + "секунд. Возвращает состояние вкладки.",
            Schema(TargetProperties()), a => Command(windows, a, "stop")),
        new("set_mode",
            "Сменить режим бота на вкладке (как список «Режим» в окне). Работающий бот при смене режима останавливается — запустить снова "
            + "через start. Режимы — в status (modes).",
            Schema(TargetProperties(new JObject
            {
                ["mode"] = new JObject { ["type"] = "string", ["description"] = "Название режима, как в окне: например «Бить мобов»" },
            }), "mode"),
            a => Command(windows, a, "mode", new JObject { ["mode"] = a["mode"] })),
        new("get_settings",
            "Настройки персонажа на вкладке — JSON, как в его файле characters\\<сервер>\\<ник>.json (без подключения, лога окна и "
            + "Telegram). path — только часть: имена через точку, номер в списке с 0 (walk, loot.waitSeconds). Только чтение.",
            Schema(TargetProperties(new JObject
            {
                ["path"] = new JObject { ["type"] = "string", ["description"] = "Часть настроек, например walk или loot.waitSeconds" },
            })),
            a => Command(windows, a, "settings", new JObject { ["path"] = a["path"] })),
        new("set_setting",
            "Поменять одну настройку персонажа (как правка в окне): сохраняется в его файл и через 0,5 с уходит работающему боту. "
            + "path — как в get_settings; value — JSON того же вида (число, true/false, строка, список, объект). Возвращает было/стало.",
            Schema(TargetProperties(new JObject
            {
                ["path"] = new JObject { ["type"] = "string", ["description"] = "Имена через точку, например walk.avoidAggro" },
                ["value"] = new JObject { ["description"] = "Новое значение — JSON того же вида, что в get_settings" },
            }), "path", "value"),
            a => Command(windows, a, "set", new JObject { ["path"] = a["path"], ["value"] = a["value"] })),
        new("quest_rule",
            "Правила заданий в режиме «Выполнение квестов» (те же кнопки, что на странице «Задания»; порядок дел задаёт очередь — "
            + "quest_queue). do: never — не брать никогда (список «не брать»; действует на автосбор и звенья цепочки, строку очереди, "
            + "поставленную игроком, бот берёт всё равно); stones — камни души в награде на выбор (names — весь список по важности: "
            + "Рубиновый, Сапфировый, Янтарный, Изумрудный камень; пусто — камни не брать; другое название — отказ); chase — предел погони "
            + "за мобом задания (meters, 0–500, 0 — без предела). on: false — снять правило. Задание — id (из world: quests, available) или "
            + "name. Без do ничего не меняет, показывает правила. Ответ: done и rules (never, stones, chase). Действует сразу, в том числе "
            + "на работающего бота; в логе окна — «Команда извне». Персонаж в группе — правило ставится всей группе (у кого задания нет — "
            + "мимо; кому поставили — в group); scope: me — только ему.",
            Schema(TargetProperties(new JObject
            {
                ["do"] = new JObject { ["type"] = "string", ["enum"] = new JArray("never", "stones", "chase"), ["description"] = "Что сделать; без — только показать правила" },
                ["id"] = new JObject { ["type"] = "integer", ["description"] = "Номер задания (never)" },
                ["name"] = new JObject { ["type"] = "string", ["description"] = "Название задания, как в журнале (never)" },
                ["on"] = new JObject { ["type"] = "boolean", ["description"] = "true (по умолчанию) — поставить правило, false — снять" },
                ["names"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "stones: камни души по важности, весь список" },
                ["meters"] = new JObject { ["type"] = "integer", ["description"] = "chase: предел погони, м (0–500, 0 — без предела)" },
                ["scope"] = new JObject { ["type"] = "string", ["enum"] = new JArray("group", "me"), ["description"] = "group (по умолчанию) — всей группе персонажа, me — только ему" },
            })),
            a => Pass(windows, a, "quest_rule")),
        new("quest_queue",
            "Очередь заданий персонажа в «Выполнении квестов»: непустая — бот делает только её, сверху вниз; строку ниже — попутно, если "
            + "по дороге (крюк до 100 м); 5 готовых к сдаче из очереди — идёт сдавать все; задания вне очереди не делает и не сдаёт, даже готовые. Строка — "
            + "задание и вся его цепочка (chain: true, по умолчанию; звенья считаются заново по сданным) или только оно (chain: false). "
            + "do: add — в конец (id, chain; уже в очереди — отказ; строки, которые входят в новую цепочку, убираются); remove — убрать "
            + "строку (id); move — перенести строку id перед строкой задания before (без before — в конец); first — «сделать первым»: строку наверх и снять "
            + "отсрочки (задания нет в очереди — добавить первым, chain как у add); retry — застрявшее снова в работу; choose — выбор игрока в строке: "
            + "id — ветка развилки или вариант задания «выполнить одно из», who — ник участника группы (без него — персонаж вкладки; у каждого выбор свой); "
            + "пока не выбрано, строка ждёт, взятое у NPC вручную — тоже выбор; добавить сам вариант (add) — значит поставить его задание и сразу выбрать; clear — очистить; gather — собрать автоматически по плану (в конец; только разделы " + Notes.Core.Brain.QuestAutoFill.SectionsText + ", остальное, даже взятое, добавляют add; не берёт «не брать», "
            + "цели, которые бот не умеет, другую локацию (если моба нет снаружи), место неизвестно; что не взято и почему — в gathered); auto (on) — галка «собирать "
            + "автоматически по окончании» в настройках персонажа (в группе — группы). Без do — только показать. Пустая очередь: бот сразу "
            + "встаёт, ничего не сдавая («очередь пуста»), с галкой — собирает новую; кончилась — одно сообщение в Telegram. У персонажа в группе — "
            + "очередь группы, одна на всех: шаг выбирает группа (отставшие догоняют, остальные помогают), строка закрывается, когда в ней "
            + "никому больше нечего делать; gather собирает по всем участникам с «Заданиями группы» и «мал уровень»; конец — встаёт вся группа. Застрявшее звено (не дойти, NPC "
            + "не дал или не принял, не знаю место) бот пробует снова через 5 мин, с третьего раза — только по retry, и идёт к следующей "
            + "строке. Очередь персонажа живёт, пока открыто окно бота (переживает стоп и старт), очередь группы — и после перезапуска, пока группу не распустили. Ответ: done, rows (n, id, name, chain, links — звенья с stuck, note — почему строка ждёт), "
            + "doneCount — сколько строк сделано, gathered — итог последнего автосбора.",
            Schema(TargetProperties(new JObject
            {
                ["do"] = new JObject { ["type"] = "string", ["enum"] = new JArray("add", "remove", "move", "first", "retry", "choose", "clear", "gather", "auto"), ["description"] = "Что сделать; без — только показать очередь" },
                ["id"] = new JObject { ["type"] = "integer", ["description"] = "Номер задания (из world: quests, available или quest)" },
                ["chain"] = new JObject { ["type"] = "boolean", ["description"] = "add и first: true (по умолчанию) — вся цепочка, false — только это задание" },
                ["before"] = new JObject { ["type"] = "integer", ["description"] = "move: перед строкой какого задания; без — в конец" },
                ["who"] = new JObject { ["type"] = "string", ["description"] = "choose: ник участника группы, за которого выбираем; без — персонаж вкладки" },
                ["on"] = new JObject { ["type"] = "boolean", ["description"] = "auto: true — собирать автоматически по окончании, false — нет" },
            })),
            a => Pass(windows, a, "quest_queue")),
        new("group",
            "Группы персонажей окна: сборка и удержание пати (группа ничего не знает о режимах бота — пати держит запущенный бот в любом). "
            + "Те же действия, что на вкладке «Группа»; группа помнит персонажей (ники), а не вкладки, и переживает перезапуск окна. "
            + "do: create — собрать группу (nicks — от двух до десяти, первый лидер; персонажи открытых вкладок одного сервера, не в других "
            + "группах); add — добавить персонажа (group, nick); remove — убрать (nick): он выйдет из пати, осталось меньше двух — группа "
            + "исчезнет; leader — сделать лидером (nick): пати собрана — бот передаст лидерство в игре; disband — распустить (group): все "
            + "выйдут из пати; start / stop (group) — запустить / остановить ботов группы; keepleader (group, on) — возвращать лидерство "
            + "выбранному лидеру само после вылета (по умолчанию да; выключено — только по leader); wait — сколько минут ждать вылетевшего до "
            + "сообщения в Telegram (group, minutes); gather — радиус сбора перед боем в «Выполнении квестов» (group, meters); revive — сколько секунд погибшему ждать воскрешения от лекаря пати (group, seconds; 0 — не ждать); scope — «Задания группы» в «Выполнении квестов» (group, scope: any — любые, как было; most — нужные большинству; common — только общие; не общие группа не делает, общих нет — стоп группы и Telegram). Без do — только состояние: groups (id, итог summary, участники с состоянием text и "
            + "цветом tone, hint — что будет при «Старт», warning от сторожа, attention) и free — свободные персонажи. Вопросов нет: "
            + "агент отвечает за действие сам. Ответ: done и то же состояние. Группы общие на окно: tab не нужен (если окон несколько — pid).",
            Schema(TargetProperties(new JObject
            {
                ["do"] = new JObject
                {
                    ["type"] = "string", ["description"] = "Что сделать; без — только состояние",
                    ["enum"] = new JArray("create", "add", "remove", "leader", "disband", "start", "stop", "wait", "keepleader", "gather", "revive", "scope"),
                },
                ["group"] = new JObject { ["type"] = "integer", ["description"] = "Номер группы (add, disband, start, stop, wait)" },
                ["nick"] = new JObject { ["type"] = "string", ["description"] = "Ник персонажа (add, remove, leader)" },
                ["nicks"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "Ники новой группы, первый — лидер (create)" },
                ["minutes"] = new JObject { ["type"] = "integer", ["description"] = "Минут ждать вылетевшего (wait)" },
                ["on"] = new JObject { ["type"] = "boolean", ["description"] = "true (по умолчанию) — возвращать лидерство само, false — нет (keepleader)" },
                ["meters"] = new JObject { ["type"] = "integer", ["description"] = "Радиус сбора перед боем, м (gather)" },
                ["seconds"] = new JObject { ["type"] = "integer", ["description"] = "Секунд ждать воскрешения, 0 — не ждать (revive)" },
                ["scope"] = new JObject { ["type"] = "string", ["enum"] = new JArray("any", "most", "common"), ["description"] = "Задания группы: any — любые, most — нужные большинству, common — только общие (scope)" },
            })),
            a => Pass(windows, a, "group")),
        .. AgentTools(windows),
    ];

    // Агент ведёт перса (эксперимент): смотреть — в любом окне; действовать — в окне агента, пока бот на вкладке стоит
    private static IEnumerable<McpTool> AgentTools(IBotWindows windows)
    {
        McpTool Tool(string name, string description, JObject? properties = null, params string[] required)
            => new(name, description, Schema(TargetProperties(properties), required), a => Pass(windows, a, name));

        JObject Props(params (string Name, string Type, string Description)[] list)
            => new(list.Select(p => new JProperty(p.Name, new JObject { ["type"] = p.Type, ["description"] = p.Description })));

        var who = Props(("wid", "string", "WID из world (0x…)"), ("name", "string", "Или название (часть): ближайший живой"));

        yield return Tool("world",
            "Что видит бот на вкладке — по частям (parts). Без parts — host, target, quests, npcs, mobs, dialog, bot. Части: "
            + "host — перс (уровень, HP, MP/ярость/ци, опыт, деньги, координаты; признаки flying, inWater, sitting, dead, casting — только "
            + "когда true; stats — когда есть свободные очки); target — цель (с HP); quests — принятые задания с прогрессом (turnIn: «само» — сдавать не нужно; reward — опыт, деньги, дух; next — "
            + "ближайшее место цели: моб, ресурс, зона или кому сдать; rewardChoices — "
            + "сколько наград на выбор); available — задания, которые можно взять сейчас (проверка игры; без списка «не брать» — настройка quests.skipNames): "
            + "id, name, giverNpcTid, giverAt — где дающий, reward; questItems — сумка заданий; npcs — "
            + "ближайшие NPC (name, tid, wid, расстояние, координаты; у мастеров — teleports, у торговцев — shop); mobs — живые мобы "
            + "сводкой по видам (name, tid, level, count, ближайший: wid, distance, at; aggressive, aggroRadius; attacksHost — сколько "
            + "бьют перса); ground — предметы на земле; bag — сумка (slots, items); equipment — надетое; skills — скиллы с перезарядкой "
            + "(пассивные — passive: true); dialog — окно NPC (открыто ли, текст, варианты ответа — и у заданий-сообщений, которые "
            + "сервер открывает сам); bot — состояние бота. parts: [\"all\"] — все. full: true — подробно, как раньше: каждый моб "
            + "отдельно (HP, состояние), NPC со всеми полями, задания с наградами и сумка (у оружия и брони gear: можно ли надеть, "
            + "лучше ли надетого — verdict: лучше / хуже / спорно / то же, why). У надетого и в сумке ценные вещи — valuable (почему): "
            + "бот их не продаёт. Названия мобов и предметов цели — и когда их нет рядом. Пустых полей нет; часть null — на этом сервере не "
            + "читается. Координаты: x, y — по земле, h — высота. Только чтение.",
            Merge(new JObject
            {
                ["parts"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string", ["enum"] = new JArray(WorldQuery.All.Append("all")) },
                    ["description"] = "Какие части вернуть; без — обычный набор",
                },
            }, Props(("full", "boolean", "Подробно (каждый моб, награды заданий)"))));
        yield return Tool("quest",
            "Всё о задании id — взятом или нет, из записи задания: цель, текст, кто даёт (delivery — выдаётся само, без NPC, или само "
            + "при входе в зону) и кому сдать (или «само»), уровень, что нужно "
            + "для взятия (задания до него, предметы, деньги, репутация, классы), что выдают при взятии, правила (раз в день, можно "
            + "отказаться, провал при смерти, лимит), цели (мобы, предметы, деньги, ожидание), награда (опыт, деньги, дух, репутация, "
            + "на выбор), thenQuest — задание, которое сервер выдаёт сразу после сдачи, подзадания (parts) или «одно из» (oneOf) и places — где что: даёт, сдать, моб, ресурс (forItem — для какого "
            + "предмета), зона; ближайшая точка (at), расстояние, сколько мест знаем (known; 0 — не знаем). Взятое — taken: true; в окне агента у "
            + "невзятого — canTake и whyNot (проверка игры). Только чтение.",
            Props(("id", "integer", "Номер задания (из world: quests, available; parts, needs.quests)")), "id");
        yield return Tool("quest_plan",
            "План заданий без раздумий: что взять, выполнить и сдать — по порядку. Каждый шаг — ближайший к месту прошлого из тех, что "
            + "уже можно (выполнить — после взять, сдать — после выполнить): у одного NPC — пачкой, цели в одной стороне — за один "
            + "заход; задание с лимитом времени — взял и сразу делаешь; «само» — без сдачи. Шаги: step (взять, выполнить, подождать, "
            + "сдать), what, questId, place (что, кто, at, distance — от перса), walk — метров от прошлого шага (по прямой, без "
            + "телепортов). notes — что засчитается само, что станет видно после взятия, чьих мест не знаем. Берёт принятые и "
            + "доступные (без «не брать»); учитывает «не брать» (quest_rule). Только чтение.");
        yield return Tool("gear",
            "Что из сумки и наград принятых заданий лучше надетого у этого персонажа. Что важно — по классу (important): бойцам — "
            + "физ. атака и сила (лучнику и убийце — ловкость), магам и лекарям — маг. атака, мана и интеллект; всем — защита, маг. "
            + "защита, здоровье, выносливость; со свойствами вещей и камнями. equipment — надетое (valuable — ценная: цвет названия, "
            + "свойства, ячейки, создатель); bag и rewards — оружие и броня: cannotWear (почему нельзя надеть), verdict (лучше — "
            + "ничего важного не хуже, что-то лучше; хуже; спорно — что-то лучше, что-то хуже: бот сам не меняет; то же), why "
            + "(разница), wornValuable; better — что можно надеть вместо надетого. Надетое с прочностью 0 ничего не даёт. Только чтение.");
        yield return Tool("find",
            "Где в мире моб, NPC или ресурс по tid (места из файла клиента): сколько мест известно и ближайшие к персу. Только чтение.",
            Props(("tid", "integer", "tid моба, NPC или ресурса (из заданий в world)")), "tid");
        yield return Tool("go",
            "Идти нашим путём в точку мира (в обход гор, камней, домов; в воздухе — полётом). Спускается с края (плита, крыша, обрыв); "
            + "прыгает на уступы и через камни, если на вкладке включено «Прыгать» (walk.jumps). Нет карты места — идёт напрямик и строит "
            + "её (в text — «шёл напрямик»). Не дольше seconds (по умолчанию 60, до 120): не дошёл — вызвать ещё раз. avoidMobs — "
            + "обходить агр мобов. Далеко, а мастер телепортации рядом переносит заметно ближе — сначала телепорт (настройка "
            + "walk.teleport; teleport: false/true — перебить); почему телепорт или пешком — в text. "
            + "Городской портал (walk.portalSkill — скилл, walk.portalScroll — предмет) и руна переноса (walk.portalRune) — только в походах самого бота, здесь их нет.",
            Props(("x", "number", "x"), ("y", "number", "y"), ("h", "number", "Высота (h)"), ("seconds", "number", "Не дольше, с"),
                ("avoidMobs", "boolean", "Обходить агр"), ("teleport", "boolean", "Телепорт по дороге: по умолчанию — как в настройке")), "x", "y", "h");
        yield return Tool("teleport",
            "Телепорт у мастера телепортации рядом (wid или name мастера): to — название точки (часть) из его teleports в world. Деньги "
            + "и уровень проверяет сервер. Подтверждение — перс у точки.",
            Merge(who, Props(("to", "string", "Куда (часть названия)"))), "to");
        yield return Tool("stop_move",
            "Остановить «идти»/«подойти» агента: перс встаёт на месте. Прерванный вызов go мост останавливает сам.");
        yield return Tool("approach",
            "Подойти нашим путём к NPC или мобу (wid или name), остановиться за stop м (по умолчанию 2,5). Прыжки и спуски — как в go.",
            Merge(who, Props(("stop", "number", "Не доходя, м"), ("seconds", "number", "Не дольше, с"), ("avoidMobs", "boolean", "Обходить агр"))));
        yield return Tool("target", "Выбрать цель (моба или NPC) — wid или name.", who);
        yield return Tool("skill",
            "Скилл id по выбранной цели. approach: true — игра сама подведёт к цели по прямой (без препятствий); self: true — на себя.",
            Props(("id", "integer", "id скилла (из world.skills)"), ("approach", "boolean", "Игра подводит сама"), ("self", "boolean", "На себя")),
            "id");
        yield return Tool("attack", "Обычная атака по выбранной цели.");
        yield return Tool("talk",
            "Заговорить с NPC (игра сама подходит и открывает диалог) — wid или name. Открытое окно другого разговора сначала "
            + "закрывается. Подтверждение — окно NPC открылось (до 15 с); возвращает, что в нём (dialog).", who);
        yield return Tool("quest_take",
            "Взять задание id. Окно NPC закрыто — сначала заговорит с NPC (wid или name; без них — с тем, кто даёт задание, ближайшим). "
            + "Сначала прямая просьба; не взялось — как игрок через окно NPC: пункт «Задание», строка с названием задания, дальше по "
            + "одному ответу (не прощание), пока задание не появится или окно не закроется (до 8 ответов). Успех — только когда задание "
            + "(или его подзадание) появилось в списке принятых; уже взятое — успех без действий. Не взялось — ошибка с шагами. После "
            + "взятия окно NPC закрывает сам; в окне сообщение сервера (окно сменилось) — оставляет: оно в dialog ответа.",
            Merge(Props(("id", "integer", "id задания (из world, часть available)")), who), "id");
        yield return Tool("quest_return",
            "Сдать задание id; choice — награда на выбор, с 1 (сколько их — rewardChoices в world, сами — world с full: true). Окно NPC "
            + "закрыто — сначала заговорит с NPC (wid или name; без них — с тем, кому сдавать, ближайшим). Успех — только когда задания "
            + "нет в списке принятых или сменился его шаг (новые задания — в text). Не принял — ошибка. После сдачи окно NPC закрывает "
            + "сам; в окне сообщение сервера (окно сменилось) — оставляет: оно в dialog ответа.",
            Merge(Props(("id", "integer", "id задания"), ("choice", "integer", "Награда, с 1")), who), "id");
        yield return Tool("learn", "Выучить скилл id персу (Comeback 1.4.6 — где угодно, вне боя: окно NPC закрывается, окно «Умения» открывается само; на остальных — у учителя, сначала talk с ним). Подтверждение — скилл появился или вырос уровень.", Props(("id", "integer", "id скилла")), "id");
        yield return Tool("close_dialog", "Закрыть окно NPC.");
        yield return Tool("dialog_choose",
            "Ответить вариантом окна NPC (как щелчок по строке): option — номер из world.dialog.options, с 1. Так же отвечают на "
            + "задание-сообщение, которое сервер открывает сам (без NPC рядом): после ответа он выдаёт задание, предмет или ничего. "
            + "Подтверждение — окно закрылось или в нём новое; возвращает, что в окне стало (dialog).",
            Props(("option", "integer", "Номер варианта, с 1")), "option");
        yield return Tool("revive", "Воскреснуть в ближнем городе (перс мёртв).");
        yield return Tool("pickup", "Поднять ближайший предмет с земли (name — часть названия).", Props(("name", "string", "Название (часть)")));
        yield return Tool("gather", "Собрать ближайший ресурс (name — часть названия): копать, рвать.", Props(("name", "string", "Название (часть)")));
        yield return Tool("equip", "Надеть вещь из ячейки сумки slot (bag в world) в ячейку экипировки equipSlot (оружие — 0, по умолчанию). "
            + "Ценное надетое меняет только на то, что лучше (gear): иначе отказ.",
            Props(("slot", "integer", "Ячейка сумки"), ("equipSlot", "integer", "Ячейка экипировки")), "slot");
        yield return Tool("shop",
            "Лавка NPC-торговца рядом (wid или name; торговцы в world — с полем shop): товары по вкладкам — tid, название, цена штуки "
            + "(null — не знаем; сервер берёт около 5 % сверху). У оружия и брони — gear: что даёт (атака и маг. атака — средний урон, защита, "
            + "маг. защита, здоровье), место экипировки, можно ли надеть (cannotWear — почему нет) и лучше ли надетого (better, why). "
            + "Только чтение.",
            who);
        yield return Tool("buy",
            "Купить у торговца рядом (wid или name, не дальше 5 м — иначе сначала approach): tid из shop, count штук (по умолчанию 1). "
            + "Заговорит с NPC, купит, закроет окно. Подтверждение — вещь в сумке, деньги уменьшились.",
            Merge(who, Props(("tid", "integer", "tid товара (из shop)"), ("count", "integer", "Сколько, по умолчанию 1"))), "tid");
        yield return Tool("sell",
            "Продать торговцу рядом (wid или name, не дальше 5 м) из ячейки сумки slot (bag в world): count штук, по умолчанию вся "
            + "стопка. Заговорит с NPC, продаст, закроет окно. Подтверждение — в ячейке стало меньше. Ценное (valuable) и снятое ботом "
            + "при замене не продаёт.",
            Merge(who, Props(("slot", "integer", "Ячейка сумки"), ("count", "integer", "Сколько, по умолчанию всю стопку"))), "slot");
        yield return Tool("shop_upgrade",
            "Заменить надетое оружие и броню лучшим из лавки торговца рядом (wid или name). Лучше — только если ни один важный для "
            + "класса показатель (как в gear — с учётом свойств и камней надетого) не ниже, а хотя бы один выше, и перс может это надеть "
            + "(класс, уровень, сила/ловкость/интеллект/выносливость). На каждое место — лучшее из лучших, всё вместе по карману. "
            + "buy: false (по умолчанию) — только показать; buy: true — купить и сразу надеть (снятое остаётся в сумке). maxPrice — не "
            + "дороже за вещь.",
            Merge(who, Props(("buy", "boolean", "Купить и надеть"), ("maxPrice", "integer", "Не дороже за вещь"))));
        yield return Tool("stats",
            "Вложить свободные очки характеристик (statPoints в world): сколько добавить в vitality (выносливость), energy (интеллект), "
            + "strength (сила), agility (ловкость). Сразу, без отмены.",
            Props(("vitality", "integer", "Выносливость"), ("energy", "integer", "Интеллект"), ("strength", "integer", "Сила"),
                ("agility", "integer", "Ловкость")));
        yield return Tool("hunt",
            "Бой — боту: режим «Бить мобов» только по списку mobs (названия, как в world), центр — где стоит перс, радиус radius м "
            + "(по умолчанию 30), и «Старт». Бот бьёт своей связкой скиллов (настройки combat); не выбрано ничего — включает обычную атаку. "
            + "Следить — wait, закончить — hunt_stop.",
            Merge(Props(("radius", "integer", "Радиус, м")), new JObject
            {
                ["mobs"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "Названия мобов" },
            }), "mobs");
        yield return Tool("hunt_stop", "Остановить бой бота (после hunt); возвращает, когда бот уже стоит.");
        yield return Tool("wait",
            "Ждать события: прогресс задания, новый уровень, смерть, бот остановился — не дольше seconds (по умолчанию 30, до 60). "
            + "Возвращает причину (reason), перса коротко (host: hp, maxHp, mp, maxMp, level, exp, expToLevel, at, dead), что стало с "
            + "заданиями за время ожидания (quests: added — новые с целями, removed — исчезли (id, name), changed — сдвинулись цели; "
            + "строка «без изменений» или «не читаются») и состояние бота. Все задания целиком — world с parts: [\"quests\"].",
            Props(("seconds", "number", "Не дольше, с")));
    }

    private static JObject Merge(JObject a, JObject b)
    {
        var all = (JObject)a.DeepClone();
        all.Merge(b);
        return all;
    }

    // Аргументы инструмента — в запрос окну как есть (кроме того, какая вкладка)
    private static string Pass(IBotWindows windows, JObject arguments, string command)
    {
        var extra = (JObject)arguments.DeepClone();
        extra.Remove("command");
        extra.Remove("character");
        extra.Remove("pid");
        extra.Remove("tab");
        return Command(windows, arguments, command, extra);
    }

    private static JObject Schema(JObject? properties = null, params string[] required)
    {
        var schema = new JObject { ["type"] = "object", ["properties"] = properties ?? new JObject() };
        if (required.Length > 0)
            schema["required"] = new JArray(required);
        return schema;
    }

    private static JObject TargetProperties(JObject? more = null)
    {
        var properties = new JObject
        {
            ["character"] = new JObject { ["type"] = "string", ["description"] = "Ник персонажа — надпись вкладки (из status)" },
            ["pid"] = new JObject { ["type"] = "integer", ["description"] = "PID окна бота, если персонажа нет или ники совпадают" },
            ["tab"] = new JObject { ["type"] = "integer", ["description"] = "Номер вкладки в окне, с 1 (вместе с pid)" },
        };
        if (more is not null)
            properties.Merge(more);
        return properties;
    }

    private static string Status(IBotWindows windows)
    {
        var pids = windows.Running();
        if (pids.Count == 0)
            return "Нет запущенных окон бота с управлением извне. Включается в settings.json копии бота: "
                + "\"connection\": { \"control\": true }, и действует со следующего запуска окна.";

        var all = new JArray();
        foreach (var pid in pids)
            all.Add(Ask(windows, pid, new JObject { ["command"] = "status" }));
        return all.ToString(Formatting.Indented);
    }

    // Команда вкладке: ответ окна — текстом; отказ окна — ошибкой инструмента
    private static string Command(IBotWindows windows, JObject arguments, string command, JObject? extra = null)
    {
        var (pid, tab) = Find(windows, arguments);
        var request = new JObject { ["command"] = command, ["tab"] = tab };
        if (extra is not null)
            request.Merge(extra);
        var reply = Send(windows, pid, request);
        if (!reply.Value<bool>("ok"))
            throw new ToolException((string?)reply["error"] ?? "Окно отказало без причины");
        return reply["result"]?.ToString(Formatting.Indented) ?? "";
    }

    private static JObject Send(IBotWindows windows, int pid, JObject request)
    {
        try
        {
            return windows.Send(pid, request);
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            throw new ToolException($"Окно {pid} не ответило: {e.Message}");
        }
    }

    // Ответ окна; не ответило — запись с ошибкой, остальные окна всё равно показываем
    private static JToken Ask(IBotWindows windows, int pid, JObject request)
    {
        try
        {
            var reply = Send(windows, pid, request);
            if (reply.Value<bool>("ok"))
                return reply["result"] ?? JValue.CreateNull();
            return new JObject { ["pid"] = pid, ["error"] = (string?)reply["error"] };
        }
        catch (ToolException e)
        {
            return new JObject { ["pid"] = pid, ["error"] = e.Message };
        }
    }

    /// <summary>Окно и вкладка из аргументов: pid + tab, иначе ник персонажа, иначе единственная вкладка.</summary>
    private static (int Pid, int Tab) Find(IBotWindows windows, JObject arguments)
    {
        var pid = (int?)arguments["pid"];
        var tab = (int?)arguments["tab"];
        var character = ((string?)arguments["character"])?.Trim();
        if (pid is int p && tab is int t)
            return (p, t);

        var pids = windows.Running();
        if (pids.Count == 0)
            throw new ToolException("Нет запущенных окон бота с управлением извне");
        if (tab is int only && pid is null && pids.Count == 1)
            return (pids[0], only);

        var places = new List<(int Pid, int Tab, string Character)>();
        foreach (var id in pids)
        {
            if (Ask(windows, id, new JObject { ["command"] = "status" })["tabs"] is not JArray tabs)
                continue;
            places.AddRange(tabs.Select(x => (id, (int)x["tab"]!, (string?)x["character"] ?? "")));
        }

        var known = string.Join("; ", places.Select(x => $"«{x.Character}» (pid {x.Pid}, вкладка {x.Tab})"));
        if (!string.IsNullOrEmpty(character))
        {
            var found = places.Where(x => string.Equals(x.Character, character, StringComparison.OrdinalIgnoreCase)).ToList();
            return found.Count switch
            {
                1 => (found[0].Pid, found[0].Tab),
                0 => throw new ToolException($"Нет вкладки с персонажем «{character}». Есть: {known}"),
                _ => throw new ToolException($"Вкладок с персонажем «{character}» несколько — укажите pid и tab: {known}"),
            };
        }

        if (places.Count == 1)
            return (places[0].Pid, places[0].Tab);
        throw new ToolException($"Укажите character (или pid и tab). Вкладки: {known}");
    }
}
