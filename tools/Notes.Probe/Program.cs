using System;
using System.Diagnostics;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Clients;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Probe;

/// <summary>
/// Проверки на живом клиенте. Все команды здесь — только чтение памяти игры: их можно запускать без риска.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        if (args.Length == 0)
        {
            PrintUsage();
            return 0;
        }

        var rest = args.Skip(1).ToArray();
        try
        {
            switch (args[0])
            {
                case "attach":
                    return Attach(rest);
                case "sigcheck":
                    return SigCheck(rest);
                case "sigmake":
                    return SigMake(rest);
                case "snapshot":
                    return WithClient(rest, WorldCommands.Snapshot);
                case "watch":
                    return WithClient(rest, (profile, game) => WorldCommands.Watch(profile, game));
                case "selftest":
                    return WithClient(rest, WorldCommands.SelfTest);
                case "login":
                    return LoginCommand.Run(LoadProfile(rest), rest);
                case "cdfind":
                    return CooldownFinder.Find(LoadProfile(rest), rest);
                case "port":
                    return Port.PortCommand.Run(LoadProfile(rest), rest);
                case "act":
                    return ActCommands.Act(LoadProfile(rest), rest);
                case "repair":
                    return RepairCommand.Run(LoadProfile(rest), rest);
                case "mem":
                    return WithClient(rest, (_, game) => Memory(game));
                case "memmap":
                    return WithClient(rest, (_, game) => MemoryMap(game, rest));
                case "heaps":
                    return WithClient(rest, (_, game) => Heaps(game, rest));
                case "memwatch":
                    return WithClient(rest, (_, game) => MemoryWatch(game));
                case "rename":
                    return Rename(rest);
                case "key":
                    return Key(rest);
                case "dump":
                    return WithClient(rest, (profile, game) => WorldCommands.Dump(profile, game, rest));
                case "record":
                    return WithClient(rest, (profile, game) => WorldCommands.Record(profile, game, rest));
                case "attacks":
                    return WithClient(rest, (profile, game) => WorldCommands.Attacks(profile, game, rest));
                case "aggro":
                    return WithClient(rest, (profile, game) => WorldCommands.Aggro(profile, game, rest));
                case "bank":
                    return WithClient(rest, (profile, game) => WorldCommands.Bank(profile, game));
                case "buffs":
                    return WithClient(rest, (profile, game) => WorldCommands.Buffs(profile, game, rest));
                case "party":
                    return WithClient(rest, (profile, game) => WorldCommands.Party(profile, game));
                case "partykeep":
                    return PartyKeepCommands.Run(LoadProfile(rest), rest);
                case "teamplan":
                    return TeamPlanCommands.Run(LoadProfile(rest), rest);
                case "quests":
                    return WithClient(rest, (profile, game) => WorldCommands.Quests(profile, game));
                case "questcard":
                    return WithClient(rest, (profile, game) => WorldCommands.QuestCards(profile, game, rest));
                case "questcat":
                    return WithClient(rest, (profile, game) => QuestCategoryCommand.Run(profile, game, rest));
                case "questdone":
                    return WithClient(rest, (profile, game) => WorldCommands.QuestsDone(profile, game));
                case "questchain":
                    return WithClient(rest, (profile, game) => WorldCommands.QuestChain(profile, game, rest));
                case "chat":
                    return WithClient(rest, (profile, game) => WorldCommands.Chat(profile, game, rest));
                case "hostints":
                    return WithClient(rest, (profile, game) => ScanCommands.HostInts(profile, game, rest));
                case "skillints":
                    return WithClient(rest, (profile, game) => SkillCommands.Ints(profile, game, rest));
                case "skillneed":
                    return WithClient(rest, (profile, game) => SkillCommands.Need(profile, game, rest));
                case "skillclass":
                    return WithClient(rest, (profile, game) => SkillCommands.Class(profile, game, rest));
                case "skilltext":
                    return WithClient(rest, (profile, game) => SkillCommands.Text(profile, game, rest));
                case "mobessence":
                    return WithClient(rest, (profile, game) => ScanCommands.MobEssence(profile, game, rest));
                case "questfields":
                    return WithClient(rest, (profile, game) => ScanCommands.QuestFields(profile, game, rest));
                case "mobfields":
                    return WithClient(rest, (profile, game) => ScanCommands.MobFields(profile, game, rest));
                case "scanint":
                    return WithClient(rest, (profile, game) => ScanCommands.ScanInt(profile, game, rest));
                case "shop":
                    return WithClient(rest, (profile, game) => ShopCommands.Shop(profile, game, rest));
                case "elem":
                    return WithClient(rest, (profile, game) => ShopCommands.Element(profile, game, rest));
                case "elems":
                    return WithClient(rest, (profile, game) => ShopCommands.Elements(profile, game, rest));
                case "statfloor":
                    return WithClient(rest, (profile, game) => ShopCommands.StatFloors(profile, game, rest));
                case "gear":
                    return WithClient(rest, (profile, game) => ShopCommands.Gear(profile, game, rest));
                case "memints":
                    return WithClient(rest, (_, game) => ScanCommands.MemInts(game, rest));
                case "memhex":
                    return WithClient(rest, (_, game) => ScanCommands.MemHex(game, rest));
                case "memstr":
                    return WithClient(rest, (_, game) => ScanCommands.MemStr(game, rest));
                case "scanstr":
                    return WithClient(rest, (profile, game) => ScanCommands.ScanStrings(profile, game, rest));
                case "protector":
                    return Protector(rest);
                case "code":
                    return WithClient(rest, (profile, game) => CodeCommands.Run(profile, game, rest));
                case "ui":
                    return WithClient(rest, (profile, game) => UiCommands.Run(profile, game, rest));
                case "speed":
                    return WithClient(rest, (profile, game) => SpeedCommand.Run(profile, game, rest));
                case "quest-goods":
                    return WithClient(rest, (profile, game) => QuestGoodsCommand.Run(profile, game));
                case "teachers":
                    return WithClient(rest, (profile, game) => TeachersCommand.Run(profile, game, rest));
                case "maps":
                    return WithClient(rest, (profile, game) => MapsCommand.Run(profile, game, rest));
                case "sight":
                    return WithClient(rest, (profile, game) => SightCommand.Run(profile, game, rest));
                case "water":
                    return WithClient(rest, (profile, game) => WaterCommand.Run(profile, game, rest));
                case "nav":
                    return NavCommand.Run(LoadProfile(rest), rest);
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"❌ {e.Message}");
            return 2;
        }

        Console.Error.WriteLine($"Неизвестная команда: {args[0]}");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Notes.Probe <команда> [PID] [--server <id>]");
        Console.WriteLine("  attach    подключиться к клиенту и показать базовые адреса и ник");
        Console.WriteLine("  sigcheck  проверить все функции профиля: на месте ли, не переехали ли");
        Console.WriteLine("  sigmake   сделать длинные уникальные сигнатуры функций профиля (для обновления JSON)");
        Console.WriteLine("  snapshot  прочитать снимок мира: перс, мобы, лут, сумка, скиллы, пет");
        Console.WriteLine("  watch     снимок раз в 300 мс (для проверок «до/после»), Ctrl+C — выход");
        Console.WriteLine("  mem       сколько свободной памяти (адресов) осталось у игры: всего и самый большой кусок");
        Console.WriteLine("  memmap    [файл.tsv] карта памяти игры: кто сколько занял (картинки, файлы, куча); файл — для сравнения «до/после»");
        Console.WriteLine("  memwatch  то же раз в секунду: сколько сейчас и сколько изменилось с запуска, Ctrl+C — выход");
        Console.WriteLine("  rename    переименовать окна всех клиентов в «Ник PID» и проверить заголовки (WinAPI, память только читается)");
        Console.WriteLine("  dump      [файл.dump] сохранить прочитанную снимком память в файл — фикстура для тестов без игры");
        Console.WriteLine("  record    [секунд] [файл.rec] записывать раз в 250 мс снимок и сырые структуры перса и мобов (поиск полей по ходу игры)");
        Console.WriteLine("  attacks   [секунд] [файл.tsv] кто кого бьёт и на сколько: каждый удар раз в 100 мс, в конце итог по парам");
        Console.WriteLine("  aggro     [секунд] кто из мобов напал на перса или пета и почему — как решает бот, раз в 250 мс (только перемены)");
        Console.WriteLine("  bank      что лежит в основной вкладке банка (сначала открыть банк в игре: act bank)");
        Console.WriteLine("  buffs     [ID...|watch] бафы и дебафы перса, участников пати и выделенной цели с названиями; с номерами — названия и иконки этих номеров; watch — 60 с перемены");
        Console.WriteLine("  party     пати: лидер, участники — ник, класс, уровень, HP и MP, где они");
        Console.WriteLine("  partykeep PID PID [PID] [--seconds N] [--group ИМЯ]  опыт: сторож пати на нескольких клиентах сразу (шлёт команды пати!)");
        Console.WriteLine("  teamplan PID PID [PID]  прикидка общего шага группы заданий без бота: факты участников, очередь, роли (только читает)");
        Console.WriteLine("  quests    принятые задания, как в окне «Задания»: цель, кого убить или что собрать, кому сдать");
        Console.WriteLine("  questcard ID...  карточка задания (принятого или нет): текст, как сдаётся, требования, правила, цель, награда, подзадания");
        Console.WriteLine("  questcat [ID... | часть названия]  категории заданий (разделы окна «Задания»): все разделы с числом и примерами, принятые и доступные по разделам");
        Console.WriteLine("  questdone сданные задания персонажа (номер, название, «провалено») и сколько записей в полной таблице заданий игры");
        Console.WriteLine("  questchain ID...|НАЗВАНИЕ  цепочка задания для этого перса: звенья (сдано, взято), тупики сбоку, чем кончается; где задание (мир, другая локация, не знаем)");
        Console.WriteLine("  chat      [сколько] [watch]  последние сообщения окна чата (канал, номер, текст); watch — печатать новые и записывать мир вокруг смерти в logs\\deaths, Ctrl+C — выход");
        Console.WriteLine("  questfields ID... [0xОТ 0xДО]  записи заданий рядом (принятые и нет): по каждому байту — байт и int с него, указатель на строку — «текст»; нули у всех пропущены");
        Console.WriteLine("  mobfields [мин макс]  поля мобов, одинаковые у одного вида и разные у разных (уровень?)");
        Console.WriteLine("  hostints [0xОТ 0xДО]  числа структуры перса подряд, int и float (соседние поля: опыт рядом с HP и MP)");
        Console.WriteLine(SkillCommands.Usage);
        Console.WriteLine(SkillCommands.NeedUsage);
        Console.WriteLine(SkillCommands.ClassUsage);
        Console.WriteLine("  skilltext ID...  текст скилла из skillstr.txt как есть (название и описание)");
        Console.WriteLine("  mobessence [0xОТ 0xДО]  поля записи моба в справочнике (MONSTER_ESSENCE) по видам: int и float (поиск полей справочника)");
        Console.WriteLine("  scanint   ЧИСЛО... найти в структуре перса поля с этим значением (поиск «до/после»)");
        Console.WriteLine("  shop [имя]  лавка торговца: вкладки, товары с ценой; оружие и броня — лучше ли надетого; без имени — все торговцы рядом");
        Console.WriteLine("  elem НОМЕР [0xОТ 0xДО]  запись справочника игры по номеру (tid вещи, NPC, услуги): вид, размер, числа");
        Console.WriteLine("  elems ВИД  все записи справочника этого вида (как «вид» у elem): номер и название");
        Console.WriteLine(TeachersCommand.Usage + "\n" + QuestGoodsCommand.Usage + "\n" + MapsCommand.Usage);
        Console.WriteLine("  statfloor [КЛАСС]  очки «под вещи»: по уровням требования вещей класса, что вложит бот, влезает ли в очки; какие вещи не в счёт");
        Console.WriteLine("  gear [TID…]  что из сумки и наград заданий лучше надетого у этого перса (по классу), какую награду на выбор взял бы; с TID — из этих вещей");
        Console.WriteLine("  memints 0xАДРЕС [0xОТ 0xДО]  числа по любому адресу, int и float (объект, таблица функций, описание)");
        Console.WriteLine("  memhex 0xАДРЕС [сколько]  байты по адресу (код функции, таблица)");
        Console.WriteLine("  memstr 0xАДРЕС  строка UTF-16 по адресу (названия, описания, статусы)");
        Console.WriteLine("  scanstr   [mob|npc|item|0xАДРЕС] найти в структуре указатели на строки (поиск поля «название»)");
        Console.WriteLine("  protector [exe игры] сторож клиента (pwprotector) рядом с exe: путь, размер, дата, sha256 и сверка с профилем");
        Console.WriteLine(CodeCommands.Usage);
        Console.WriteLine("  ui        [all]  окна клиента: этап входа, пинг, поле логина, персонажи на выборе, сообщение; тексты открытых окон (all — и закрытых)");
        Console.WriteLine("  ui scan   [bytes] [Win_…] [0xАДРЕС [find ТЕКСТ|strings|raw файл]]  поиск смещений окон на новом клиенте");
        Console.WriteLine("  ui call   text account|password [ТЕКСТ] | login | role N | play | agree | ok  кнопки экрана входа функциями игры (ok — «Да» окна-сообщения)");
        Console.WriteLine(NavCommand.Usage);
        Console.WriteLine(SpeedCommand.Usage);
        Console.WriteLine(SightCommand.Usage);
        Console.WriteLine(WaterCommand.Usage);
        Console.WriteLine("  selftest  проверить, что снимок разумный (HP ≤ MaxHP, типы мобов…), и замерить скорость");
        Console.WriteLine();
        Console.WriteLine("ЗАПУСК КЛИЕНТА (открывает игру — запускает владелец):");
        Console.WriteLine(LoginCommand.Usage);
        Console.WriteLine();
        Console.WriteLine("ДЕЙСТВИЯ В ИГРЕ (вызывают функции клиента — запускает владелец):");
        Console.WriteLine(ActCommands.Usage);
        Console.WriteLine(RepairCommand.Usage);
        Console.WriteLine("  key <клавиша> [--wait с]  нажать клавишу в окне клиента, как кликер (F1, 3, Ctrl+2); через 5 с — успеть переключиться в игру");
        Console.WriteLine("  cdfind [pet-food|potion-hp|potion-mp]  использовать предмет и 15 с искать поле его перезарядки («до/после»)");
        Console.WriteLine();
        Console.WriteLine("ПЕРЕНОС НА НОВЫЙ КЛИЕНТ (только чтение; правит файл профиля):");
        Console.Write(Port.PortCommand.Usage);
        Console.WriteLine(Port.PortCommand.StepList);
    }

    private static int Memory(GameProcess game)
    {
        if (new ProcessInspector(game).QueryFreeMemory() is not FreeMemory free)
        {
            Console.Error.WriteLine("❌ Windows не ответила (VirtualQueryEx)");
            return 2;
        }

        Console.WriteLine($"Свободно у игры: {free.TotalMb} МБ, самый большой кусок подряд: {free.Largest / 1024} КБ");
        Console.WriteLine($"Бот перезапустит клиент сразу при < {GameMemoryGuard.CriticalTotal >> 20} МБ или куске < {GameMemoryGuard.CriticalLargest >> 10} КБ, "
                          + $"в свободный момент — при < {GameMemoryGuard.LowTotal >> 20} МБ");
        return 0;
    }

    private static int MemoryMap(GameProcess game, string[] args)
    {
        var inspector = new ProcessInspector(game);
        var regions = inspector.Regions().ToList();
        var files = new System.Collections.Generic.Dictionary<uint, string>();
        foreach (var r in regions.Where(r => r.State != MemoryRegion.Free && r.Type != MemoryRegion.Private))
        {
            if (!files.ContainsKey(r.AllocationBase))
                files[r.AllocationBase] = inspector.MappedFileName(r.Start) ?? "";
        }

        string Kind(MemoryRegion r) => r.State == MemoryRegion.Free ? "free"
            : r.Type == MemoryRegion.Image ? "image" : r.Type == MemoryRegion.Mapped ? "mapped" : "private";

        var path = args.FirstOrDefault(a => a.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase));
        if (path is not null)
        {
            using var w = new System.IO.StreamWriter(path, false, new System.Text.UTF8Encoding(false));
            w.WriteLine("start\tallocBase\tsize\tkind\tstate\tprotect\tfile\thead");
            var head = new byte[0x40];
            foreach (var r in regions)
            {
                var state = r.State == MemoryRegion.Commit ? "commit" : r.State == MemoryRegion.Reserve ? "reserve" : "free";
                // Начало выделения: заголовок кучи Windows (сигнатура 0xFFEEFFEE на +8) или чужой распределитель
                var start = r.Start == r.AllocationBase && r.State == MemoryRegion.Commit && r.Type == MemoryRegion.Private
                            && game.TryRead(r.Start, head, head.Length)
                    ? BitConverter.ToString(head).Replace("-", "")
                    : "";
                w.WriteLine($"{r.Start:X8}\t{r.AllocationBase:X8}\t{r.Size}\t{Kind(r)}\t{state}\t{r.Protect:X}\t"
                            + (files.TryGetValue(r.AllocationBase, out var f) ? f : "") + "\t" + start);
            }
        }

        Console.WriteLine($"Участков: {regions.Count}");
        Console.WriteLine("вид        занято (commit)   отгорожено (reserve)");
        foreach (var g in regions.Where(r => r.State != MemoryRegion.Free).GroupBy(Kind).OrderBy(g => g.Key))
            Console.WriteLine($"{g.Key,-8} {g.Where(r => r.State == MemoryRegion.Commit).Sum(r => r.Size) >> 20,10} МБ "
                              + $"{g.Where(r => r.State == MemoryRegion.Reserve).Sum(r => r.Size) >> 20,16} МБ");
        Console.WriteLine($"свободно {regions.Where(r => r.State == MemoryRegion.Free).Sum(r => r.Size) >> 20,10} МБ");
        if (path is not null)
            Console.WriteLine($"Карта сохранена: {System.IO.Path.GetFullPath(path)}");
        return 0;
    }

    // Кучи Windows игры: список из PEB (x86: +0x18 ProcessHeap, +0x88 NumberOfHeaps, +0x90 ProcessHeaps) плюс адреса
    // из аргументов (кучи видны в memmap: сигнатура сегмента 0xFFEEFFEE). У _HEAP x86: +0x40 Flags, +0x60 EEFFEEFF
    private static int Heaps(GameProcess game, string[] args)
    {
        if (new ProcessInspector(game).PebAddress() is not uint peb)
        {
            Console.Error.WriteLine("❌ PEB не прочитать");
            return 2;
        }

        var processHeap = game.ReadUInt32(peb + 0x18);
        var count = game.ReadUInt32(peb + 0x88);
        var max = game.ReadUInt32(peb + 0x8C);
        var list = game.ReadUInt32(peb + 0x90);
        Console.WriteLine($"PEB {peb:X8}, куча процесса {processHeap:X8}, куч {count} (места на {max}), список {list:X8}");
        var heaps = new System.Collections.Generic.List<uint>();
        for (var i = 0u; i < Math.Min(Math.Max(count, 8u), 64u); i++)
            heaps.Add(game.ReadUInt32(list + i * 4));
        heaps.AddRange(args.Where(a => a.StartsWith("0x")).Select(a => Convert.ToUInt32(a.Substring(2), 16)));

        foreach (var heap in heaps.Where(h => h != 0).Distinct())
        {
            var raw = new byte[0x100];
            if (!game.TryRead(heap, raw, raw.Length) || BitConverter.ToUInt32(raw, 0x60) != 0xEEFFEEFF)
            {
                Console.WriteLine($"{heap:X8}: не куча (нет EEFFEEFF на +0x60)");
                continue;
            }

            // Дальше Flags раскладку _HEAP не проверяли — не печатаем, чтобы не вводить в заблуждение
            var flags = BitConverter.ToUInt32(raw, 0x40);
            Console.WriteLine($"{heap:X8}{(heap == processHeap ? " (процесса)" : "")}: Flags {flags:X}"
                              + $"{((flags & 1) != 0 ? " NO_SERIALIZE" : "")}{((flags & 2) != 0 ? " GROWABLE" : "")}{((flags & 0x1000) != 0 ? " (HeapCreate)" : "")}");
        }

        return 0;
    }

    private static int MemoryWatch(GameProcess game)
    {
        Console.Title = $"Память игры {game.Pid}";
        using var process = Process.GetProcessById(game.Pid);
        var started = DateTime.Now;
        FreeMemory? first = null;
        long firstUsed = 0;

        Console.WriteLine($"Клиент {game.Pid}. Бот перезапустит клиент при свободных < {GameMemoryGuard.LowTotal >> 20} МБ. Ctrl+C — выход");
        Console.WriteLine("время      свободно      изм.     кусок подряд   занято игрой   изм.    темп       хватит");
        while (!game.HasExited)
        {
            if (new ProcessInspector(game).QueryFreeMemory() is FreeMemory free)
            {
                process.Refresh();
                var used = process.PrivateMemorySize64 >> 20;
                if (first is null)
                {
                    first = free;
                    firstUsed = used;
                }

                var change = free.TotalMb - first.Value.TotalMb;
                var minutes = (DateTime.Now - started).TotalMinutes;
                // Темп — с запуска консоли; первые полминуты он ещё ничего не значит
                var rate = minutes >= 0.5 ? change / minutes : double.NaN;
                var left = rate < -0.1 ? TimeSpan.FromMinutes((free.TotalMb - (GameMemoryGuard.LowTotal >> 20)) / -rate) : (TimeSpan?)null;

                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {free.TotalMb,6} МБ  {change,+6:+0;-0;0} МБ  {free.Largest >> 20,8} МБ  "
                                  + $"{used,9} МБ  {used - firstUsed,+6:+0;-0;0} МБ  "
                                  + (double.IsNaN(rate) ? "    …     " : $"{rate,5:+0.0;-0.0;0} МБ/мин")
                                  + (left is { } l ? $"  ≈ {(int)l.TotalHours} ч {l.Minutes:00} мин" : ""));
            }

            System.Threading.Thread.Sleep(1000);
        }

        Console.WriteLine("Клиент игры закрыт");
        return 0;
    }

    // Сторож клиента рядом с exe игры: путь, размер, дата, sha256 и сверка с эталоном профиля. Игру запускать не
    // обязательно — файл на диске. После обновления игры: смотрим цифры здесь и вписываем новый sha256 в профиль,
    // когда файл разобран.
    private static int Protector(string[] args)
    {
        var profile = LoadProfile(args);
        var spec = profile.Data.Protector;
        if (spec is not { IsConfigured: true })
            Console.WriteLine($"⚠️ В профиле «{profile.Id}» эталон сторожа не задан (protector.sha256 пуст) — сверять не с чем");

        // exe игры: путь из настроек сервера или файл клиента у запущенного процесса
        var gamePath = args.FirstOrDefault(a => a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                                                && !a.Equals("Notes.Probe.exe", StringComparison.OrdinalIgnoreCase));
        if (gamePath is null)
        {
            var clients = ClientList.Build(new SystemClientSource(profile.Data));
            gamePath = clients.Select(c => c.ExePath).FirstOrDefault(p => p is not null)
                       ?? throw new InvalidOperationException("Клиент игры не найден: укажите путь к exe или запустите игру");
        }

        var path = ProtectorCheck.Resolve(gamePath);
        Console.WriteLine($"Сервер:   {profile.Name}");
        Console.WriteLine($"exe игры: {gamePath}");
        Console.WriteLine($"сторож:   {path}");
        if (spec is { IsConfigured: true })
            Console.WriteLine($"эталон:   {spec.Sha256}");

        var (state, file) = ProtectorCheck.Check(gamePath, spec);
        if (file is not null)
            Console.WriteLine($"файл:     {file.Length} байт, изменён {file.Modified:yyyy-MM-dd HH:mm}, sha256 {file.Sha256}");

        Console.WriteLine(state switch
        {
            ProtectorState.Known => "✅ файл тот же, что разбирали",
            ProtectorState.Changed => "⚠️ файл обновился — эту версию не разбирали; после разбора впишите sha256 в профиль",
            ProtectorState.Missing => "❌ файла нет по пути",
            ProtectorState.Unreadable => "❌ файл не читается",
            _ => "— в профиле нет эталона, сверять не с чем",
        });
        return state is ProtectorState.Known or ProtectorState.NotConfigured ? 0 : 3;
    }

    private static int Attach(string[] args)
    {
        var profile = LoadProfile(args);
        using var game = OpenClient(args);
        var data = profile.Data;
        Console.WriteLine($"Сервер:   {profile.Name}");
        Console.WriteLine($"Процесс:  {game.ProcessName} PID {game.Pid}, модуль 0x{game.MainModuleBase:X8} ({game.MainModuleSize / 1024} КБ)");

        var found = BasePointerSearch.Find(game, game.MainModuleBase);
        Console.WriteLine($"база      = [модуль + 0x{found.Address - game.MainModuleBase:X}] — код читает её {found.Reads} раз "
                          + $"(следующая переменная [модуль + 0x{found.Second - game.MainModuleBase:X}] — {found.SecondReads})");
        var gameAddress = new GameRoots(game, found.Address, data).Game();
        Console.WriteLine($"game      = 0x{gameAddress:X8}");

        var pers = game.ReadUInt32(gameAddress + data.Host.Struct);
        Console.WriteLine($"персонаж  = 0x{pers:X8}, vtable 0x{game.ReadUInt32(pers):X8}");
        Console.WriteLine($"ник       = {game.ReadUnicodeString(game.ReadUInt32(pers + data.Host.NamePointer))}");
        return 0;
    }

    private static int SigCheck(string[] args)
    {
        var profile = LoadProfile(args);
        using var game = OpenClient(args);
        var resolver = new FunctionResolver(game, game.MainModuleBase);

        Console.WriteLine($"{profile.Name}, PID {game.Pid}");
        var failed = 0;
        foreach (var location in resolver.ResolveAll(profile.Data))
        {
            var mark = location.Status switch
            {
                FunctionStatus.Found => "✅",
                FunctionStatus.Relocated => "⚠️",
                _ => "❌",
            };
            if (!location.IsUsable)
                failed++;

            var signature = profile.Data.Functions[location.Name].Signature;
            var unique = signature is null ? "" : $", в коде совпадений: {Count(resolver.FindEverywhere(signature).Count)}";
            Console.WriteLine($"{mark} {location.Name,-24} 0x{location.Address:X8}  {location.Details}{unique}");
        }

        Console.WriteLine(failed == 0 ? "Все функции на месте." : $"Не найдено/неоднозначно: {failed}");
        return failed == 0 ? 0 : 3;
    }

    // Меньше — сигнатура хрупкая: легко совпадёт с чужим кодом в обновлённом клиенте
    private const int MinFixedBytes = 10;

    private static string Count(int n) => n >= 16 ? "16+" : n.ToString();

    /// <summary>
    /// Для каждой функции профиля (по адресу из профиля) подбирает самую короткую сигнатуру от 12 байт,
    /// которая в коде клиента встречается ровно один раз.
    /// </summary>
    private static int SigMake(string[] args)
    {
        var profile = LoadProfile(args);
        using var game = OpenClient(args);
        var resolver = new FunctionResolver(game, game.MainModuleBase);

        foreach (var entry in profile.Data.Functions)
        {
            var (name, function) = (entry.Key, entry.Value);
            var address = game.MainModuleBase + function.Rva;
            var code = game.ReadBytes(address, 96);

            if (function.Signature is { } old && !old.Matches(code))
            {
                Console.WriteLine($"❌ {name}: по адресу 0x{address:X8} старая сигнатура не совпала — пропускаю");
                continue;
            }

            Signature? unique = null;
            for (var length = 12; length <= 64 && unique is null; length += 4)
            {
                var candidate = SignatureBuilder.FromCode(code, length, game.MainModuleBase, game.MainModuleSize);
                var hits = resolver.FindEverywhere(candidate);
                if (candidate.FixedCount >= MinFixedBytes && hits.Count == 1 && hits[0] == address)
                    unique = candidate;
            }

            Console.WriteLine(unique is null
                ? $"❌ {name}: уникальной сигнатуры до 64 байт не нашлось"
                : $"\"{name}\": \"{unique}\"");
        }

        return 0;
    }

    private static int Rename(string[] args)
    {
        var profile = LoadProfile(args);
        var clients = ClientList.Build(new SystemClientSource(profile.Data));
        if (clients.Count == 0)
        {
            Console.WriteLine("❌ Клиенты не найдены");
            return 1;
        }

        var failed = 0;
        foreach (var client in clients)
        {
            var before = NativeWindows.GetTitle(client.Window);
            NativeWindows.SetTitle(client.Window, client.WindowTitle);
            var after = NativeWindows.GetTitle(client.Window);
            var ok = after == client.WindowTitle;
            failed += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "✅" : "❌")} PID {client.Pid}: «{before}» → «{after}»");
        }

        return failed == 0 ? 0 : 5;
    }

    private static int Key(string[] args)
    {
        if (args.Length == 0 || !KeyStroke.TryParse(args[0], out var key))
        {
            Console.Error.WriteLine("Клавиша: F1…F24, 0…9, A…Z, Num0…Num9, Space, Esc, Tab, ←↑→↓…, можно с Ctrl+, Alt+, Shift+");
            return 1;
        }

        var rest = args.Skip(1).ToArray();
        var at = Array.IndexOf(rest, "--wait");
        var wait = at >= 0 && at + 1 < rest.Length && int.TryParse(rest[at + 1], out var w) ? Math.Max(0, w) : 5;
        var pid = ClientPid(rest.Where((_, i) => i != at + 1 || at < 0).ToArray());
        var keys = new WindowKeys(pid);
        if (keys.Window == IntPtr.Zero)
        {
            Console.Error.WriteLine($"❌ PID {pid}: окно игры не найдено");
            return 2;
        }

        Console.WriteLine($"Клиент PID {pid} «{NativeWindows.GetTitle(keys.Window)}»: нажму {key} через {wait} с");
        for (var left = wait; left > 0; left--)
        {
            Console.Write($"{left}… ");
            System.Threading.Thread.Sleep(1000);
        }

        var active = keys.IsActive;
        var result = keys.Press(key);
        Console.WriteLine();
        Console.WriteLine(result.Ok
            ? $"✅ {key} отправлена, окно игры было {(active ? "активным" : "в фоне")}. Сработала ли — смотрите в игре"
            : $"❌ {result.Details}");
        return result.Ok ? 0 : 3;
    }

    private static int WithClient(string[] args, Func<ServerProfile, GameProcess, int> command)
    {
        var profile = LoadProfile(args);
        using var game = OpenClient(args);
        return command(profile, game);
    }

    private static ServerProfile LoadProfile(string[] args)
    {
        var index = Array.IndexOf(args, "--server");
        var id = index >= 0 && index + 1 < args.Length ? args[index + 1] : "pwclassic136";
        return ProfileCatalog.Default().Load(id);
    }

    internal static GameProcess OpenClient(string[] args, GameProcessRights rights = GameProcessRights.Read)
        => GameProcess.Open(ClientPid(args), rights);

    private static int ClientPid(string[] args)
    {
        // Число среди аргументов — PID, только если это запущенный клиент (у scanint числа — искомые значения)
        var clients = NativeWindows.FindClientProcesses();
        var pidArg = args.TakeWhile(a => a != "--server").Select(a => int.TryParse(a, out var n) ? n : -1).FirstOrDefault(clients.Contains);
        return pidArg > 0
            ? pidArg
            : clients.Count > 0 ? clients[0] : throw new InvalidOperationException("Клиент игры не найден: нет окна «ElementClient Window»");
    }
}
