using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Notes.Core.GameFiles;
using Notes.Core.Incidents;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>Снимок мира: печать, слежение, самопроверка. Только чтение.</summary>
internal static class WorldCommands
{
    public static int Snapshot(ServerProfile profile, GameProcess game)
    {
        var icons = LoadIcons(profile, game);
        var reader = CreateReader(profile, game, out var names, icons);
        Console.WriteLine(names.Count > 0 ? $"Названия скиллов: {names.Count} из {Path.GetFileName(names.Source)}" : "Названия скиллов не прочитаны");
        Console.Write(Describe(reader.Read(), full: true, icons));
        // Перс водителя — свой короткий блок памяти: сверка, что прыжки в нём читаются
        var d = reader.ReadDriveHost();
        Console.WriteLine($"Водитель: {d.At}, в воде {d.InWater?.ToString() ?? "?"}, летит {d.Flying?.ToString() ?? "?"}, прыжков "
                          + $"{d.Jumps?.ToString() ?? "?"}, скорость вверх {d.RiseSpeed?.ToString("0.0#") ?? "?"} м/с");
        return 0;
    }

    /// <summary>Снимок раз в <paramref name="periodMs"/> мс до Ctrl+C; показывает только перса, цель и ближайших.</summary>
    public static int Watch(ServerProfile profile, GameProcess game, int periodMs = 300)
    {
        var reader = CreateReader(profile, game, out _);
        // Как видит бот: застрявшая после отагра цель снята
        var tracker = new NpcTracker();
        var stop = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop = true;
        };

        while (!stop && !game.HasExited)
        {
            string text;
            try
            {
                text = Describe(tracker.Track(reader.Read()), full: false);
            }
            catch (WorldNotReadyException e)
            {
                text = "⏳ " + e.Message + Environment.NewLine;
            }

            Console.Clear();
            Console.Write(text);
            Console.WriteLine("Ctrl+C — выход");
            Thread.Sleep(periodMs);
        }

        return 0;
    }

    /// <summary>
    /// Кто из мобов напал на перса или пета — как решает бот (<see cref="NpcTracker"/>, <see cref="WorldState.AttacksUs"/>): раз в
    /// 250 мс, пишет только перемены — напал (на кого и почему), что делает, анимация, расстояние; и когда перестал. Мобов
    /// в боевой стойке или беге пишет и тогда, когда бот их нападавшими не считает (например, рядом есть игроки). До Ctrl+C
    /// или заданного числа секунд — сверить с тем, что видно в игре.
    /// </summary>
    public static int Aggro(ServerProfile profile, GameProcess game, string[] args)
    {
        var seconds = args.Select(a => int.TryParse(a, out var n) && n != game.Pid ? n : 0).FirstOrDefault(n => n is > 0 and <= 3600);
        var reader = CreateReader(profile, game, out _);
        var tracker = new NpcTracker();
        var stop = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop = true;
        };

        Console.WriteLine($"Кто напал — как видит бот; {(seconds > 0 ? $"{seconds} с" : "до Ctrl+C")}");
        var shown = new Dictionary<uint, string>();
        var players = -1;
        var watch = Stopwatch.StartNew();
        while (!stop && !game.HasExited && (seconds == 0 || watch.Elapsed.TotalSeconds < seconds))
        {
            var started = watch.ElapsedMilliseconds;
            WorldState w;
            try
            {
                w = tracker.Track(reader.Read());
            }
            catch (WorldNotReadyException e)
            {
                Console.WriteLine($"{started / 1000.0,6:0.0} с  ⏳ {e.Message}");
                Thread.Sleep(250);
                continue;
            }

            var stamp = $"{started / 1000.0,6:0.0} с";
            if (w.Players.Count != players)
            {
                players = w.Players.Count;
                Console.WriteLine($"{stamp}  игроков вокруг: {players}");
            }

            foreach (var mob in w.Mobs)
            {
                var attacks = w.AttacksUs(mob);
                if (!attacks && !mob.InCombatPose && !shown.ContainsKey(mob.Wid))
                    continue;

                var line = attacks
                    ? $"напал → {(mob.TargetWid == w.Host.Wid ? "на меня" : "на пета")} ({AggroText(mob)})"
                    : mob.InCombatPose ? "в бою, но не с нами" : "не нападает";
                line += $" · {mob.State.Text() ?? "?"} · {PoseText(mob.Pose)}";
                // Расстояние меняется каждый снимок, пока моб бежит, — в сравнение не входит, только в строку
                if (shown.TryGetValue(mob.Wid, out var was) && was == line)
                    continue;

                Console.WriteLine($"{stamp}  {mob.Name} 0x{mob.Wid:X8}  {line} · {mob.Offset.Horizontal:0.0} м");
                if (attacks || mob.InCombatPose)
                    shown[mob.Wid] = line;
                else
                    shown.Remove(mob.Wid);
            }

            foreach (var gone in shown.Keys.Where(wid => w.Npcs.All(n => n.Wid != wid)).ToList())
            {
                Console.WriteLine($"{stamp}  0x{gone:X8}  пропал из виду");
                shown.Remove(gone);
            }

            Thread.Sleep((int)Math.Max(0, 250 - (watch.ElapsedMilliseconds - started)));
        }

