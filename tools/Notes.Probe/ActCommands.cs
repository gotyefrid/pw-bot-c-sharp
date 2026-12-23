using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Clicker;
using Notes.Core.Clients;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Session;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Полуавто-тесты действий в игре. ВЫЗЫВАЮТ ФУНКЦИИ ИГРЫ (поток в процессе клиента) — запускает владелец.
/// Каждый тест: снимок → одно действие → снимки раз в 200 мс → ✅/❌ и время до подтверждения.
/// </summary>
internal static class ActCommands
{
    public const string Usage = """
          act target [имя]      выбрать ближайшего живого моба (в названии которого есть «имя»)
          act untarget          снять цель
          act assist НИК        «Ассист»: взять в цель то же, что у члена пати рядом (часть ника)
          act sit / act stand   медитация: сесть / встать (packets.sitDownCommand / standUpCommand)
          act jump              прыжок, как «Пробелом» (в воздухе — второй, двойной)
          act follow НИК        «Следовать» за игроком рядом (часть ника) — ведёт сам клиент
          act select-player НИК взять в цель члена пати или самого персонажа (часть ника)
          act party-invite НИК  пригласить в пати игрока рядом (часть ника); пати нет — создаст её
          act party-accept [НИК]  принять приглашение в пати (Probe party показывает приглашения); НИК — от кого, по умолчанию первое живое
          act party-leave       выйти из пати
          act party-leader НИК  передать лидерство члену пати (шлёт лидер)
          act party-loot free|random  раздел лута для следующей пати (вне пати)
          act npc-hello [имя]   начать разговор с NPC в цели или ближайшим NPC, в имени которого есть «имя» (откроется его окно)
          act npc-bank          открыть банк у банкира, стоя рядом с ним (разговор не нужен)
          act hello-test [имя] [--stop] [--run МС]  опыт: «привет» NPC отсюда — открылось ли окно и через сколько мс, дальность;
                                --stop — сразу перед ним «стоять»; --run — сначала бежать к NPC столько мс
          act buff-test СКИЛЛ [--on НИК] [--run dx dy dh МС] [--pause МС]  опыт: скилл-баф пакетом — стоя, в полёте, в воде, на ходу; --run —
                                сначала двигаться туда столько мс, --pause — «стоять» и подождать столько мс (без него — на ходу); печатает,
                                когда начался каст, пошла перезарядка и у кого из пати какие значки появились
          act packet HEX        опыт: пакет серверу как есть (команда 2 байта + данные, little-endian), без проверок
          act npc-back           закрыть окно разговора с NPC, как кнопкой «Назад» (разговор сервер помнит)
          act npc-choose НОМЕР   ответить вариантом окна NPC (с 1, как в ui) — и на задание-сообщение без NPC рядом
          act revive-town        встать в ближайшем городе после смерти, как кнопкой «Ближний город» окна смерти
          act revive-accept      принять воскрешение, как кнопкой «Принять» окна смерти (воскрешают — в snapshot «воскрешают: да»)
          act quest-return НОМЕР [НАГРАДА]  сдать задание NPC, с которым начат разговор (после npc-hello); номер — из quests,
                                награда на выбор — с 1, как в окне (по умолчанию первая)
          act npc-learn НОМЕР     выучить скилл у NPC, с которым начат разговор (после npc-hello); учебник сервер берёт из сумки
          act skills-open         открыть окно «Умения», как клавишей (только закрытое: открытое та же функция прячет)
          act skills-close        закрыть окно «Умения» (как «Отмена»): открытое окно мешает разговору с NPC
          act learn НОМЕР         выучить скилл без NPC (Comeback: окно NPC закрыто, окно «Умения» открыто — act skills-open);
                                подтверждение — скилл (и пассивный) появился или вырос уровень
          act npc-teleport СТРОКА телепорт у мастера, с которым начат разговор (после npc-hello); строка — из snapshot («телепорт:»)
          act rune ТОЧКА        телепорт руной переноса из сумки в точку (номер точки — из snapshot, «телепорт:» у мастера)
          act npc-hatch ЯЧЕЙКА    вывести питомца из яйца в ячейке сумки у NPC, с которым начат разговор (после npc-hello)
          act whisper НИК ТЕКСТ [wid=WID]  написать в личку, как «/Ник текст» в чате (WID получателя — если известен)
          act quest-check         «Доступные» как в окне: задания по уровню перса и проверка игры «можно взять» (0 — можно)
          act quest-check all [файл]  проверка игры по всем заданиям: сколько с каким кодом; файл — «номер<TAB>код»
          act quest-take НОМЕР    взять задание у NPC, с которым начат разговор (после npc-hello)
          act bank              открыть банк, как кнопкой в сумке (смотреть в игре)
          act shop-open         открыть лавку (торговля и ремонт), как кнопкой в сумке (смотреть в игре)
          act deal-buy ИМЯ TID [ЧИСЛО]   купить у торговца рядом, как агент: «привет», покупка, закрыть окно NPC
          act deal-sell ИМЯ ЯЧ[xЧИСЛО]... продать торговцу рядом, как агент
          act deal-upgrade ИМЯ [--buy] [--max ЦЕНА]  что из лавки лучше надетого; --buy — купить и надеть
          act buy TID [ЧИСЛО]   купить у ближайшего торговца с этим товаром (Probe shop), после act npc-hello
          act make РЕЦЕПТ [ЧИСЛО] [--service 0xC]   изготовить у NPC (камни у алхимика, рецепт — из prepared-quests.jsonc),
                                после act npc-hello; --service — номер услуги, пока packets.makeItemService в профиле пуст
          act sell ЯЧ[xЧИСЛО] ...  продать одним пакетом: ячейка — вся стопка, 28x1 — часть (лавка открыта: act shop-open)
          act repair-all        починить всё, как кнопкой «Починить все» (лавка открыта: act shop-open)
          act shop-close        закрыть лавку, как крестиком (смотреть в игре: лавка и сумка спрятались)
          act bag-split ЯЧ ПУСТАЯ_ЯЧ ЧИСЛО   отделить часть стопки в сумке в пустую ячейку
          act bag-merge [--check]  слить в сумке стопки одного предмета, сколько влезет в стопку; --check — только показать
          act bank-put ЯЧ_СУМКИ ЯЧ_БАНКА [ЧИСЛО]   положить стопку из сумки в пустую ячейку банка или доложить (ЧИСЛО штук,
                                по умолчанию сколько влезет) на стопку того же предмета (банк открыт)
          act bank-take ЯЧ_БАНКА ЯЧ_СУМКИ  взять стопку из банка в пустую ячейку сумки (банк открыт)
          act attack            обычная атака текущей цели
          act skill [id]        скилл пакетом по текущей цели (по умолчанию атакующий)
          act skill ID --on НИК скилл пакетом по участнику пати или себе (часть ника): лечение, воскрешение трупа
          act skill-approach [id]  скилл «как кнопкой»: подойти и скастовать
          act skill-self [id]   скилл пакетом без цели (по умолчанию воскрешение пета, без проверки «пет мёртв»)
          act potion-hp / potion-mp   выпить самую слабую подходящую банку
          act pet-food          покормить пета (если сыт — отказ, это нормально)
          act pet-summon [клетка]  призвать пета (по умолчанию 1)
          act pet-heal          вылечить призванного пета
          act pet-revive [клетка]  воскресить мёртвого пета
          act pet-attack [WID]  приказать пету атаковать цель; с WID (hex, как в snapshot) — этого моба, а не цель
          act pet-skill [номер]  скилл призванного пета (без номера — первый); атака и проклятие — на цель перса, бафф — на пета
          act pickup            подобрать ближайший предмет «как мышкой»
          act cancel            прервать каст или копание (как Esc)
          act gather            собрать ближайший ресурс (до 50 м) «как мышкой»; для руды нужна кирка в сумке
          act move <dx> <dy>    отойти напрямик на dx, dy метров (как клик по земле)
          act move-mob [имя]    дойти напрямик до ближайшего живого моба (в названии которого есть «имя»)
          act npc-go [имя]      подойти к NPC и заговорить, как вторым кликом по нему (ведёт игра)
          act move-npc [имя]    дойти до NPC в цели или до ближайшего NPC, в имени которого есть «имя» (Банкир)
          act move-to <x> <y>   дойти напрямик до точки в координатах карты игры (как в углу экрана), не дальше 1000 м
          act fly               взлететь (на земле) или сесть (в воздухе) — как кнопкой «Полёт»
          act fly-to <dx> <dy> <dh>  в воздухе (в воде — плыть): на dx, dy метров в сторону и dh вверх (минус — вниз, нырнуть), не дальше 100 м
        """;