        return 0;
    }

    private static string AggroText(NpcInfo mob) => mob.Aggro switch
    {
        AggroSign.Target => "его цель — мы",
        AggroSign.Action => "удар или каст в нас",
        AggroSign.Hit => "удар по нам в списке ударов",
        AggroSign.Held => "бил нас раньше",
        _ => "его цель — мы",
    };

    private static string PoseText(NpcPose pose) => pose switch
    {
        NpcPose.Standing => "стоит",
        NpcPose.Walking => "шаг",
        NpcPose.Running => "бег",
        NpcPose.Fighting => "боевая стойка",
        NpcPose.Falling => "падает",
        _ => "анимация ?",
    };

    /// <summary>
    /// Запись для поиска полей по ходу игры («в бою» и т. п.): раз в 250 мс — что видит снимок (перс; мобы и петы: состояние,
    /// цель, место) и сырые байты их структур. Разбирается вне Probe. Формат (little-endian): «BREC», int версия 1, uint WID
    /// перса; дальше снимки: long мс с начала, uint адрес перса, uint цель перса, byte каст, int длина + байты перса,
    /// int число мобов; у каждого: uint адрес, uint WID, int вид, int состояние, uint цель, float x, h, y, float расстояние,
    /// string название (BinaryWriter), int длина + байты. Не прочиталось — длина 0.
    /// </summary>
    public static int Record(ServerProfile profile, GameProcess game, string[] args)
    {
        const int hostSize = 0x2000, npcSize = 0x800;
        var path = args.FirstOrDefault(a => a.EndsWith(".rec", StringComparison.OrdinalIgnoreCase)) ?? $"record-{profile.Id}.rec";
        var seconds = args.Select(a => int.TryParse(a, out var n) && n != game.Pid ? n : 0).FirstOrDefault(n => n is > 0 and <= 3600);
        if (seconds == 0)
            seconds = 180;

        var reader = CreateReader(profile, game, out _);
        var stop = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop = true;
        };

        byte[] Block(uint address, int size)
        {
            var data = new byte[size];
            return game.TryRead(address, data, size) ? data : [];
        }

        using var file = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8);
        file.Write(Encoding.ASCII.GetBytes("BREC"));
        file.Write(1);
        file.Write(reader.Read().Host.Wid);
        Console.WriteLine($"Запись {seconds} с в {Path.GetFullPath(path)}, Ctrl+C — раньше");

        var watch = Stopwatch.StartNew();
        var count = 0;
        while (!stop && !game.HasExited && watch.Elapsed.TotalSeconds < seconds)
        {
            var started = watch.ElapsedMilliseconds;
            WorldState w;
            try
            {
                w = reader.Read();
            }
            catch (WorldNotReadyException e)
            {
                Console.WriteLine($"{started / 1000,4} с  ⏳ {e.Message}");
                Thread.Sleep(250);
                continue;
            }

            file.Write(started);
            file.Write(w.Host.Address);
            file.Write(w.Host.TargetWid);
            file.Write(w.Host.IsCasting);
            var host = Block(w.Host.Address, hostSize);
            file.Write(host.Length);
            file.Write(host);
            file.Write(w.Npcs.Count);
            foreach (var n in w.Npcs)
            {
                file.Write(n.Address);
                file.Write(n.Wid);
                file.Write((int)n.Kind);
                file.Write((int)n.State);
                file.Write(n.TargetWid);
                file.Write(n.Position.X);
                file.Write(n.Position.Height);
                file.Write(n.Position.Y);
                file.Write(n.Offset.Horizontal);
                file.Write(n.Name);
                var data = Block(n.Address, npcSize);
                file.Write(data.Length);
                file.Write(data);
            }

            file.Flush();
            // Раз в секунду — кто дерётся, чтобы по выводу видеть, что запись идёт и бой в ней есть
            if (count++ % 4 == 0)
            {
                var busy = w.Npcs.Where(n => n.State is NpcState.Attacking or NpcState.Casting)
                    .Select(n => $"{n.Name} {n.State.Text()}{(n.TargetWid != 0 ? $" →0x{n.TargetWid:X8}" : "")}");
                Console.WriteLine($"{started / 1000,4} с  цель перса 0x{w.Host.TargetWid:X8}{(w.Host.IsCasting ? ", каст" : "")}  {string.Join("; ", busy)}");
            }

            Thread.Sleep((int)Math.Max(0, 250 - (watch.ElapsedMilliseconds - started)));
        }

        Console.WriteLine($"Готово: {count} снимков, {new FileInfo(path).Length / 1024} КБ");
        return 0;
    }

    /// <summary>Содержимое основной вкладки банка и сумки — сверить с тем, что видно в игре.</summary>
    public static int Bank(ServerProfile profile, GameProcess game)
    {
        var reader = CreateReader(profile, game, out _);
        var bank = reader.ReadBank(out var slots);
        if (bank is null)
        {
            Console.Error.WriteLine($"❌ {profile.Name}: в профиле нет банка (host.bank)");
            return 1;
        }

        Console.WriteLine($"Банк: ячеек {slots}, предметов {bank.Count}");
        foreach (var item in bank)
            Console.WriteLine($"  ячейка {item.Slot,3}: tid {item.Tid}, категория {item.Category}, ×{item.Count}");
        var world = reader.Read();
        Console.WriteLine($"Сумка: ячеек {world.InventorySlots}, предметов {world.Inventory.Count}");
        foreach (var item in world.Inventory)
            Console.WriteLine($"  ячейка {item.Slot,3}: tid {item.Tid}, категория {item.Category}, ×{item.Count}, цена в лавке {item.Price}");
        return 0;
    }

    /// <summary>Пати — сверить с окном пати в игре: лидер, ники, HP/MP, расстояние до участников.</summary>
    public static int Party(ServerProfile profile, GameProcess game)
    {
        var reader = CreateReader(profile, game, out _);
        reader.Requests.PartyInvites = true;
        var party = reader.ReadParty();
        if (party is null)
        {
            Console.Error.WriteLine($"❌ {profile.Name}: в профиле нет пати (party)");
            return 1;
        }

        var invites = party.Invites.Count == 0 ? "" : "\n" + string.Join("\n", party.Invites.Select(i =>
            $"Приглашение: от 0x{i.LeaderWid:X8}, номер {i.Id}, висит {i.Age.TotalSeconds:0.0} из {i.Life.TotalSeconds:0.#} с{(i.Expired ? " (вышел срок)" : "")}"));
        if (!party.InParty)
        {
            Console.WriteLine("Не в пати" + invites);
            return 0;
        }

        var host = reader.Read().Host;
        Console.WriteLine($"Пати: {party.Members.Count} чел., раздел лута: {party.FreeLoot switch { true => "свободный", false => "случайный", null => "не найден" }}");
        foreach (var m in party.Members)
        {
            var who = m.Wid == host.Wid ? "  (это перс)" : "";
            var leader = m.Wid == party.LeaderWid ? "★" : " ";
            var where = m.Position is { } p ? $"{Offset.Between(host.Position, p).Horizontal,6:0.0} м" : "     —  ";
            var cls = PlayerClasses.Name(m.Class) ?? (m.Class?.ToString() ?? "?");
            Console.WriteLine($"  {leader} {m.Name,-20} 0x{m.Wid:X8}  {cls,-9} ур.{m.Level,3}  HP {m.Hp}/{m.MaxHp}  MP {m.Mp}/{m.MaxMp}  {where}{who}");
        }

        return 0;
    }

    /// <summary>
    /// Бафы и дебафы: справочник клиента (сколько названий и иконок), значки перса, участников пати (или «не вижу») и выделенной цели с
    /// названиями — сверить с окном игры. buffs ID... — названия и файлы иконок этих номеров. Только чтение.
    /// </summary>
    public static int Buffs(ServerProfile profile, GameProcess game, string[] args)
    {
        var catalog = BuffCatalog.Load(game, profile.Data, out var problem);
        Console.WriteLine($"Справочник: {catalog.All.Count} названий, иконок {catalog.IconCount}" + (problem is null ? "" : $"  ⚠️ {problem}"));
        string Show(int id) => $"{id} «{catalog.Name(id) ?? "?"}» {catalog.FileOf(id) ?? "без описания"}{(catalog.Icon(id) is null ? "" : " ✓")}";

        if (args.Contains("watch"))
            return WatchBuffs(CreateReader(profile, game, out _));

        var ids = args.Where(a => int.TryParse(a, out var n) && n != game.Pid).Select(int.Parse).ToList();
        foreach (var id in ids)
            Console.WriteLine("  " + Show(id));
        if (ids.Count > 0)
            return 0;

        var world = CreateReader(profile, game, out _).Read();
        var at = profile.Data.Host.Buffs;
        if (at == 0)
            Console.WriteLine("Перс: место бафов в профиле не найдено (host.buffs)");
        else if (world.MyBuffs is { } mine)
            Console.WriteLine("Перс: " + (mine.Count == 0 ? "нет" : string.Join(", ", mine.Select(Show))));
        else
            Console.WriteLine($"Перс: вектор бафов не прочитался ([перс + 0x{at:X}] = {(MemoryBlock.TryRead(game, world.Host.Address + at, 16, out var raw) ? $"0x{raw.UInt32(0):X} 0x{raw.UInt32(4):X} {raw.Int32(8)} {raw.Int32(12)}" : "не читается")})");

        Console.WriteLine(world.Party.InParty ? "Пати:" : "Не в пати");
        foreach (var m in world.Party.Members.Where(m => m.Wid != world.Host.Wid))
        {
            var seen = world.Players.FirstOrDefault(p => p.Wid == m.Wid);
            var where = seen is not null ? $"{seen.Offset.Direct:0.0} м" : m.Position is { } at0 ? $"не вижу, по записи пати {at0.DistanceTo(world.Host.Position):0.0} м" : "не вижу";
            Console.WriteLine($"  {m.Name} ({where}, HP {m.Hp}/{m.MaxHp}): " + (seen is null ? "—"
                : profile.Data.Player.Buffs == 0 ? "место бафов в профиле не найдено (player.buffs)"
                : seen.Buffs is not { } theirs ? "не прочитались" : theirs.Count == 0 ? "нет" : string.Join(", ", theirs.Select(Show))));
        }

        var target = world.Target;
        Console.WriteLine(target is null ? "Цель: не моб и не пет (или нет)"
            : $"Цель {target.Name}: " + (world.TargetBuffs is not { } buffs ? "не прочитались" : buffs.Count == 0 ? "нет" : string.Join(", ", buffs.Select(Show))));
        return 0;
    }

    // Раз в 0,1 с, 60 с: только перемены — кого из пати видно и у кого какие значки (появился, ушёл из видимости, телепорт)
    private static int WatchBuffs(WorldReader reader)
    {
        var watch = Stopwatch.StartNew();
        var last = new Dictionary<string, string>();
        while (watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            var lines = new Dictionary<string, (string State, string Where)>();
            try
            {
                var w = reader.Read();
                lines["я"] = (w.MyBuffs is { } mine ? $"[{string.Join(",", mine)}]" : "не прочитались", $"{w.Host.Position}");
                foreach (var m in w.Party.Members.Where(m => m.Wid != w.Host.Wid))
                    lines[m.Name] = w.Players.FirstOrDefault(p => p.Wid == m.Wid) is not { } seen ? ("не вижу", "")
                        : (seen.Buffs is { } theirs ? $"[{string.Join(",", theirs)}]" : "не прочитались", $"{seen.Offset.Direct:0.0} м");
            }
            catch (Exception e) when (e is MemoryAccessException or WorldNotReadyException)
            {
                lines["я"] = ("мир не читается", "");
            }
            foreach (var line in lines.Where(l => !last.TryGetValue(l.Key, out var was) || was != l.Value.State))
                Console.WriteLine($"{DateTime.Now:HH:mm:ss.f} {line.Key}: {last[line.Key] = line.Value.State} {line.Value.Where}");
            Thread.Sleep(100);
        }
        return 0;
    }

    /// <summary>Принятые задания — сверить с окном «Задания» в игре: дерево, цель, прогресс, кому сдать.</summary>
    /// <summary>Карточки заданий по номерам — всё, что знает запись задания (<see cref="QuestCard"/>). questcard ID...</summary>
    public static int QuestCards(ServerProfile profile, GameProcess game, string[] args)
    {
        var clients = Notes.Core.Clients.NativeWindows.FindClientProcesses();
        var ids = args.TakeWhile(a => a != "--server").Select(a => int.TryParse(a, out var n) ? n : 0)
            .Where(n => n > 0 && !clients.Contains(n)).ToList();
        if (ids.Count == 0)
        {
            Console.WriteLine("Нужно: questcard ID...");
            return 1;
        }

        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var reader = new WorldReader(game, roots, profile.Data);
        var guide = GuidePoints.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles, out _, out _);
        var mines = MineSources.Read(game, roots, profile.Data, guide.Tids);
        var names = new ShopReader(game, roots, profile.Data);
        var here = reader.Read().Host.Position;
        foreach (var id in ids)
        {
            if (reader.ReadQuestCard(id) is not { } c)
            {
                Console.WriteLine($"{id}: записи нет");
                continue;
            }
            var q = c.Quest;
            string? List<T>(IReadOnlyList<T>? items, Func<T, string> text) => items is { Count: > 0 } ? string.Join(", ", items.Select(text)) : null;
            void Line(string name, object? value)
            {
                if (value is not null and not "")
                    Console.WriteLine($"  {name}: {value}");
            }

            Console.WriteLine($"{q.Id} «{q.Name}» — цель: {QuestGoals.Text(q.Goal)}");
            Line("текст", c.Text);
            Line("даёт", q.GiverNpc == 0 ? null : $"NPC {q.GiverNpc}");
            Line("выдаётся", c.AutoDeliver == true ? "само" : null);
            Line("взять в зоне", List(c.DeliverZones, z => $"({z.From.X:0}..{z.To.X:0}; {z.From.Y:0}..{z.To.Y:0}), карта {c.DeliverMap}"));
            Line("подсказка на экране", c.ShowPrompt switch { true => "да", false => "нет", _ => null });
            Line("сдать", c.ByNpc switch { true => $"NPC {q.AwardNpc}", false => "само", _ => null });
            Line("уровень", c.MinLevel is null ? null : $"{c.MinLevel}–{c.MaxLevel}, рекомендуемый {c.SuggestedLevel}");
            Line("сначала сдать", List(c.PreviousQuests, p => p.ToString()) is { } previous ? previous + (c.LeastPrevious is > 0 and var least && least < c.PreviousQuests!.Count ? $" (хватит {least})" : "") : null);
            Line("подзадания", c.RandomOne == true ? "одно случайное" : null);
            Line("в сданные", c.RecordsDone == false ? "не пишется" : null);
            Line("классы", List(c.Classes, k => PlayerClasses.Name(k) ?? k.ToString()));
            Line("нужно предметов", List(c.NeedItems, i => $"{i.Tid} ×{i.Need}"));
            Line("нужно денег", c.NeedMoney is > 0 ? c.NeedMoney : null);
            Line("нужно репутации", c.NeedReputation is > 0 ? c.NeedReputation : null);
            Line("выдают", List(c.GivenItems, i => $"{i.Tid} ×{i.Need}"));
            Line("ступень культивации", c.NeedPeriod is > 0 ? c.NeedPeriod : null);
            Line("правила", string.Join(", ", new[] { c.FrequencyText, c.CanGiveUp == true ? "можно отказаться" : null, c.CanRedo == true ? "можно повторить" : null,
                c.FailOnDeath == true ? "провал при смерти" : null, q.TimeLimit > 0 ? $"лимит {q.TimeLimit} с" : null }.Where(s => s is not null).Concat(c.PartyRules)));
            Line("мобы", List(q.Monsters, m => $"{m.Tid} ×{m.Need}" + (m.DropItem != 0 ? $" (предмет {m.DropItem} ×{m.DropNeed})" : "")));
            Line("предметы", List(q.Items, i => $"{i.Tid} ×{i.Need}"));
            Line("принести денег", c.MoneyWanted is > 0 ? c.MoneyWanted : null);
            Line("дойти до", List(c.Zones, z => $"({z.From.X:0}..{z.To.X:0}; {z.From.Y:0}..{z.To.Y:0}), карта {c.ZoneMap}"));
            Line("подождать", q.Goal == 5 ? $"{c.WaitSeconds} с" : null);
            Line("награда", c.Award is { } a ? $"деньги {a.Money}, опыт {a.Exp}, дух {a.Spirit}, репутация {a.Reputation}" : null);
            Line("потом сразу", c.Award is { NextQuest: not 0 } next ? $"задание {next.NextQuest}" : null);
            Line("на выбор", List(q.RewardChoices, choice => "[" + string.Join(" + ", choice.Select(r => $"{r.Tid} ×{r.Count}")) + "]"));
            Line("подзадания", List(c.Parts, p => $"{p.Id} «{p.Name}»"));
            Line("одно из", List(q.Options, o => $"{o.Id} «{o.Name}»"));
            foreach (var place in QuestPlaces.Of(c, guide, mines, here))
            {
                var what = place.Kind switch
                {
                    QuestPlaceKind.Giver => "даёт", QuestPlaceKind.Award => "сдать", QuestPlaceKind.Monster => "моб",
                    QuestPlaceKind.Resource => place.ForItem == 0 ? "ресурс задания" : $"ресурс для {place.ForItem}", QuestPlaceKind.Delivery => "выдаётся в зоне", _ => "зона",
                };
                var name = place.Tid == 0 ? "" : $"{place.Tid} «{names.Name(place.Tid)}» ";
                var at = place.At is { } p ? $"ближайшее на карте ({MapCoords.From(p).X:0}, {MapCoords.From(p).Y:0}), {p.HorizontalDistanceTo(here):0} м" : "мест не знаем";
                Console.WriteLine($"  место — {what}: {name}{at}, всего мест {place.Known}" + (place.Map is { } m ? $", карта {m}" : ""));
            }
        }
        return 0;
    }

    /// <summary>Сданные задания персонажа и полная таблица заданий — сверить «до/после» сдачи. questdone</summary>
    public static int QuestsDone(ServerProfile profile, GameProcess game)
    {
        var reader = CreateReader(profile, game, out _);
        if (reader.ReadQuestsDone() is not { } done)
        {
            Console.Error.WriteLine($"❌ {profile.Name}: сданных в профиле нет (quests.done)");
            return 1;
        }

        var clock = Stopwatch.StartNew();
        var table = reader.ReadQuestTable();
        var time = clock.ElapsedMilliseconds;
        string Name(int id) => table is not null && table.TryGetValue(id, out var at) && reader.ReadQuestCard(at) is { } c ? c.Quest.Name : "?";
        Console.WriteLine($"Сданных: {done.Count}, провалено: {done.Count(d => d.Failed)}");
        foreach (var d in done)
            Console.WriteLine($"  {d.Id} «{Name(d.Id)}»{(d.Failed ? " — провалено" : "")}");
        Console.WriteLine(table is null ? "Полная таблица: в профиле нет (quests.table)" : $"Полная таблица: {table.Count} записей, обход {time} мс");
        return 0;
    }

    /// <summary>Цепочки заданий для перса и где задание — сверить со страницей заданий. questchain ID...</summary>
    public static int QuestChain(ServerProfile profile, GameProcess game, string[] args)
    {
        var clients = Notes.Core.Clients.NativeWindows.FindClientProcesses();
        var ids = args.TakeWhile(a => a != "--server").Select(a => int.TryParse(a, out var n) ? n : 0)
            .Where(n => n > 0 && !clients.Contains(n)).ToList();
        var reader = CreateReader(profile, game, out _);
        // Не номер — часть названия: все такие задания
        var text = string.Join(" ", args.TakeWhile(a => a != "--server").Where(a => !int.TryParse(a, out _)));
        if (text.Length > 0)
            ids.AddRange(reader.QuestTemplates().Where(t => reader.ReadQuestCard(t.Address)?.Quest.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(t => t.Id).Distinct());
        var clock = Stopwatch.StartNew();
        if (ids.Count == 0 || reader.ReadQuestLinks() is not { } links)
        {
            Console.WriteLine(ids.Count == 0 ? "Нужно: questchain ID... или часть названия" : $"❌ {profile.Name}: в профиле нет полной таблицы или предыдущих (quests.table, quests.previous)");
            return 1;
        }
        var chains = new QuestChains(links);
        Console.WriteLine($"Связи: {links.Count} заданий, чтение {clock.ElapsedMilliseconds} мс");

        reader.Requests.Quests = true;
        var world = reader.Read();
        var done = new HashSet<int>((world.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id));
        var taken = new HashSet<int>((world.Quests ?? []).Select(q => q.Id));
        var roots = GameRoots.Find(game, game.MainModuleBase, profile.Data);
        var guide = GuidePoints.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles, out _, out _);
        var mines = MineSources.Read(game, roots, profile.Data, guide.Tids);
        // Звенья не из «всех» (их выдаёт сервер) — по полной таблице
        var table = reader.ReadQuestTable() ?? new Dictionary<int, uint>();
        QuestCard? Card(int id) => reader.ReadQuestCard(id) ?? (table.TryGetValue(id, out var at) ? reader.ReadQuestCard(at) : null);
        string Name(int id) => Card(id)?.Quest.Name ?? "?";
        string Where(int id) => Card(id) is not { } card ? "" : QuestPlaces.Where(card, Card, guide, mines) switch
        {
            { Elsewhere: { } map } => $" — другая локация: {map}",
            { Unknown: true, Inside: var inside } => " — место неизвестно" + (inside is null ? "" : $", есть и в: {inside}"),
            { Inside: { } inside } => $" — в мире, есть и в: {inside}",
            _ => "",
        };
        string Mark(int id) => done.Contains(id) ? "сдано " : taken.Contains(id) ? "взято " : "";

        Console.WriteLine($"Перс: {PlayerClasses.Name(world.Host.Class ?? -1) ?? "класс не прочитан"}, сдано {done.Count}");
        foreach (var id in ids)
        {
            var chain = chains.Path(id, world.Host.Class, done);
            Console.WriteLine($"{id} «{Name(id)}»{Where(id)}: {chain.Links.ToList().IndexOf(id) + 1}-й из {chain.Links.Count}, конец — " + chain.End switch
            {
                QuestChainEnd.Fork => "развилка", QuestChainEnd.Ring => "кольцо", _ => "последнее звено",
            });
            foreach (var link in chain.Links)
                Console.WriteLine($"  {(link == id ? "▶" : " ")} {Mark(link)}{link} «{Name(link)}»{Where(link)}");
            foreach (var side in chain.Side)
                Console.WriteLine($"    сбоку: {Mark(side)}{side} «{Name(side)}»");
            foreach (var branch in chain.Branches)
                Console.WriteLine($"    ветка: {Mark(branch)}{branch} «{Name(branch)}»");
            if (chains.Choice(id, world.Host.Class, done.Concat(taken).ToHashSet()) is { } choice)
                Console.WriteLine($"    ветка развилки, выбирает игрок: {string.Join(" или ", choice.Select(b => $"{b} «{Name(b)}»"))}");
        }
        return 0;
    }

    public static int Quests(ServerProfile profile, GameProcess game)
    {
        var reader = CreateReader(profile, game, out _);
        var quests = reader.ReadQuests();
        if (quests is null)
        {
            Console.Error.WriteLine($"❌ {profile.Name}: в профиле нет заданий (host.quests)");
            return 1;
        }

        reader.Requests.Quests = true;
        var world = reader.Read();
        Console.WriteLine($"Заданий в списке: {quests.Count}, верхнего уровня: {quests.Count(q => q.ParentId == 0)}");
        foreach (var q in quests)
        {
            var depth = 0;
            for (var p = q.ParentId; p != 0 && depth < 8; depth++)
                p = quests.FirstOrDefault(x => x.Id == p)?.ParentId ?? 0;
            var indent = new string(' ', 2 + depth * 2);
            var award = q.AwardNpc == 0 ? "" : $", сдать: NPC {q.AwardNpc}";
            Console.WriteLine($"{indent}{q.Id} «{q.Name}» — цель: {QuestGoals.Text(q.Goal)}{award}");
            foreach (var m in q.Monsters)
                Console.WriteLine($"{indent}    моб {m.Tid}: {(m.Done is { } d ? $"{d}/" : "")}{m.Need}"
                                  + (m.DropItem != 0 ? $", предмет {m.DropItem}: {world.QuestItemCount(m.DropItem)}/{m.DropNeed}" : ""));
            foreach (var i in q.Items)
            {
                // Как в игре: что знает игра, иначе сумка заданий плюс обычная сумка (каждая отдельно — для сверки)
                var bag = world.Inventory.Where(x => x.Tid == i.Tid).Sum(x => x.Count);
                Console.WriteLine($"{indent}    предмет {i.Tid}: {world.QuestItemHave(i)}/{i.Need} (сумка заданий {world.QuestItemCount(i.Tid)}, сумка {bag}"
                                  + (i.Done is { } known ? $", игра: {known}" : "") + ")");
            }
            if (q.RewardChoices is { Count: > 0 } choices)
                for (var c = 0; c < choices.Count; c++)
                    Console.WriteLine($"{indent}    награда на выбор {c + 1}: {string.Join(", ", choices[c].Select(r => $"{r.Tid} ×{r.Count}"))}");
        }

        // Круг обменов («Гео»): где персонаж по сумке заданий
        foreach (var quest in Notes.Core.Brain.Quests.PreparedQuests.Embedded.For(profile.Id).Where(q => q.Chain is not null))
            Console.WriteLine($"«{quest.Title}», уровень {world.Host.Level} (нужен {quest.Chain!.MinLevel}–{quest.Chain.MaxLevel}): " + (quest.Chain.At(world.QuestItems, quests, world.Host.Level) is not { } at
                ? "сумка заданий не прочитана" : $"{at.Stage}, задание {at.Quest}, отдать предмет {at.Item}"
                + (at.Tome > 0 && quest.Chain.Left(at.Tome) is var left ? $", том {at.Tome} из {quest.Chain.Count}, осталось сдач {left.Min}–{left.Max}, в среднем {left.Usual:0.0}" : "")));

        var available = reader.ReadAvailableQuests();
        if (available is null)
        {
            Console.WriteLine("Доступные: в профиле нет или код с переменной не найден (quests.availableFind)");
            return 0;
        }

        Console.WriteLine($"Доступные: {available.Count}");
        foreach (var q in available)
        {
            var award = q.AwardNpc == 0 ? "" : $", сдать: NPC {q.AwardNpc}";
            var giver = q.GiverNpc == 0 ? "" : $", даёт: NPC {q.GiverNpc}";
            Console.WriteLine($"  {q.Id} «{q.Name}» — цель: {QuestGoals.Text(q.Goal)}{giver}{award}");
            foreach (var m in q.Monsters)
                Console.WriteLine($"      моб {m.Tid}: {m.Need}{(m.DropItem != 0 ? $", предмет {m.DropItem} ×{m.DropNeed}" : "")}");
            foreach (var i in q.Items)
                Console.WriteLine($"      предмет {i.Tid}: {i.Need}");
            if (q.RewardChoices is { Count: > 0 } choices)
                for (var c = 0; c < choices.Count; c++)
                    Console.WriteLine($"      награда на выбор {c + 1}: {string.Join(", ", choices[c].Select(r => $"{r.Tid} ×{r.Count}"))}");
        }

        return 0;
    }

    /// <summary>
    /// Сообщения окна чата: где список (найден по коду), последние сообщения; с watch — новые по мере появления.
    /// </summary>
    public static int Chat(ServerProfile profile, GameProcess game, string[] args)
    {
        var c = profile.Data.Chat;
        if (c.Find is null)
        {
            Console.Error.WriteLine($"❌ {profile.Name}: в профиле нет списка чата (chat)");
            return 1;
        }

        uint list;
        try
        {
            list = CodeDataSearch.Find(game, game.MainModuleBase, c.Find, c.At);
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine($"❌ Список чата не найден: {e.Message}");
            return 1;
        }

        Console.WriteLine($"Список чата: 0x{list:X8} (модуль + 0x{list - game.MainModuleBase:X})");
        var watch = args.Contains("watch");
        var last = args.Select(a => int.TryParse(a, out var n) && n != game.Pid ? n : 0).FirstOrDefault(n => n is > 0 and <= 256);
        if (last == 0)
            last = 20;

        var reader = CreateReader(profile, game, out _);
        var stop = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop = true;
        };

        // «Кто убил» и запись мира вокруг смерти — как в боте; файлы — в logs\deaths рядом с Probe
        var incidents = new IncidentRecorder();
        var files = new IncidentFiles(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", IncidentFiles.FolderName));
        incidents.Closed += incident => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  📄 Что было вокруг: {files.Write(incident)}");
        var killer = new KillerLog(new Logger().AddSink(new KillerSink()).AddSink(incidents).For(LogSources.Brain), c.KilledBy, c.PetDied);
        killer.Noted += incidents.Mark;
        var shown = int.MinValue;
        var first = true;
        do
        {
            var world = reader.Read();
            if (watch)
                incidents.Observe(world);
            killer.Observe(world);
            var chat = world.Chat;
            var fresh = first ? chat.Skip(Math.Max(0, chat.Count - last)) : chat.Where(m => m.Number > shown);
            foreach (var m in fresh)
                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  №{m.Number,-6} канал {m.Channel,-2} {(m.SenderWid == uint.MaxValue ? "" : $"от 0x{m.SenderWid:X8} ")}{m.Plain}");
            if (chat.Count > 0)
                shown = Math.Max(shown, chat.Max(m => m.Number));
            if (first && chat.Count == 0)
                Console.WriteLine("Сообщений нет");
            first = false;
            if (watch)
                Thread.Sleep(250);
        } while (watch && !stop && !game.HasExited);

        incidents.Flush();
        return 0;
    }

    private sealed class KillerSink : ILogSink
    {
        public void Write(LogEntry entry) => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  ☠ {entry.Message}");
    }

    /// <summary>
    /// Кто кого бьёт и на сколько: каждый новый удар из менеджера атак игры (снимок раз в 100 мс), в конце — итог по парам
    /// «кто → кого». Файл .tsv — те же удары таблицей, для разбора вне Probe.
    /// </summary>
    public static int Attacks(ServerProfile profile, GameProcess game, string[] args)
    {
        if (profile.Data.Attacks.Manager == 0)
        {
            Console.Error.WriteLine($"❌ {profile.Name}: в профиле нет менеджера атак (attacks)");
            return 1;
        }

        var path = args.FirstOrDefault(a => a.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase));
        var seconds = args.Select(a => int.TryParse(a, out var n) && n != game.Pid ? n : 0).FirstOrDefault(n => n is > 0 and <= 3600);
        if (seconds == 0)
            seconds = 60;

        var reader = CreateReader(profile, game, out var skills);
        var tracker = new AttackTracker();
        var stop = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop = true;
        };

        using var file = path is null
            ? null
            : new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
        file?.WriteLine("мс\tкто\tWID кто\tкого\tWID кого\tурон\tскилл\tфлаги");
        Console.WriteLine($"Удары {seconds} с{(path is null ? "" : " → " + Path.GetFullPath(path))}, Ctrl+C — раньше");

        var names = new Dictionary<uint, string>();
        var totals = new Dictionary<(uint From, uint To), (int Hits, long Damage, int Min, int Max)>();
        var watch = Stopwatch.StartNew();
        while (!stop && !game.HasExited && watch.Elapsed.TotalSeconds < seconds)
        {
            var started = watch.ElapsedMilliseconds;
            WorldState w;
            try
            {
                w = reader.Read();
            }
            catch (WorldNotReadyException e)
            {
                Console.WriteLine($"{started / 1000,4} с  ⏳ {e.Message}");
                Thread.Sleep(250);
                continue;
            }

            foreach (var attack in tracker.Update(w))
            {
                var from = names[attack.AttackerWid] = Who(w, attack.AttackerWid);
                var skill = attack.Skill == 0 ? "" : $", {skills.Get(attack.Skill) ?? "скилл"} ({attack.Skill})";
                foreach (var hit in attack.Hits)
                {
                    var to = names[hit.TargetWid] = Who(w, hit.TargetWid);
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {from} → {to}: {hit.Damage}{skill}{(hit.Flags != 0 ? $", флаги 0x{hit.Flags:X}" : "")}");
                    file?.WriteLine($"{started}\t{from}\t0x{attack.AttackerWid:X8}\t{to}\t0x{hit.TargetWid:X8}\t{hit.Damage}\t{attack.Skill}\t0x{hit.Flags:X}");
                    if (hit.Damage <= 0)
                        continue;

                    var key = (attack.AttackerWid, hit.TargetWid);
                    (int Hits, long Damage, int Min, int Max) t = totals.TryGetValue(key, out var old) ? old : (0, 0L, int.MaxValue, 0);
                    totals[key] = (t.Hits + 1, t.Damage + hit.Damage, Math.Min(t.Min, hit.Damage), Math.Max(t.Max, hit.Damage));
                }
            }

            file?.Flush();
            Thread.Sleep((int)Math.Max(0, 100 - (watch.ElapsedMilliseconds - started)));
        }

        Console.WriteLine();
        Console.WriteLine(totals.Count == 0 ? "Ударов с уроном не было" : $"Итог за {watch.Elapsed.TotalSeconds:0} с (урон больше 0):");
        foreach (var t in totals.OrderByDescending(t => t.Value.Damage))
            Console.WriteLine($"  {names[t.Key.From]} → {names[t.Key.To]}: {t.Value.Damage} за {t.Value.Hits} уд. ({t.Value.Min}…{t.Value.Max})");
        return 0;
    }

    // Вы, ваш пет, моб или NPC из снимка (с WID — их бывает несколько одинаковых), игрок (WID без старшего бита) или просто WID
    private static string Who(WorldState w, uint wid)
        => wid == w.Host.Wid ? "вы"
            : w.Npcs.FirstOrDefault(n => n.Wid == wid) is { } n
                ? (w.Pet?.ActiveWid == wid ? $"пет «{n.Name}»" : $"{n.Name} ур. {n.Level} ({wid & 0xFFFF:X4})")
                : (wid & 0x8000_0000) == 0 ? $"игрок 0x{wid:X8}" : $"0x{wid:X8}";

    /// <summary>Читает снимок и проверяет, что значения разумные. Плюс замер скорости.</summary>
    public static int SelfTest(ServerProfile profile, GameProcess game)
    {
        var icons = LoadIcons(profile, game);
        var reader = CreateReader(profile, game, out var names, icons);
        var world = reader.Read();
        var checks = new List<(bool Ok, string Text)>();
        void Check(bool ok, string text) => checks.Add((ok, text));

        var h = world.Host;
        Check(h.Name.Length > 0, $"ник не пустой: «{h.Name}»");
        Check(h.Level is >= 1 and <= 150, $"уровень 1..150: {h.Level}");
        Check(h.MaxHp > 0 && h.Hp >= 0 && h.Hp <= h.MaxHp, $"0 ≤ HP ≤ MaxHP: {h.Hp}/{h.MaxHp}");
        Check(h.Mp >= 0 && (h.MaxMp is null || h.Mp <= h.MaxMp), $"MP ≥ 0{(h.MaxMp is null ? " (MaxMP не найдено)" : " и ≤ MaxMP")}: {h.Mp}/{h.MaxMp?.ToString() ?? "?"}");
        Check(h.Wid != 0, $"WID перса: 0x{h.Wid:X8}");
        Check(h.Position.IsFinite, $"координаты перса: {h.Position}");

        Check(world.NpcCountInGame is null || world.Npcs.Count == world.NpcCountInGame, $"мобов прочитано {world.Npcs.Count}, в игре {world.NpcCountInGame}");
        var badKind = world.Npcs.Where(n => n.Kind is not (NpcKind.Mob or NpcKind.Npc or NpcKind.Pet)).ToList();
        Check(badKind.Count == 0, $"у всех мобов тип 6/7/9{Bad(badKind.Select(n => $"{n.Name}={(int)n.Kind}"))}");
        var badPos = world.Npcs.Where(n => !n.Position.IsFinite || n.Offset.Direct > 1000).ToList();
        Check(badPos.Count == 0, $"координаты мобов разумные (ближе 1000 м){Bad(badPos.Select(n => n.Name))}");
        var noName = world.Npcs.Count(n => n.Name.Length == 0);
        Check(noName == 0, $"у всех мобов есть название (без названия: {noName})");
        // Бот расстояния считает из координат; число в памяти игры — независимая проверка, что смещения позиций найдены верно
        var data = profile.Data;
        if (data.Npc.Distance != 0)
        {
            var off = world.Npcs.Where(n => Math.Abs(game.ReadFloat(n.Address + data.Npc.Distance) - n.Offset.Horizontal) > 0.5f).ToList();
            Check(off.Count == 0, $"расстояние до моба по координатам = в памяти (по горизонтали, ±0,5 м)"
                                  + Bad(off.Select(n => $"{n.Name} {n.Offset.Horizontal:0.0}≠{game.ReadFloat(n.Address + data.Npc.Distance):0.0}")));
        }

        Check(world.PlayerCountInGame is null || world.Players.Count == world.PlayerCountInGame, $"игроков прочитано {world.Players.Count}, в игре {world.PlayerCountInGame}");
        Check(world.GroundItemCountInGame is null || world.GroundItems.Count == world.GroundItemCountInGame, $"предметов на земле прочитано {world.GroundItems.Count}, в игре {world.GroundItemCountInGame}");
        var badItems = world.GroundItems.Where(i => i.Kind is not (GroundItemKind.Item or GroundItemKind.Resource or GroundItemKind.Money) || !i.Position.IsFinite).ToList();
        Check(badItems.Count == 0, $"у предметов на земле вид 1/2/3 и нормальные координаты{Bad(badItems.Select(i => $"{i.Name}={(int)i.Kind}"))}");
        if (data.GroundItem.Distance != 0)
        {
            var off = world.GroundItems.Where(i => Math.Abs(game.ReadFloat(i.Address + data.GroundItem.Distance) - i.Offset.Direct) > 0.5f).ToList();
            Check(off.Count == 0, $"расстояние до предмета по координатам = в памяти (в 3D, ±0,5 м)"
                                  + Bad(off.Select(i => $"{i.Name} {i.Offset.Direct:0.0}≠{game.ReadFloat(i.Address + data.GroundItem.Distance):0.0}")));
        }

        Check(world.Inventory.Count > 0, $"в сумке есть предметы: {world.Inventory.Count}");
        Check(world.Inventory.All(i => i.Count > 0), "у всех предметов в сумке количество > 0");
        var badPotions = world.Inventory.Where(i => i.Potion is { } p && p.Hp <= 0 && p.Mp <= 0).ToList();
        Check(badPotions.Count == 0, $"у банок HP или MP > 0 (банок: {world.Inventory.Count(i => i.Potion is not null)})");
        var food = world.Inventory.Where(i => i.IsPetFood).ToList();
        if (food.Count > 0)
            Check(food.All(i => i.Name is not null), $"у корма пета есть название{Bad(food.Where(i => i.Name is null).Select(i => i.Tid.ToString()))}");

        Check(world.Skills.Count > 0, $"скиллов изучено: {world.Skills.Count}");
        Check(names.Count > 0, $"названия скиллов прочитаны из файла игры: {names.Count}");
        var unnamed = world.Skills.Where(s => s.Name is null).Select(s => s.Id.ToString()).ToList();
        Check(unnamed.Count == 0, $"у всех скиллов есть название{Bad(unnamed)}");
        var noIcon = world.Skills.Where(s => icons.Get(s.Id) is null).Select(s => s.Id.ToString()).ToList();
        Check(icons.Count > 0 && noIcon.Count == 0, $"у всех скиллов есть иконка (всего иконок: {icons.Count}){Bad(noIcon)}");

        if (world.Pet is { } pet)
        {
            Check(pet.Cages.All(c => c.HpRatio is >= 0 and <= 1), "HP петов в пределах 0..100 %");
            Check(!pet.IsSummoned || world.Npcs.Any(n => n.Wid == pet.ActiveWid && n.Kind == NpcKind.Pet),
                $"призванный пет есть в списке мобов с типом 9: {(pet.IsSummoned ? $"0x{pet.ActiveWid:X8}" : "не призван")}");
        }
        else
        {
            Console.WriteLine("ℹ️ Петов нет — проверки пета пропущены (это нормально для не-друида)");
        }

        var times = Enumerable.Range(0, 20).Select(_ =>
        {
            var watch = Stopwatch.StartNew();
            reader.Read();
            return watch.Elapsed.TotalMilliseconds;
        }).OrderBy(t => t).ToList();
        var median = times[times.Count / 2];
        Check(median <= 50, $"скорость чтения снимка ≤ 50 мс: медиана {median:0.0} мс, макс {times.Last():0.0} мс");

        foreach (var (ok, text) in checks)
            Console.WriteLine($"{(ok ? "✅" : "❌")} {text}");

        var failed = checks.Count(c => !c.Ok);
        Console.WriteLine(failed == 0 ? $"Все проверки пройдены ({checks.Count})." : $"Не пройдено: {failed} из {checks.Count}");
        return failed == 0 ? 0 : 4;
    }

    /// <summary>
    /// Снимает дамп: читает снимок через <see cref="RecordingMemory"/> и сохраняет только реально прочитанные байты
    /// (остальное на страницах — нули, лишнего из памяти клиента в файл не попадает). Рядом — текстовый снимок для сверки.
    /// </summary>
    public static int Dump(ServerProfile profile, GameProcess game, string[] args)
    {
        var path = args.FirstOrDefault(a => a.EndsWith(".dump", StringComparison.OrdinalIgnoreCase)) ?? $"world-{profile.Id}.dump";
        var names = SkillNames.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles.Pck, out _);
        var recording = new RecordingMemory(game);
        // Базу ищем по живому клиенту: через запись прочитался бы в дамп весь код
        var pointer = GameRoots.Find(game, game.MainModuleBase, profile.Data).Pointer;
        var world = new WorldReader(recording, new GameRoots(recording, pointer, profile.Data), profile.Data, names.Get).Read();

        new MemoryDump(profile.Id, game.MainModuleBase, recording.Image).Save(path);
        File.WriteAllText(Path.ChangeExtension(path, ".txt"), Describe(world, full: true), new UTF8Encoding(true));
        Console.WriteLine($"Дамп: {path} ({recording.Image.PageCount} страниц, {new FileInfo(path).Length / 1024} КБ), снимок: {Path.ChangeExtension(path, ".txt")}");
        return 0;
    }

    private static string Bad(IEnumerable<string> items)
    {
        var list = items.Take(5).ToList();
        return list.Count == 0 ? "" : " — " + string.Join(", ", list);
    }

    // Высота объекта над персонажем, если заметна: «↑30», «↓113»
    private static string Height(Offset offset)
        => Math.Abs(offset.Vertical) < 5 ? "" : $"{(offset.Vertical > 0 ? "↑" : "↓")}{Math.Abs(offset.Vertical):0}";

    private static SkillIcons LoadIcons(ServerProfile profile, GameProcess game)
    {
        var icons = SkillIcons.Load(game, profile.Data, out var problem);
        Console.WriteLine(problem is not null ? "⚠️ Иконки скиллов: " + problem : $"Иконки скиллов: {icons.Count}");
        return icons;
    }

    /// <param name="icons">Описания скиллов — для типа скилла (на кого жать скилл пета); null — тип неизвестен.</param>
    private static WorldReader CreateReader(ServerProfile profile, GameProcess game, out SkillNames names, SkillIcons? icons = null)
    {
        names = SkillNames.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles.Pck, out var problem);
        if (problem is not null)
            Console.WriteLine("⚠️ " + problem);

        Addons = ItemAddonTexts.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles, out var addonsProblem);
        if (addonsProblem is not null)
            Console.WriteLine("⚠️ свойства вещей: " + addonsProblem);

        var loaded = names;
        return new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data, loaded.Get,
            id => icons?.KindOf(id) ?? SkillKind.Unknown);
    }

    // Скилл пета для снимка: «Яростная атака» 687 ур. 1, атака, готов / перезарядка 2,0 из 8 с
    private static string PetSkillText(SkillInfo skill)
    {
        var kind = skill.Kind switch
        {
            SkillKind.Attack => "атака",
            SkillKind.Bless => "бафф",
            SkillKind.Curse => "проклятие",
            SkillKind.Unknown => "тип ?",
            _ => $"тип {(int)skill.Kind}",
        };
        var cooldown = skill.IsReady ? "готов" : $"перезарядка {skill.CooldownLeftMs / 1000.0:0.0} из {skill.CooldownFullMs / 1000.0:0.#} с";
        return $"«{skill.Name ?? "?"}» {skill.Id} ур. {skill.Level}, {kind}, {cooldown}";
    }

    // Перезарядка банок для снимка: «можно», «ещё 7,3 из 15 с» или «?» (поле не найдено)
    private static string PotionCooldown(int? leftMs, int? fullMs) => leftMs switch
    {
        null => "?",
        0 => "можно",
        _ => $"ещё {leftMs / 1000.0:0.0}{(fullMs > 0 ? $" из {fullMs / 1000.0:0}" : "")} с",
    };

    private static string Describe(WorldState w, bool full, SkillIcons? icons = null)
    {
        var s = new StringBuilder();
        var h = w.Host;
        s.AppendLine($"Снимок {w.Time.ToLocalTime():HH:mm:ss.fff}, прочитан за {w.ReadDuration.TotalMilliseconds:0.0} мс");
        s.AppendLine($"Перс   {h.Name}, ур. {h.Level}, WID 0x{h.Wid:X8}");
        s.AppendLine($"       опыт {h.Exp?.ToString() ?? "?"}/{h.ExpToLevel?.ToString() ?? "?"}{(h.ExpPercent is { } exp ? $" ({exp:0.0} %)" : "")}"
                     + $", деньги {h.Money?.ToString() ?? "?"}, дух {h.Spirit?.ToString() ?? "?"}, бег {h.RunSpeed?.ToString("0.0#") ?? "?"} м/с, плавание {h.SwimSpeed?.ToString("0.0#") ?? "?"} м/с, полёт {h.FlySpeed?.ToString("0.0#") ?? "?"} м/с");
        s.AppendLine($"       HP {h.Hp}/{h.MaxHp} ({h.HpPercent} %)  MP {h.Mp}/{h.MaxMp?.ToString() ?? "?"}  ярость {h.Chi?.ToString() ?? "?"}  {h.Position}");
        s.AppendLine($"       каст: {(h.IsCasting ? "да" : "нет")}, корм пета: {(h.PetFoodCooldownMs == 0 ? "можно" : $"перезарядка {h.PetFoodCooldownMs / 1000.0:0} с")}, банки HP: {PotionCooldown(h.HpPotionCooldownMs, h.HpPotionCooldownFullMs)}, MP: {PotionCooldown(h.MpPotionCooldownMs, h.MpPotionCooldownFullMs)}{(h.Sitting switch { true => ", сидит (медитация)", false => "", _ => ", сидит: неизвестно" })}{(h.ReviveOffered switch { true => ", воскрешают: да", false => h.IsDead ? ", воскрешают: нет" : "", _ => "" })}");

        var target = w.Target;
        s.AppendLine(h.TargetWid == 0 ? "Цель   нет" : target is null
            ? $"Цель   0x{h.TargetWid:X8} (не моб — игрок/NPC вне списка?)"
            : $"Цель   {target.Name} 0x{target.Wid:X8}, HP {target.Hp}, {target.Offset}, состояние {State(target)}");

        s.AppendLine(w.Pet is { } pet
            ? $"Пет    {(pet.IsSummoned ? $"призван из клетки {pet.ActiveCage}, WID 0x{pet.ActiveWid:X8}" : "не призван")}; " +
              string.Join("; ", pet.Cages.Select(c => $"клетка {c.Cage}: {(c.Name is { } name ? $"{name} ({Habitats.Text(c.Habitat)}), " : "")}HP {c.HpPercent} %{(c.Hp is { } hp ? $" ({hp}/{c.MaxHp})" : "")}, ур. {c.Level}, сытость {c.Hunger}{(c.IsAlive ? "" : " (мёртв)")}"))
            : "Пет    нет");
        foreach (var cage in w.Pet?.Cages.Where(c => c.Skills.Count > 0) ?? [])
            s.AppendLine($"       скиллы клетки {cage.Cage}: " + string.Join(", ", cage.Skills.Select(PetSkillText)));

        var npcs = w.Npcs.OrderBy(n => n.Offset.Horizontal).Take(full ? 10 : 5).ToList();
        s.AppendLine($"Мобы   {w.Npcs.Count} (в игре {w.NpcCountInGame?.ToString() ?? "?"}), ближайшие:");
        foreach (var n in npcs)
        {
            var aggro = n.TargetWid == 0 ? "" : n.TargetWid == h.Wid ? "  ⚔ бьёт перса" : w.Pet?.ActiveWid == n.TargetWid ? "  ⚔ бьёт пета" : $"  → 0x{n.TargetWid:X8}";
            s.AppendLine($"       {n.Offset.Horizontal,6:0.0} м {Height(n.Offset),6}  {Kind(n.Kind),-4} {(n.Level > 0 ? $"ур.{n.Level,3}" : "      ")} {n.Name,-24} 0x{n.Wid:X8}{(n.Tid > 0 ? $" tid {n.Tid}" : "")}  {State(n)}{(n.MaxHp > 0 ? $"  HP {n.Hp}/{n.MaxHp}" : n.Hp > 0 ? $"  HP {n.Hp}" : "")}{(n.Aggressive == true ? $"  агр {n.AggroRadius} м" : "")}{(n.EffectName is { } effect ? $"  «{effect}»" : "")}{(n.Habitat is not null && n.Kind == NpcKind.Mob ? $"  [{Habitats.Text(n.Habitat)}]" : "")}{(n.Kind == NpcKind.Npc && n.Body is { } body ? $"  тело r {body.Radius:0.0} м, рост {body.Height:0.0} м" : "")}{aggro}  в ({n.Position.X:0.0}; {n.Position.Y:0.0}; h {n.Position.Height:0.0})");
            if (n.Teleports is { } teleports)
                s.AppendLine("              телепорт: " + string.Join(", ", teleports.Select(t => $"{t.Index} {t.Name} ({t.Id}, {t.Fee}) в ({t.Position.X:0}; {t.Position.Y:0}; h {t.Position.Height:0})")));
        }

        if (full)
        {
            var names = w.Mobs.GroupBy(n => n.Name).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ×{g.Count()}");
            s.AppendLine($"       мобы по названиям: {string.Join(", ", names)}");
        }

        if (w.PlayerCountInGame is not null || w.Players.Count > 0)
        {
            s.AppendLine($"Игроки {w.Players.Count} (в игре {w.PlayerCountInGame?.ToString() ?? "?"}), ближайшие:");
            foreach (var p in w.Players.OrderBy(p => p.Offset.Direct).Take(full ? 10 : 5))
            {
                var aim = p.TargetWid == 0 ? "" : p.TargetWid == h.Wid ? "  ⚔ цель — перс" : w.Pet?.ActiveWid == p.TargetWid ? "  ⚔ цель — пет" : $"  → 0x{p.TargetWid:X8}";
                var hp = p.MaxHp > 0 ? $"  HP {p.Hp}/{p.MaxHp}" : "";
                s.AppendLine($"       {p.Offset.Horizontal,6:0.0} м {Height(p.Offset),6}  {(p.Level > 0 ? $"ур.{p.Level,3}" : "      ")} {PlayerClasses.Name(p.Class) ?? "",-9} {p.Name,-24} 0x{p.Wid:X8}{hp}{aim}");
            }
        }

        s.AppendLine($"Лут    {w.GroundItems.Count} (в игре {w.GroundItemCountInGame?.ToString() ?? "?"})");
        foreach (var i in w.GroundItems.OrderBy(i => i.Offset.Direct).Take(full ? 10 : 3))
            s.AppendLine($"       {i.Offset.Horizontal,6:0.0} м {Height(i.Offset),6}  {ItemKind(i.Kind),-7} {i.Name}{(i.Group is { } group ? $" [{group}]" : "")} (id 0x{i.Id:X8}, tid {i.Tid}) в {i.Position}");

        if (!full)
            return s.ToString();

        s.AppendLine($"Сумка  занято {w.Inventory.Count} из {w.InventorySlots} ячеек{(w.BagFull ? " — ПОЛНА" : "")}");
        foreach (var i in w.Inventory.Where(i => i.Potion is not null))
        {
            var p = i.Potion!;
            s.AppendLine($"       банка  ячейка {i.Slot,2}: {(i.Name is null ? "" : i.Name + " (")}tid {i.Tid}{(i.Name is null ? "" : ")")} ×{i.Count}, ур. {p.RequiredLevel}, HP {p.Hp}/{p.HpSeconds} с, MP {p.Mp}/{p.MpSeconds} с");
        }

        foreach (var i in w.Inventory.Where(i => i.IsPetFood))
            s.AppendLine($"       корм   ячейка {i.Slot,2}: {i.Name ?? "?"} (tid {i.Tid}) ×{i.Count}, верность {i.FoodLoyalty}");

        foreach (var i in w.Inventory.Where(i => i.Potion is null && !i.IsPetFood))
            s.AppendLine($"       прочее ячейка {i.Slot,2}: {i.Name ?? "?"}{(i.Group is { } group ? $" [{group}]" : "")} (tid {i.Tid}) ×{i.Count}{Gear(i)}");

        s.AppendLine($"Надето {w.Equipment.Count}{(w.NeedsRepair ? " — ЕСТЬ ПОНОШЕННОЕ" : "")}, полётник: {(w.HasFlyer switch { true => "надет", false => "нет", _ => "не знаем" })}{(w.WeaponRange is { } weaponRange ? $", дальность оружия {weaponRange:0.#} м" : "")}{(w.AttackRange is { } attackRange ? $", дальность атаки от сервера {attackRange:0.#} м" : "")}");
        foreach (var i in w.Equipment)
            s.AppendLine($"       место {i.Slot,2}: {i.Name ?? "?"} (tid {i.Tid}), прочность "
                         + (i.MaxDurability == 0 ? "нет" : $"{i.Durability / 100.0:0.##}/{i.MaxDurability / 100.0:0.##}")
                         + (i.NoRepair ? ", не чинится" : i.NeedsRepair ? ", починить" : "")
                         + Gear(i));

        s.AppendLine($"Скиллы {w.Skills.Count}");
        foreach (var k in w.Skills)
            s.AppendLine($"       {k.Id,5} ур. {k.Level,2}  {k.Name ?? "(нет названия)",-28} {(k.IsReady ? "готов" : $"перезарядка {k.CooldownLeftMs / 1000.0:0.0}/{k.CooldownFullMs / 1000.0:0.0} с")}"
                         + (k.Range is { } range ? $"  дальность {range:0.0} м" : "")
                         + $"  мана {k.ManaCost?.ToString("0.#") ?? "?"}" + (k.ChiCost is > 0 and { } chi ? $"  ярость {chi}" : k.ChiCost is null ? "  ярость ?" : "")
                         + (w.SkillShortage(k) is { } lack ? $"  [{lack}]" : "")
                         + (icons is null ? "" : icons.Get(k.Id) is null ? "  без иконки" : $"  {icons.FileOf(k.Id)}"));

        if (w.PassiveSkills.Count > 0)
            s.AppendLine($"Пассивные {w.PassiveSkills.Count}");
        foreach (var k in w.PassiveSkills)
            s.AppendLine($"       {k.Id,5} ур. {k.Level,2}  {k.Name ?? "(нет названия)"}");
        if (w.SkillDialogOpen is { } skillWindow)
            s.AppendLine($"Окно «Умения»: {(skillWindow ? "открыто" : "закрыто")}");

        return s.ToString();
    }

    /// <summary>Тексты свойств вещей — читает <see cref="CreateReader"/> вместе с названиями скиллов.</summary>
    private static ItemAddonTexts Addons = ItemAddonTexts.Empty;

    // Ячейки и свойства вещи, как в подсказке игры
    private static string Gear(InventoryItem i)
    {
        var parts = new List<string>();
        if (i.Sockets.Count > 0)
            parts.Add($"ячеек {i.Sockets.Count}" + (i.Sockets.Any(s => s != 0) ? $" (камни {string.Join(", ", i.Sockets.Where(s => s != 0))})" : ""));
        if (i.Addons.Count > 0)
            parts.Add(string.Join(", ", i.Addons.Select(a => Addons.Describe(a))));
        if (i.Maker is { } maker)
            parts.Add($"создатель «{maker}»");
        return parts.Count == 0 ? "" : "; " + string.Join("; ", parts);
    }

    private static string State(NpcInfo n) => n.State.Text() ?? $"состояние {(int)n.State}";

    private static string Kind(NpcKind kind) => kind switch
    {
        NpcKind.Mob => "моб",
        NpcKind.Npc => "NPC",
        NpcKind.Pet => "пет",
        _ => $"?{(int)kind}",
    };

    private static string ItemKind(GroundItemKind kind) => kind switch
    {
        GroundItemKind.Item => "предмет",
        GroundItemKind.Resource => "ресурс",
        GroundItemKind.Money => "монеты",
        _ => $"?{(int)kind}",
    };
}