    // Опыт: откроет ли «привет» окно NPC с этой дальности, стоя / сразу после «стоять» / на бегу, и через сколько мс
    private static int HelloTest(WorldReader reader, GameCaller caller, string[] args)
    {
        var w = reader.Read();
        if (FindNpc(args, w, out var problem) is not { } npc)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }
        if (w.NpcDialogOpen == true)
        {
            Console.WriteLine("❌ окно NPC уже открыто — сначала act npc-back");
            return 2;
        }

        var at = Array.IndexOf(args, "--run");
        var run = at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var ms) ? ms : 0;
        if (run > 0)
        {
            Console.WriteLine($"Бегу к NPC {run} мс: {caller.MoveTo(npc.Position).Details}");
            Thread.Sleep(run);
            w = reader.Read();
        }

        string Where(WorldState s) => $"по прямой {s.Host.Position.DistanceTo(npc.Position):0.00} м, по карте "
            + $"{s.Host.Position.HorizontalDistanceTo(npc.Position):0.00} м, выше NPC на {s.Host.Position.Height - npc.Position.Height:0.0} м";
        Console.WriteLine($"{npc.Name}: {Where(w)}, тело r {(npc.Body is { } b ? $"{b.Radius:0.00} м" : "?")}");

        var watch = Stopwatch.StartNew();
        if (args.Contains("--stop"))
            Console.WriteLine($"Стоять: {caller.MoveTo(w.Host.Position).Details}");
        Console.WriteLine($"Привет: {caller.NpcHello(npc.Wid).Details} ({watch.ElapsedMilliseconds} мс)");
        while (watch.Elapsed < TimeSpan.FromSeconds(3))
        {
            Thread.Sleep(50);
            var now = reader.Read();
            if (now.NpcDialogOpen == true)
            {
                Console.WriteLine($"✅ окно открылось через {watch.ElapsedMilliseconds} мс; {Where(now)}");
                return 0;
            }
            w = now;
        }

        Console.WriteLine($"❌ окно не открылось за 3 с; {Where(w)}");
        return 4;
    }

    // Опыт: проходит ли каст бафа отсюда (воздух, вода, на ходу, сразу после «стоять») и через сколько мс виден значок
    private static int BuffTest(WorldReader reader, GameCaller caller, string[] args)
    {
        var w = reader.Read();
        string? After(string key, int n = 1) => Array.IndexOf(args, key) is var at and >= 0 && at + n < args.Length ? args[at + n] : null;
        float Number(string? text) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0;
        if (args.Length == 0 || !int.TryParse(args[0], out var skill) || w.Skill(skill) is not { } known)
        {
            Console.WriteLine("❌ нужно: act buff-test СКИЛЛ — выученный");
            return 2;
        }
        var nick = After("--on");
        var mate = nick is null ? null : w.Party.Members.FirstOrDefault(m => m.Name.Equals(nick, StringComparison.OrdinalIgnoreCase));
        if (nick is not null && mate is null)
        {
            Console.WriteLine($"❌ в пати нет «{nick}»");
            return 2;
        }

        // Движение — в среде перса: в воздухе лететь, в воде плыть, на земле бежать
        CallResult Move(WorldState s, Position to) => s.Host.Flying == true || s.Host.InWater == true ? caller.FlyTo(to) : caller.MoveTo(to);
        string Where(WorldState s) => $"{(s.Host.Flying == true ? "в воздухе" : s.Host.InWater == true ? "в воде" : "на земле")} {s.Host.Position}";
        Dictionary<string, IReadOnlyList<int>?> Icons(WorldState s) => s.Party.Members.Where(m => m.Wid != s.Host.Wid)
            .ToDictionary(m => m.Name, m => s.Players.FirstOrDefault(p => p.Wid == m.Wid)?.Buffs).Concat([new("я", s.MyBuffs)]).ToDictionary(p => p.Key, p => p.Value);

        Console.WriteLine($"{known.Name}: {Where(w)}, MP {w.Host.Mp}, перезарядка {known.CooldownLeftMs} мс");
        if (After("--run", 4) is { } run)
        {
            var p = w.Host.Position;
            Console.WriteLine($"Двигаюсь {run} мс: {Move(w, new Position(p.X + Number(After("--run")), p.Height + Number(After("--run", 3)), p.Y + Number(After("--run", 2)))).Details}");
            Thread.Sleep((int)Number(run));
            w = reader.Read();
            if (After("--pause") is { } pause)
            {
                Console.WriteLine($"Стоять: {Move(w, w.Host.Position).Details}, жду {pause} мс");
                Thread.Sleep((int)Number(pause));
            }
            w = reader.Read();
        }

        var icons = Icons(w);
        var watch = Stopwatch.StartNew();
        Console.WriteLine($"Каст из {Where(w)}: {caller.CastSkill(skill, mate?.Wid ?? 0).Details}");
        var from = w.Host.Position;
        var (casting, cooling, mp) = (w.Host.IsCasting, false, w.Host.Mp);
        var state = "";
        while (watch.Elapsed < TimeSpan.FromSeconds(7))
        {
            Thread.Sleep(50);
            var s = reader.Read();
            var ms = watch.ElapsedMilliseconds;
            if ($"мана {s.Host.Mp}, кастуется {s.Host.CastingSkillId?.ToString() ?? "?"}, состояние {s.Host.Status}" is var seen && seen != state)
                Console.WriteLine($"  {ms,5} мс  {state = seen}");
            if (s.Host.IsCasting != casting)
                Console.WriteLine($"  {ms,5} мс  каст {((casting = s.Host.IsCasting) ? "начался" : "кончился")}, сдвиг {s.Host.Position.DistanceTo(from):0.0} м");
            if (!cooling && s.Skill(skill) is { IsReady: false })
                Console.WriteLine($"  {ms,5} мс  {((cooling = true) ? "пошла перезарядка" : "")}, MP {mp} → {s.Host.Mp}");
            var now = Icons(s);
            foreach (var pair in now.Where(n => icons.TryGetValue(n.Key, out var was) && !(was ?? []).SequenceEqual(n.Value ?? [])))
                Console.WriteLine($"  {ms,5} мс  значки {pair.Key}: {string.Join(",", icons[pair.Key] ?? [])} → {(pair.Value is null ? "не вижу" : string.Join(",", pair.Value))}");
            icons = now;
            w = s;
        }
        Console.WriteLine($"{(cooling ? "✅ каст прошёл" : "❌ каст не прошёл")}; {Where(w)}, MP {w.Host.Mp}");
        return cooling ? 0 : 4;
    }

    // Опыт: пакет серверу байтами, одной строкой hex (act packet 0600…): подбор 06, копание 36, бросить деньги 14 — без подхода игры
    private static int Packet(GameCaller caller, string[] args)
    {
        var hex = args.FirstOrDefault()?.Replace("-", "") ?? "";
        if (hex.Length < 4 || hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit))
        {
            Console.WriteLine("❌ нужно: act packet HEX (команда 2 байта, дальше данные; little-endian)");
            return 2;
        }

        var packet = Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(2 * i, 2), 16)).ToArray();
        var result = caller.SendRawPacket(packet);
        Console.WriteLine($"{(result.Ok ? "✅" : "❌")} {packet.Length} байт: {result.Details}");
        return result.Ok ? 0 : 4;
    }

    // Проверка игры по всем записям заданий (и подзаданиям): сколько с каким кодом; файл — «номер<TAB>код» для разбора скриптом
    private static int QuestCheckAll(WorldReader reader, GameCaller caller, string[] rest)
    {
        var ids = reader.QuestTemplates().Select(t => t.Id).Distinct().ToList();
        var result = caller.QuestChecks(ids);
        if (!result.Ok || result.Values is not { } codes)
        {
            Console.WriteLine($"❌ проверка: {result.Details}");
            return 3;
        }
        Console.WriteLine($"Заданий: {ids.Count}");
        foreach (var g in codes.GroupBy(c => c).OrderBy(g => g.Key))
            Console.WriteLine($"  код {g.Key} — {QuestRefusals.Text(g.Key) ?? "можно взять"}: {g.Count()}");
        if (rest.SkipWhile(a => a != "all").Skip(1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).FirstOrDefault() is { } path)
            System.IO.File.WriteAllLines(path, ids.Select((id, i) => $"{id}\t{codes[i]}"));
        return 0;
    }

    // «Доступные» как строит окно: кандидаты по уровню → проверка игры одним вызовом; печать — что можно взять и сколько с какой причиной нет
    private static int QuestCheck(WorldReader reader, WorldState world, GameCaller caller)
    {
        var candidates = reader.ReadQuestCandidates(world.Host.Level);
        if (candidates is null)
        {
            Console.WriteLine("❌ задания в профиле не найдены (quests.all, minLevel, maxLevel)");
            return 2;
        }

        var watch = Stopwatch.StartNew();
        var result = caller.QuestChecks(candidates.Select(q => q.Id).ToList());
        if (!result.Ok || result.Values is not { } codes)
        {
            Console.WriteLine($"❌ проверка: {result.Details}");
            return 3;
        }

        Console.WriteLine($"Уровень {world.Host.Level}: по уровню подходит {candidates.Count}, проверка игры — {watch.ElapsedMilliseconds} мс");
        Console.WriteLine("Можно взять:");
        for (var i = 0; i < candidates.Count; i++)
            if (codes[i] == 0)
                Console.WriteLine($"  {candidates[i].Id} «{candidates[i].Name}» — цель: {QuestGoals.Text(candidates[i].Goal)}, даёт: NPC {candidates[i].GiverNpc}"
                                  + (candidates[i].Options.Count > 0 ? $", NPC выдаёт одно из: {string.Join(", ", candidates[i].Options.Select(o => $"{o.Id} «{o.Name}»"))}" : ""));
        Console.WriteLine("Нельзя — сколько с каким кодом: " + string.Join(", ",
            codes.Where(c => c != 0).GroupBy(c => c).OrderBy(g => g.Key).Select(g => $"{g.Key} ({QuestRefusals.Text(g.Key)}) ×{g.Count()}")));
        return 0;
    }

    // Личка: один вызов; дошло ли — видно только у получателя
    private static int Whisper(GameCaller caller, string[] args)
    {
        // «--server id» и прочие ключи — не текст
        var words = args.TakeWhile(a => a != "--server").Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        var wid = 0u;
        if (words.FirstOrDefault(w => w.StartsWith("wid=", StringComparison.OrdinalIgnoreCase)) is { } w)
        {
            words.Remove(w);
            wid = Convert.ToUInt32(w.Substring(4), w.Substring(4).StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 : 10);
        }

        if (words.Count < 2)
        {
            Console.WriteLine("❌ нужно: act whisper НИК ТЕКСТ [wid=WID]");
            return 2;
        }

        var nick = words[0];
        var text = string.Join(" ", words.Skip(1));
        Console.WriteLine($"Кому: «{nick}» ({string.Join(" ", nick.Select(c => $"U+{(int)c:X4}"))}){(wid != 0 ? $", WID 0x{wid:X8}" : "")}");
        Console.WriteLine($"Текст: «{text}»");
        var result = caller.PrivateChat(nick, text, wid);
        if (!result.Ok)
        {
            Console.WriteLine($"❌ вызов: {result.Details}");
            return 3;
        }

        // Строку «Вы говорите с Ник: …» у себя пишет окно чата, а не эта функция — проверять у получателя
        Console.WriteLine("✅ отправлено. У отправителя в чате строки не будет — смотреть у получателя: Probe chat («Ник шепчет: текст»)");
        return 0;
    }

    public static int Act(ServerProfile profile, string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(Usage);
            return 1;
        }

        var name = args[0];
        var rest = args.Skip(1).ToArray();
        using var game = Program.OpenClient(rest, GameProcessRights.Execute);
        // PID клиента — не аргумент действия (иначе «act sell 24 PID» продаёт PID штук)
        rest = rest.Where(a => a != game.Pid.ToString(CultureInfo.InvariantCulture)).ToArray();
        var data = profile.Data;
        var roots = GameRoots.Find(game, game.MainModuleBase, data);
        // Тип скилла (на кого жать скилл пета) — из описаний скиллов в памяти клиента; читаем, только когда нужен
        var icons = name == "pet-skill" ? SkillIcons.Load(game, data, out _) : SkillIcons.Empty;
        var reader = new WorldReader(game, roots, data, skillKind: icons.KindOf);
        reader.Requests.PartyInvites = true; // act party-accept смотрит приглашения

        // Вызовы — в главном потоке игры через её окно; --thread — по-старому, отдельным потоком
        var transport = rest.Contains("--thread") ? CallTransport.Thread : CallTransport.Window;
        using var calls = GameCalls.Open(game, roots, data, transport, out var callsProblem);
        if (calls is null)
        {
            Console.WriteLine($"❌ вызовы не подключились: {callsProblem}");
            return 3;
        }
        // Probe — инструмент разработки, в релиз не входит: задания любые и в публичной сборке
        calls.Caller.Quests = Notes.Core.Brain.Quests.QuestGate.Open;
        // Номер услуги «изготовить» для пробы, пока в профиле пусто
        if (rest.SkipWhile(a => a != "--service").Skip(1).FirstOrDefault() is { } service)
            calls.Caller.MakeItemService = service.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? Convert.ToUInt32(service.Substring(2), 16) : uint.Parse(service, CultureInfo.InvariantCulture);

        Console.WriteLine(transport == CallTransport.Thread ? "Вызовы: отдельным потоком (--thread)" : "Вызовы: в главном потоке игры (через окно)");
        var log = new Logger { MinLevel = LogLevel.Debug }.AddSink(new ConsoleSink()).For("act");
        var runner = new ActionRunner(new GameControl(calls.Caller), log);

        var world = reader.Read();
        if (name == "quest-check")
            return rest.Contains("all") ? QuestCheckAll(reader, calls.Caller, rest) : QuestCheck(reader, world, calls.Caller);
        if (name == "whisper")
            return Whisper(calls.Caller, rest);
        if (name == "hello-test")
            return HelloTest(reader, calls.Caller, rest);
        if (name == "buff-test")
            return BuffTest(reader, calls.Caller, rest);
        if (name == "packet")
            return Packet(calls.Caller, rest);
        if (name == "bag-merge")
            return BagMerge(reader, runner, world, rest.Contains("--check"));
        if (name.StartsWith("deal-", StringComparison.Ordinal))
            return Deal(name, rest, game, roots, data, reader, runner);

        // Справочник вещей — для продажи: ценное не продаётся
        var catalog = new Lazy<GearCatalog>(() => GearCatalog.FromGame(new ShopReader(game, roots, data), Path.GetDirectoryName(game.MainModulePath)!, data.GameFiles));
        var action = Build(name, rest, world, data, reader, catalog, out var problem);
        if (action is null)
        {
            Console.WriteLine($"❌ {problem}");
            return 2;
        }

        Console.WriteLine($"Действие: {action.Name}");
        var submit = runner.Submit(new ActionOwner("probe"), action, world);
        if (!submit.Sent)
        {
            Console.WriteLine($"❌ не отправлено: {submit.Outcome?.Details}");
            return 3;
        }

        var watch = Stopwatch.StartNew();
        var seen = Seen(action, world);
        Console.WriteLine($"  {0.0,5:0.0} с  {seen}");
        while (watch.Elapsed < action.Timeout + TimeSpan.FromSeconds(1))
        {
            Thread.Sleep(200);
            var now = reader.Read();
            if (Seen(action, now) is var next && next != seen)
                Console.WriteLine($"  {watch.Elapsed.TotalSeconds,5:0.0} с  {seen = next}");

            var outcome = runner.Update(now).FirstOrDefault();
            if (outcome is null)
                continue;

            var ok = outcome.Status == ActionStatus.Confirmed;
            Console.WriteLine($"{(ok ? "✅" : "❌")} {outcome}");
            return ok ? 0 : 4;
        }

        Console.WriteLine("❌ нет ответа");
        return 4;
    }

    // Сделка с торговцем тем же путём, что у агента (ShopDeal): act deal-buy ИМЯ TID [ЧИСЛО], act deal-sell ИМЯ ЯЧ[xЧИСЛО]...,
    // act deal-upgrade ИМЯ [--buy] [--max ЦЕНА]
    private static int Deal(string name, string[] args, GameProcess game, GameRoots roots, ProfileData data, WorldReader reader, ActionRunner runner)
    {
        AgentResult Run(GameAction action)
        {
            var submit = runner.Submit(new ActionOwner("probe"), action, reader.Read());
            if (!submit.Sent)
                return new AgentResult(false, $"не отправлено: {submit.Outcome?.Details ?? submit.Busy}");
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < action.Timeout + TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(200);
                if (runner.Update(reader.Read()).FirstOrDefault() is { } outcome)
                    return new AgentResult(outcome.Status == ActionStatus.Confirmed, outcome.ToString());
            }
            return new AgentResult(false, $"{action.Name}: нет ответа");
        }

        var who = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal) && !char.IsDigit(a[0])) ?? "";
        var world = reader.Read();
        var npc = world.Npcs.Where(n => n.Shop is { Count: > 0 } && n.Name.IndexOf(who, StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderBy(n => n.Offset.Horizontal).FirstOrDefault();
        if (npc is null)
        {
            Console.WriteLine($"❌ рядом нет торговца «{who}»");
            return 2;
        }

        var shops = new ShopReader(game, roots, data);
        var deal = new ShopDeal(Run, reader.Read, shops, GearCatalog.FromGame(shops, Path.GetDirectoryName(game.MainModulePath)!, data.GameFiles));
        var numbers = args.Where(a => a.Length > 0 && char.IsDigit(a[0])).ToList();
        ShopDealResult result;
        switch (name)
        {
            case "deal-buy" when numbers.Count > 0 && uint.TryParse(numbers[0], out var tid):
                result = deal.Buy(npc, tid, numbers.Count > 1 && int.TryParse(numbers[1], out var n) ? n : 1);
                break;
            case "deal-sell":
                if (BuildSell(numbers.ToArray(), world, _ => null, out var problem) is not NpcSellAction sell)
                {
                    Console.WriteLine($"❌ {problem}");
                    return 2;
                }
                result = deal.Sell(npc, sell.Items);
                break;
            case "deal-upgrade":
                var max = Array.IndexOf(args, "--max") is var at and >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var m) ? m : (int?)null;
                foreach (var o in deal.Offers(npc, world).Where(o => o.CannotWear is null))
                    Console.WriteLine($"  {(o.Better ? "ЛУЧШЕ" : "не лучше")}: {o.Good.Name} (tid {o.Good.Tid}, {o.Good.Price}) — {o.Score}; {o.Why}");
                result = deal.Upgrade(npc, args.Contains("--buy"), max);
                break;
            default:
                Console.WriteLine("❌ нужно: act deal-buy ИМЯ TID [ЧИСЛО] | act deal-sell ИМЯ ЯЧ[xЧИСЛО]... | act deal-upgrade ИМЯ [--buy] [--max ЦЕНА]");
                return 2;
        }

        foreach (var step in result.Steps)
            Console.WriteLine($"    {step}");
        Console.WriteLine($"{(result.Ok ? "✅" : "❌")} {result.Text}");
        return result.Ok ? 0 : 4;
    }

    private static string ItemText(InventoryItem i) => $"{i.Name ?? "?"} (tid {i.Tid})";

    // Слить стопки: по одному переносу, после каждого — сумка заново (ячейки и числа берутся из свежего снимка)
    private static int BagMerge(WorldReader reader, ActionRunner runner, WorldState world, bool checkOnly)
    {
        var unknown = world.Inventory.Where(i => i.MaxCount == 0).GroupBy(i => i.Tid).Where(g => g.Count() > 1).ToList();
        foreach (var g in unknown)
            Console.WriteLine($"  ? {ItemText(g.First())}: в ячейках {string.Join(", ", g.Select(i => i.Slot))} — максимум стопки неизвестен, не трогаю");

        var plan = BagStacks.Plan(world.Inventory);
        if (plan.Count == 0)
        {
            Console.WriteLine($"Сливать нечего (занято {world.Inventory.Count} ячеек)");
            return 0;
        }

        Console.WriteLine($"План: {plan.Count} перенос(ов), занято {world.Inventory.Count} ячеек");
        foreach (var m in plan)
            Console.WriteLine($"  {ItemText(m.From)}, в стопке до {m.To.MaxCount}: {m.Count} шт. из ячейки {m.From.Slot} (×{m.From.Count}) → ячейка {m.To.Slot} (×{m.To.Count})");
        if (checkOnly)
            return 0;

        var done = 0;
        for (var step = 0; step < plan.Count + 5 && BagStacks.Next(world.Inventory) is { } merge; step++)
        {
            var action = new MergeStackAction(merge);
            Console.WriteLine($"Действие: {action.Name}");
            var submit = runner.Submit(new ActionOwner("probe"), action, world);
            if (!submit.Sent)
            {
                Console.WriteLine($"❌ не отправлено: {submit.Outcome?.Details}");
                return 3;
            }

            var watch = Stopwatch.StartNew();
            ActionOutcome? outcome = null;
            while (outcome is null && watch.Elapsed < action.Timeout + TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(200);
                world = reader.Read();
                outcome = runner.Update(world).FirstOrDefault();
            }

            if (outcome is not { Status: ActionStatus.Confirmed })
            {
                Console.WriteLine($"❌ {(outcome is null ? "нет ответа" : outcome.ToString())}");
                return 4;
            }

            done++;
            Console.WriteLine($"  ✅ за {watch.ElapsedMilliseconds} мс");
            Thread.Sleep(300);
            world = reader.Read();
        }

        Console.WriteLine($"Готово: {done} перенос(ов), занято {world.Inventory.Count} ячеек");
        return 0;
    }

    // Что видно по ходу действия — печатается при каждой перемене: каст; у воскрешения ещё скилл и пет в клетке
    private static string PartyText(WorldState w)
    {
        var p = w.Party;
        var loot = p.FreeLoot switch { true => "свободный", false => "случайный", null => "?" };
        return (p.InParty ? $"в пати {p.Members.Count} чел., лидер 0x{p.LeaderWid:X8}, лут {loot}" : "не в пати")
            + (p.Invites.Count > 0 ? "; приглашения: " + string.Join(", ", p.Invites.Select(i => $"от 0x{i.LeaderWid:X8} №{i.Id} {i.Age.TotalSeconds:0.0} с")) : "");
    }

    private static string Seen(GameAction action, WorldState w)
    {
        var host = w.Host;
        if (action.Slot == ActionSlot.Party)
            return PartyText(w);
        var cast = $"каст {(host.IsCasting ? "да" : "нет")}{(host.CastingSkillId is int id and not 0 ? $" ({id})" : "")}";
        if (action is not RevivePetAction revive)
            return cast;

        var skill = w.Skill(revive.CastsSkill) switch
        {
            null => "не изучен",
            { IsReady: true } => "готов",
            var s => $"перезарядка из {s.CooldownFullMs / 1000.0:0.#} с",
        };
        var pet = w.Pet?.InCage(revive.Cage) is { } p ? $"HP {p.HpRatio * 100:0.#} %" : "нет";
        return $"{cast}; скилл {skill}; пет в клетке {revive.Cage}: {pet}{(w.Pet is { IsSummoned: true } ? ", призван" : "")}";
    }

    // Номера ячеек: первые числа до 1000 (PID клиента, если указан, больше)
    // act sell 25 26 28x1: ячейка — вся стопка, ЯЧЕЙКАxЧИСЛО — часть; всё одним пакетом
    // keep — почему вещь продавать нельзя (ценная): действие такую не пошлёт
    private static GameAction? BuildSell(string[] args, WorldState w, Func<InventoryItem, string?> keep, out string problem)
    {
        problem = "нужно: act sell ЯЧЕЙКА[xЧИСЛО] ... (например act sell 25 26 28x1)";
        var items = new List<(InventoryItem Item, int Count)>();
        foreach (var arg in args.Where(a => a.Length > 0 && char.IsDigit(a[0])))
        {
            var parts = arg.Split('x', 'х');
            if (!int.TryParse(parts[0], out var slot) || parts.Length > 2)
                return null;

            var item = w.Inventory.FirstOrDefault(i => i.Slot == slot);
            problem = $"в ячейке сумки {slot} ничего нет";
            if (item is null)
                return null;

            var count = item.Count;
            problem = $"в ячейке {slot} только {item.Count} шт.";
            if (parts.Length == 2 && (!int.TryParse(parts[1], out count) || count <= 0 || count > item.Count))
                return null;

            problem = $"ячейка {slot} указана дважды";
            if (items.Any(i => i.Item.Slot == slot))
                return null;

            items.Add((item, count));
            Console.WriteLine($"Продать: сумка {slot} — {item.Name ?? "?"} (tid {item.Tid}), {count} из {item.Count}, цена за штуку {item.Price}");
        }

        problem = "нужно: act sell ЯЧЕЙКА[xЧИСЛО] ... (например act sell 25 26 28x1)";
        return items.Count == 0 ? null : new NpcSellAction(items, keep);
    }

    // act buy TID [ЧИСЛО]: товар ближайшего торговца с этим tid (место — из его лавки); разговор начат (npc-hello)
    private static GameAction? BuildBuy(string[] args, WorldState w, out string problem)
    {
        problem = "нужно: act buy TID [ЧИСЛО] (tid — из Probe shop; сначала act npc-hello у торговца)";
        var numbers = args.Select(a => uint.TryParse(a, out var n) ? n : 0).Where(n => n > 0).ToList();
        if (numbers.Count == 0)
            return null;
        var tid = numbers[0];
        var count = numbers.Count > 1 ? (int)numbers[1] : 1;
        var seller = w.Npcs.Where(n => n.Shop?.Any(g => g.Tid == tid) == true).OrderBy(n => n.Offset.Horizontal).FirstOrDefault();
        problem = $"рядом нет торговца с tid {tid}";
        if (seller is null)
            return null;
        var good = seller.Shop!.First(g => g.Tid == tid);
        Console.WriteLine($"Купить: {count} × {good.Name ?? "?"} (tid {tid}) у {seller.Name} ({seller.Offset.Horizontal:0.0} м), вкладка {good.Page}" +
                          $" «{good.PageTitle}», место {good.Slot} → в пакете {good.Index}; деньги {w.Host.Money}");
        return new NpcBuyAction([(tid, good.Index, count)], $"{count} × {good.Name ?? tid.ToString()}");
    }

    // act make РЕЦЕПТ [ЧИСЛО]: рецепт камня из каталога подготовленных квестов (что выйдет — по цепочке); разговор начат (npc-hello)
    private static GameAction? BuildMake(string[] args, WorldState w, ProfileData data, out string problem)
    {
        problem = "нужно: act make РЕЦЕПТ [ЧИСЛО] [--service 0xC] (рецепт — из prepared-quests.jsonc; сначала act npc-hello у алхимика)";
        var numbers = args.TakeWhile(a => a != "--service").Select(a => int.TryParse(a, out var n) ? n : 0).Where(n => n > 0).ToList();
        if (numbers.Count == 0)
            return null;
        var (recipe, count) = (numbers[0], numbers.Count > 1 ? numbers[1] : 1);
        var chain = Notes.Core.Brain.Quests.PreparedQuests.Embedded.For(data.Id).Select(q => q.Craft).OfType<Notes.Core.Brain.Quests.StoneCraft>()
            .SelectMany(c => c.Chains).FirstOrDefault(c => c.Recipes.Contains(recipe));
        problem = $"рецепта {recipe} нет в каталоге подготовленных квестов сервера {data.Id}";
        if (chain is null)
            return null;
        var at = chain.Recipes.ToList().IndexOf(recipe);
        var (from, made) = (chain.Tids[at], chain.Tids[at + 1]);
        int Have(uint tid) => w.Inventory.Where(i => i.Tid == tid).Sum(i => i.Count);
        Console.WriteLine($"Изготовить: рецепт {recipe} ×{count}: из tid {from} (в сумке {Have(from)}) → tid {made} (в сумке {Have(made)}); " +
                          $"свободных ячеек {w.InventorySlots - w.Inventory.Count}, деньги {w.Host.Money}");
        return new NpcMakeItemAction(recipe, count, made);
    }

    private static GameAction? BuildBank(bool put, string[] args, WorldState w, WorldReader reader, out string problem)
    {
        problem = "";
        var n = args.Select(a => int.TryParse(a, out var v) && v is >= 0 and < 1000 ? v : (int?)null).Where(v => v is not null).Select(v => v!.Value).ToList();
        if (n.Count < 2)
        {
            problem = put ? "нужно: act bank-put ЯЧЕЙКА_СУМКИ ЯЧЕЙКА_БАНКА" : "нужно: act bank-take ЯЧЕЙКА_БАНКА ЯЧЕЙКА_СУМКИ";
            return null;
        }

        var bank = reader.ReadBank(out var bankSlots);
        if (bank is null)
        {
            problem = "в профиле нет банка";
            return null;
        }

        var bankSlot = put ? n[1] : n[0];
        if (bankSlot >= bankSlots)
        {
            problem = $"в банке только {bankSlots} ячеек (банк открыт? act bank)";
            return null;
        }

        if (put)
        {
            var item = w.Inventory.FirstOrDefault(i => i.Slot == n[0]);
            problem = $"в ячейке сумки {n[0]} ничего нет";
            if (item is null)
                return null;

            // В занятую ячейку — только на стопку того же предмета (докладывание); чужой предмет — был бы обмен
            var target = bank.FirstOrDefault(i => i.Slot == n[1]);
            problem = $"в ячейке банка {n[1]} другой предмет — в неё нельзя положить (это был бы обмен)";
            if (target is not null && target.Tid != item.Tid)
                return null;

            if (target is null)
            {
                Console.WriteLine($"Положить: сумка {n[0]} (tid {item.Tid} ×{item.Count}) → банк {n[1]}");
                return new BankPutAction(item, n[1]);
            }

            // Докладывание: сколько влезет в стопку банка (предел стопки — у предмета)
            var room = target.MaxCount - target.Count;
            problem = $"стопка в ячейке банка {n[1]} полная (×{target.Count} из {target.MaxCount})";
            if (room <= 0)
                return null;

            // Третье число — сколько доложить (по умолчанию — сколько влезет)
            var count = Math.Min(n.Count > 2 && n[2] > 0 ? n[2] : item.Count, Math.Min(item.Count, room));
            Console.WriteLine($"Доложить: сумка {n[0]} (tid {item.Tid} ×{item.Count}) → {count} шт. на стопку банка {n[1]} "
                              + $"×{target.Count} из {target.MaxCount}");
            return new BankMergeAction(item, n[1], count);
        }

        var stored = bank.FirstOrDefault(i => i.Slot == n[0]);
        problem = $"в ячейке банка {n[0]} ничего нет (банк открыт? act bank)";
        if (stored is null)
            return null;

        Console.WriteLine($"Взять: банк {n[0]} (tid {stored.Tid} ×{stored.Count}) → сумка {n[1]}");
        return new BankTakeAction(stored.Tid, n[0], n[1]);
    }

    /// <summary>За сколько метров до NPC остановиться: рядом, но не вплотную.</summary>
    private const float NpcStop = 2.5f;

    /// <summary>NPC для действия: ближайший, в имени которого есть слово из аргументов, а без слова — тот, что в цели.</summary>
    /// <summary>Слово — аргумент, который не PID, не ключ и не значение ключа (--server comeback146): часть имени NPC или моба.</summary>
    private static string? Word(string[] args) =>
        args.Where((a, i) => !a.StartsWith("--") && !uint.TryParse(a, out _) && (i == 0 || !args[i - 1].StartsWith("--"))).FirstOrDefault();

    private static NpcInfo? FindNpc(string[] args, WorldState w, out string problem)
    {
        var word = Word(args);
        if (word is null)
        {
            problem = "возьмите NPC в цель или напишите часть его имени";
            return w.Target is { Kind: NpcKind.Npc } target ? target : null;
        }

        problem = $"рядом нет NPC «{word}»";
        return w.Npcs.Where(n => n.Kind == NpcKind.Npc && n.Name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderBy(n => n.Offset.Horizontal).FirstOrDefault();
    }

    private static GameAction? Build(string name, string[] args, WorldState w, ProfileData data, WorldReader reader, Lazy<GearCatalog> catalog,
        out string problem)
    {
        problem = "";
        var number = args.Select(a => int.TryParse(a, out var n) ? n : (int?)null).FirstOrDefault(n => n is not null);
        var skills = data.Skills;
        var nearestItem = w.GroundItems.Where(i => i.Kind != GroundItemKind.Resource).OrderBy(i => i.Offset.Direct).FirstOrDefault();

        switch (name)
        {
            case "target":
                var mobWord = Word(args);
                var mob = w.Mobs.Where(m => !m.IsDead && (mobWord is null || m.Name.IndexOf(mobWord, StringComparison.OrdinalIgnoreCase) >= 0))
                    .OrderBy(m => m.Offset.Horizontal).FirstOrDefault();
                problem = mobWord is null ? "рядом нет живых мобов" : $"рядом нет живых мобов «{mobWord}»";
                return mob is null ? null : new SelectTargetAction(mob);

            case "bag-split":
                var sp = args.Select(a => int.TryParse(a, out var v) && v is >= 0 and < 100000 && a.Length < 5 ? v : (int?)null).Where(v => v is not null).Select(v => v!.Value).ToList();
                if (sp.Count > 3)
                    sp = sp.Skip(sp.Count - 3).ToList();
                problem = "нужно: act bag-split ЯЧЕЙКА ПУСТАЯ_ЯЧЕЙКА ЧИСЛО";
                var src = sp.Count < 3 ? null : w.Inventory.FirstOrDefault(i => i.Slot == sp[0]);
                if (src is null)
                    return null;

                return new SplitStackAction(src, sp[1], sp[2]);

            case "bank-put":
            case "bank-take":
                return BuildBank(name == "bank-put", args, w, reader, out problem);

            case "npc-hello":
                var talk = FindNpc(args, w, out problem);
                return talk is null ? null : new NpcHelloAction(talk.Wid);

            case "npc-back":
                return new NpcDialogCloseAction();

            case "npc-choose":
                problem = "нужно: act npc-choose НОМЕР (вариант окна NPC, с 1 — как в Probe ui)";
                var option = args.Select(a => int.TryParse(a, out var v) ? v : 0).FirstOrDefault(v => v > 0);
                if (option == 0)
                    return null;
                return new NpcDialogChooseAction(option - 1, w.NpcTalk?.Options.ElementAtOrDefault(option - 1));

            case "revive-town":
                return new ReviveInTownAction();

            case "revive-accept":
                return new ReviveAcceptAction();

            case "npc-bank":
                return new NpcOpenBankAction();

            case "quest-return":
                problem = "нужно: act quest-return НОМЕР_ЗАДАНИЯ [НАГРАДА] (номер — из Probe quests; награда на выбор — с 1, как в окне)";
                var returnArgs = args.Select(a => int.TryParse(a, out var v) ? v : 0).Where(v => v > 0).ToList();
                if (returnArgs.Count == 0 || returnArgs[0] >= 65536)
                    return null;
                return new NpcReturnTaskAction(returnArgs[0], returnArgs.Count > 1 && returnArgs[1] <= 8 ? returnArgs[1] - 1 : 0);

            case "quest-take":
                problem = "нужно: act quest-take НОМЕР_ЗАДАНИЯ (номер — из файла заданий клиента)";
                var take = args.Select(a => int.TryParse(a, out var v) && v > 0 && v < 65536 ? v : 0).FirstOrDefault(v => v != 0);
                return take == 0 ? null : new NpcAcceptTaskAction(take);

            case "npc-learn":
                problem = "нужно: act npc-learn НОМЕР_СКИЛЛА";
                var learn = args.Select(a => int.TryParse(a, out var v) && v > 0 ? v : 0).FirstOrDefault(v => v != 0);
                return learn == 0 ? null : new NpcLearnSkillAction(learn);

            case "skills-open":
                return new OpenSkillDialogAction();

            case "skills-close":
                return new CloseSkillDialogAction();

            case "learn":
                problem = "нужно: act learn НОМЕР_СКИЛЛА";
                var skill = args.Select(a => int.TryParse(a, out var v) && v > 0 ? v : 0).FirstOrDefault(v => v != 0);
                return skill == 0 ? null : new LearnSkillAction(skill);

            case "npc-teleport":
                problem = "нужно: act npc-teleport СТРОКА (номер из snapshot, «телепорт:» у мастера)";
                var row = args.Select(a => int.TryParse(a, out var v) && v >= 0 && v < 32 ? v : -1).FirstOrDefault(v => v >= 0);
                return args.Any(a => int.TryParse(a, out var v) && v >= 0 && v < 32) ? new NpcTeleportAction(row) : null;

            case "rune":
                problem = "нужно: act rune НОМЕР_ТОЧКИ и руна переноса в сумке (packets.teleportRunes)";
                var point = args.Select(a => int.TryParse(a, out var v) && v > 0 && v < 100000 ? v : 0).FirstOrDefault(v => v != 0);
                var rune = data.Packets.TeleportRunes.Select(t => w.Inventory.FirstOrDefault(i => i.Tid == t)).FirstOrDefault(i => i is not null);
                return point == 0 || rune is null ? null : new TeleportRuneAction(rune, point);

            case "npc-hatch":
                problem = "нужно: act npc-hatch ЯЧЕЙКА_СУМКИ — в ней яйцо питомца";
                var eggSlot = args.Select(a => int.TryParse(a, out var v) && v >= 0 ? v : -1).Where(v => v >= 0).DefaultIfEmpty(-1).First();
                var egg = w.Inventory.FirstOrDefault(i => i.Slot == eggSlot);
                if (egg is null)
                    return null;
                if (!egg.IsPetEgg)
                {
                    problem = $"в ячейке {eggSlot} не яйцо питомца (категория {egg.Category})";
                    return null;
                }

                return new NpcHatchPetAction(egg.Slot, egg.Tid);

            case "bank":
                return new OpenBankAction();

            case "shop-open":
                return new OpenShopAction();

            case "repair-all":
                return new RepairAllAction();

            case "shop-close":
                return new ShopDialogCloseAction();

            case "sell":
                return BuildSell(args, w, item => GearCompare.Keep(item, catalog.Value), out problem);

            case "buy":
                return BuildBuy(args, w, out problem);

            case "make":
                return BuildMake(args, w, data, out problem);

            case "jump":
                return new JumpAction();

            case "sit":
                return new MeditateAction(true);

            case "stand":
                return new MeditateAction(false);

            case "untarget":
                return new UnselectAction();

            case "assist":
            case "follow":
                var who = Word(args);
                problem = who is null ? $"нужно: act {name} НИК (игрок рядом)" : $"рядом нет игрока «{who}»";
                var mate = who is null ? null
                    : w.Players.Where(p => p.Name.IndexOf(who, StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(p => p.Offset.Horizontal).FirstOrDefault();
                if (mate is null)
                    return null;
                return name == "assist" ? new TeamAssistAction(mate.Wid, mate.Name) : new FollowAction(mate.Wid, mate.Name);

            case "party-invite":
                var guest = Word(args);
                problem = guest is null ? "нужно: act party-invite НИК (игрок рядом)" : $"рядом нет игрока «{guest}»";
                var invited = guest is null ? null
                    : w.Players.Where(p => p.Name.IndexOf(guest, StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(p => p.Offset.Horizontal).FirstOrDefault();
                return invited is null ? null : new PartyInviteAction(invited.Wid, invited.Name);

            case "party-accept":
                var inviter = Word(args);
                problem = "нет живого приглашения в пати (Probe party)";
                foreach (var invite in w.Party.Invites.Where(i => !i.Expired).OrderBy(i => i.Age))
                {
                    var inviterName = w.Players.FirstOrDefault(p => p.Wid == invite.LeaderWid)?.Name ?? $"0x{invite.LeaderWid:X8}";
                    if (inviter is null || inviterName.IndexOf(inviter, StringComparison.OrdinalIgnoreCase) >= 0)
                        return new PartyAcceptAction(invite.LeaderWid, invite.Id, inviterName);
                }

                return null;

            case "party-leader":
                var heir = Word(args);
                problem = heir is null ? "нужно: act party-leader НИК (член вашей пати)" : $"в пати нет «{heir}»";
                var next = heir is null ? default : PartyHp.Of(w, "").FirstOrDefault(m => m.Mate.Name.IndexOf(heir, StringComparison.OrdinalIgnoreCase) >= 0);
                return next.Mate is null ? null : new PartyLeaderAction(next.Mate.Wid, next.Mate.Name);

            case "party-leave":
                return new PartyLeaveAction();

            case "party-loot":
                var mode = Word(args)?.ToLowerInvariant();
                problem = "нужно: act party-loot free|random";
                return mode is "free" or "random" ? new PartyLootAction(mode == "free") : null;

            case "select-player":
                // Член пати или сам персонаж в цель (кликер: «Пати: взять в цель») — по нику из пати
                var whom = Word(args);
                problem = whom is null ? "нужно: act select-player НИК (член пати или сам персонаж)" : $"в пати нет «{whom}»";
                var picked = whom is null ? default : PartyHp.Of(w, "").FirstOrDefault(m => m.Mate.Name.IndexOf(whom, StringComparison.OrdinalIgnoreCase) >= 0);
                return picked.Mate is null ? null : new SelectPlayerAction(picked.Mate.Wid, picked.Mate.Name);

            case "attack":
                return new NormalAttackAction();

            case "skill" when Array.IndexOf(args, "--on") is var at && at >= 0:
                // По участнику пати (и мёртвому — воскрешение): WID из записи пати, в цель не берём
                var onNick = at + 1 < args.Length ? args[at + 1] : null;
                problem = number is null || onNick is null ? "нужно: act skill НОМЕР --on НИК (участник пати или сам персонаж)" : $"в пати нет «{onNick}»";
                var onMate = number is null || onNick is null ? default
                    : PartyHp.Of(w, "").FirstOrDefault(m => m.Mate.Name.IndexOf(onNick, StringComparison.OrdinalIgnoreCase) >= 0);
                return onMate.Mate is null ? null : new SkillAction(number!.Value, onMate.Mate.Wid, approach: false, $"скилл {number} → {onMate.Mate.Name}");

            case "skill":
                if (w.Host.TargetWid == 0)
                {
                    problem = "сначала выберите цель (act target)";
                    return null;
                }

                return new SkillAction(number ?? skills.DefaultAttack, w.Host.TargetWid, approach: false);

            case "skill-self":
                return new SkillAction(number ?? skills.RevivePet, 0, approach: false);

            case "skill-approach":
                return new SkillAction(number ?? skills.DefaultAttack, 0, approach: true);

            case "potion-hp":
            case "potion-mp":
                var kind = name == "potion-hp" ? PotionKind.Hp : PotionKind.Mp;
                var potion = new PotionPolicy().Choose(w, kind, out problem);
                return potion is null ? null : new UseItemAction(potion, ItemUse.Potion);

            case "pet-food":
                var food = w.Inventory.Where(i => i.IsPetFood).OrderBy(i => i.FoodLoyalty).FirstOrDefault();
                problem = w.Pet is not { IsSummoned: true } ? "пет не призван" : "нет корма в сумке";
                return food is null || w.Pet is not { IsSummoned: true } ? null : new UseItemAction(food, ItemUse.PetFood);

            case "pet-summon":
                return new SummonPetAction(number ?? 1);

            case "pet-heal":
                problem = "пет не призван";
                return w.Pet is { IsSummoned: true } pet ? new SkillAction(skills.HealPet, pet.ActiveWid, approach: true, "лечение пета") : null;

            case "pet-revive":
                return new RevivePetAction(number ?? 1, skills.RevivePet);

            case "pet-skill":
                problem = "пет не призван";
                if (w.Pet?.Summoned is not { } summoned)
                    return null;
                problem = number is { } wanted ? $"у пета нет скилла {wanted}" : "у пета нет скиллов";
                if ((number is { } id ? summoned.Skill(id) : summoned.Skills.FirstOrDefault()) is not { } petSkill)
                    return null;
                problem = "нет цели для атаки пета";
                var onEnemy = petSkill.Kind.HitsEnemy();
                if (onEnemy && w.Host.TargetWid == 0)
                    return null;
                var to = onEnemy ? w.Host.TargetWid : w.Pet.ActiveWid;
                var petNpc = w.Npcs.FirstOrDefault(n => n.Wid == w.Pet.ActiveWid);
                var aim = onEnemy ? w.Npcs.FirstOrDefault(n => n.Wid == to) : null;
                return new PetSkillAction(petSkill.Id, petSkill.Name is { } skillName ? $"«{skillName}»" : $"скилл {petSkill.Id}", to, aim is not null && petNpc is not null ? petNpc.Position.DistanceTo(aim.Position) : null);

            case "pet-attack":
                if (args.Select(a => a.StartsWith("0x") ? a.Substring(2) : a)
                        .FirstOrDefault(a => a.Length == 8 && uint.TryParse(a, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) is { } hex)
                    return new PetAttackAction(uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));

                problem = "нет цели";
                return w.Host.TargetWid == 0 ? null : new PetAttackAction(w.Host.TargetWid);

            case "pickup":
                problem = "на земле нет предметов";
                return nearestItem is null ? null : new PickupAction(nearestItem);

            case "cancel":
                // Что было до: без этого ✓ ничего не доказывает (нечего прерывать — тоже ✓)
                var g = w.Host.Gather;
                Console.WriteLine("До: " + (g is { Active: true } ? $"копает, {g.ElapsedMs / 1000.0:0.0} из {g.TotalMs / 1000.0:0} с"
                    : w.Host.IsCasting ? "кастует" : "не копает и не кастует — прерывать нечего"));
                return new CancelAction("каст или копание");

            case "gather":
                var resource = w.GroundItems.Where(i => i.Kind == GroundItemKind.Resource).OrderBy(i => i.Offset.Direct).FirstOrDefault();
                Console.WriteLine($"Сумка: {string.Join(", ", w.Inventory.Select(i => $"{i.Tid}×{i.Count}"))}");
                problem = resource is null ? "рядом нет ресурсов" : $"{resource.Name} дальше 50 м";
                return resource is { Offset.Direct: <= 50 } ? new GatherAction(resource) : null;

            case "move":
                var numbers = args.Select(a => float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : (float?)null)
                    .Where(f => f is not null).Select(f => f!.Value).ToList();
                if (numbers.Count < 2 || Math.Abs(numbers[0]) > 50 || Math.Abs(numbers[1]) > 50)
                {
                    problem = $"нужно: act {name} <dx> <dy>, не дальше 50 м";
                    return null;
                }

                var p = w.Host.Position;
                return new MoveAction(new Position(p.X + numbers[0], p.Height, p.Y + numbers[1]));

            case "move-to":
                var coords = args.Select(a => float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : (float?)null)
                    .Where(f => f is not null).Select(f => f!.Value).ToList();
                if (coords.Count < 2)
                {
                    problem = "нужно: act move-to <x> <y> — координаты карты игры";
                    return null;
                }

                // Карта игры: X = (x + 4000) / 10, Y = (y + 5500) / 10
                var target = new Position(coords[0] * 10 - 4000, w.Host.Position.Height, coords[1] * 10 - 5500);
                Console.WriteLine($"Сейчас: карта {(w.Host.Position.X + 4000) / 10:0.0} {(w.Host.Position.Y + 5500) / 10:0.0}");
                problem = $"точка в {w.Host.Position.HorizontalDistanceTo(target):0} м — дальше 1000 м";
                return w.Host.Position.HorizontalDistanceTo(target) <= 1000 ? new MoveAction(target) : null;

            case "fly":
                Console.WriteLine($"Сейчас: {(w.Host.Flying switch { true => "в воздухе", false => "на земле", _ => "неизвестно где" })}, высота {w.Host.Position.Height:0.0}");
                return new FlyAction(up: w.Host.Flying != true);

            case "fly-to":
                var shift = args.Select(a => float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : (float?)null)
                    .Where(f => f is not null).Select(f => f!.Value).Take(3).ToList(); // дальше — PID
                if (shift.Count < 3 || shift.Any(f => Math.Abs(f) > 100))
                {
                    problem = "нужно: act fly-to <dx> <dy> <dh>, каждое не больше 100 м";
                    return null;
                }

                var from = w.Host.Position;
                Console.WriteLine($"Сейчас высота {from.Height:0.0}, лечу на {from.Height + shift[2]:0.0}");
                // В воде то же 3D-движение — плыть (вниз — нырнуть)
                var swim = w.Host.InWater == true && w.Host.Flying != true;
                return new MoveAction(new Position(from.X + shift[0], from.Height + shift[2], from.Y + shift[1]), fly: !swim, swim: swim);

            case "npc-go":
                var go = FindNpc(args, w, out problem);
                if (go is not null)
                    Console.WriteLine($"Подойти к {go.Name}: {go.Offset.Horizontal:0.0} м");
                return go is null ? null : new TalkToAction(go.Wid);

            case "move-npc":
                var npc = FindNpc(args, w, out problem);
                if (npc is null)
                    return null;

                // По прямой в точку рядом с NPC: на линии от перса к нему,
                // не доходя NpcStop метров, — не упираться в него. Высота — NPC (земля у него)
                var hostAt = w.Host.Position;
                var dx = npc.Position.X - hostAt.X;
                var dy = npc.Position.Y - hostAt.Y;
                var length = (float)Math.Sqrt(dx * dx + dy * dy);
                var keep = length <= NpcStop ? 0f : (length - NpcStop) / length;
                var stopAt = new Position(hostAt.X + dx * keep, npc.Position.Height, hostAt.Y + dy * keep);
                Console.WriteLine($"Идти к {npc.Name}: до него {length:0.0} м, точка {stopAt} — в {npc.Position.DistanceTo(stopAt):0.0} м от него");
                return new MoveAction(stopAt, tolerance: 1f);

            case "move-mob":
                var nearWord = Word(args);
                var near = w.Mobs.Where(m => !m.IsDead && (nearWord is null || m.Name.IndexOf(nearWord, StringComparison.OrdinalIgnoreCase) >= 0))
                    .OrderBy(m => m.Offset.Horizontal).FirstOrDefault();
                problem = near is null ? "рядом нет живых мобов" + (nearWord is null ? "" : $" «{nearWord}»") : $"{near.Name} дальше 50 м";
                return near is { Offset.Horizontal: <= 50 } ? new MoveAction(near.Position) : null;

            default:
                problem = $"неизвестное действие «{name}»\n{Usage}";
                return null;
        }
    }

    internal sealed class ConsoleSink : ILogSink
    {
        public void Write(LogEntry entry)
        {
            if (entry.Level == LogLevel.Debug)
                Console.WriteLine($"  {entry.Message}");
        }
    }
}
