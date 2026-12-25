using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.GameFiles;

/// <summary>
/// Иконки скиллов. Картинки — набор iconlist_skill из surfaces.pck (<see cref="IconAtlas"/>). Какая картинка у какого скилла,
/// знает только сама игра: у каждого скилла есть описание в библиотеке скиллов клиента (elementskill*.dll) — таблица методов,
/// номер скилла, …, указатель на имя файла иконки «….dds». Описания — объекты в данных библиотеки, игра заполняет их, загружая
/// библиотеку, поэтому читаем память процесса: сразу после запуска клиента, ещё до входа в мир.
/// <para>
/// Где в описании номер, бот находит сам, как базу (<see cref="BasePointerSearch"/>): берёт все указатели на «.dds» в данных
/// библиотеки и смотрит, на каком расстоянии от них лежит номер — сразу за указателем в постоянные данные (таблицей методов),
/// 1..65535. Верное расстояние даёт больше всех разных номеров: у Comeback 1.3.6 и 1.4.6 и PW Classic это −0x10 (номер +4,
/// иконка +0x14), в 3–6 раз больше следующего.
/// </para>
/// <para>
/// Там же — тип скилла (атака, бафф, проклятие): байт +0x1C описания, то есть номер + 0x18. Так его читает функция библиотеки
/// GNET::ElementSkill::GetType (экспорт по имени) — у всех трёх серверов «return *(char*)(описание + 0x1c)».
/// </para>
/// <para>
/// У «Обычной атаки» (<see cref="CombatSettings.NormalAttack"/>) описания нет — она не скилл. Её меч игра рисует на панели
/// действий: набор iconlist_action, файл «普通攻击.dds» («обычная атака»), одинаковый у всех трёх серверов.
/// </para>
/// </summary>
public sealed class SkillIcons
{
    /// <summary>Начало имени библиотеки скиллов: elementskill.dll, ElementSkill_test.dll, ElementSkill2.dll.</summary>
    public const string Library = "elementskill";

    private static readonly Encoding Gbk = Encoding.GetEncoding(936);
    private const int MaxSkillId = 0xFFFF;
    private const int MaxFileName = 128;
    // Насколько далеко от указателя на иконку искать номер
    private const int Reach = 0x40;
    // Второе по числу скиллов расстояние должно отставать хотя бы вдвое — иначе неясно, где номер
    private const int MinLead = 2;
    // Тип скилла — от номера в описании (номер +4, тип +0x1C)
    private const int KindFromId = 0x18;
    private const string NormalAttackIcon = "普通攻击.dds";

    private readonly Dictionary<int, string> _files;
    private readonly Dictionary<int, SkillKind> _kinds;
    private readonly Dictionary<int, uint> _stubs;
    private readonly IconAtlas _atlas;
    private readonly IconImage? _normalAttack;

    internal SkillIcons(Dictionary<int, string> files, Dictionary<int, SkillKind> kinds, IconAtlas atlas, IconImage? normalAttack = null,
        Dictionary<int, uint>? stubs = null)
    {
        _files = files;
        _kinds = kinds;
        _stubs = stubs ?? [];
        _atlas = atlas;
        _normalAttack = normalAttack;
    }

    public static SkillIcons Empty { get; } = new(new Dictionary<int, string>(), new Dictionary<int, SkillKind>(), IconAtlas.Empty);

    /// <summary>Тип скилла из его описания; <see cref="SkillKind.Unknown"/> — описания нет.</summary>
    public SkillKind KindOf(int skillId) => _kinds.TryGetValue(skillId, out var kind) ? kind : SkillKind.Unknown;

    /// <summary>Адрес описания скилла в памяти клиента (+0 — таблица методов, +4 — номер), и невыученного; 0 — не нашли.</summary>
    public uint StubOf(int skillId) => _stubs.TryGetValue(skillId, out var stub) ? stub : 0;

    /// <summary>Номера всех скиллов, у которых нашлось описание.</summary>
    public IEnumerable<int> Ids => _stubs.Keys;

    /// <summary>У скольких скиллов нашлась картинка.</summary>
    public int Count => _files.Count(f => _atlas.Contains(f.Value));

    /// <summary>Имя файла иконки скилла из его описания («治疗宠物.dds»); null — описания нет.</summary>
    public string? FileOf(int skillId) => _files.TryGetValue(skillId, out var file) ? file : null;

    public IconImage? Get(int skillId) => skillId == CombatSettings.NormalAttack ? _normalAttack
        : FileOf(skillId) is { } file ? _atlas.Get(file) : null;

    /// <summary>Меч «Обычной атаки» с панели действий игры; null — набора действий нет.</summary>
    public static IconImage? NormalAttackImage(string gameDirectory, PckFormat format)
        => IconAtlas.LoadFromGameDirectory(gameDirectory, "action", format, out _).Get(NormalAttackIcon);

    /// <summary>
    /// Описания скиллов из памяти клиента и картинки из его папки. Не получилось — <see cref="Empty"/> и причина в
    /// <paramref name="problem"/>.
    /// </summary>
    public static SkillIcons Load(GameProcess game, ProfileData profile, out string? problem)
    {
        var files = new Dictionary<int, string>();
        var kinds = new Dictionary<int, SkillKind>();
        var stubs = new Dictionary<int, uint>();
        foreach (var library in game.ModuleBasesStartingWith(Library))
        {
            foreach (var stub in ReadStubs(game, library))
            {
                if (files.ContainsKey(stub.Key))
                    continue;
                files[stub.Key] = stub.Value.File;
                kinds[stub.Key] = stub.Value.Kind;
                stubs[stub.Key] = stub.Value.Address;
            }
        }

        if (files.Count == 0)
        {
            problem = $"описания скиллов в {Library}*.dll не узнаны";
            return Empty;
        }

        // Картинок нет — типы скиллов всё равно нужны (на кого жать скилл пета)
        var directory = Path.GetDirectoryName(game.MainModulePath)!;
        var atlas = IconAtlas.LoadFromGameDirectory(directory, "skill", profile.GameFiles.Pck, out problem);
        return new SkillIcons(files, kinds, atlas.Count == 0 ? IconAtlas.Empty : atlas, NormalAttackImage(directory, profile.GameFiles.Pck), stubs);
    }

    /// <summary>Номер скилла → имя файла иконки по описаниям в данных библиотеки; не узнали, где номер, — пусто.</summary>
    internal static Dictionary<int, string> ReadFiles(IMemory memory, uint library)
        => ReadStubs(memory, library).ToDictionary(s => s.Key, s => s.Value.File);

    /// <summary>Описание скилла: файл иконки, тип и где оно в памяти (таблица методов — перед номером).</summary>
    internal readonly record struct Stub(string File, SkillKind Kind, uint Address);

    /// <summary>Номер скилла → иконка и тип по описаниям в данных библиотеки; не узнали, где номер, — пусто.</summary>
    internal static Dictionary<int, Stub> ReadStubs(IMemory memory, uint library)
    {
        var (icons, isConstant) = IconPointers(memory, library);

        // Номер на расстоянии shift от указателя на иконку; у одного скилла бывает несколько описаний — берём первое
        Dictionary<int, Stub> FilesAt(int shift)
        {
            var files = new Dictionary<int, Stub>();
            foreach (var (bytes, start, at, file) in icons)
            {
                var id = at + shift;
                if (id < 4 || id + 4 > bytes.Length)
                    continue;
                var skill = BitConverter.ToInt32(bytes, id);
                if (skill is > 0 and <= MaxSkillId && !files.ContainsKey(skill) && isConstant(BitConverter.ToUInt32(bytes, id - 4)))
                    files[skill] = new Stub(file, id + KindFromId < bytes.Length ? (SkillKind)bytes[id + KindFromId] : SkillKind.Unknown, start + (uint)id - 4);
            }

            return files;
        }

        var ranked = Enumerable.Range(-Reach / 4, Reach / 2 + 1).Select(k => k * 4).Where(shift => shift != 0)
            .Select(FilesAt).OrderByDescending(f => f.Count).Take(2).ToList();
        return ranked.Count > 0 && ranked[0].Count > 0 && (ranked.Count < 2 || ranked[1].Count * MinLead <= ranked[0].Count)
            ? ranked[0]
            : new Dictionary<int, Stub>();
    }

    /// <summary>
    /// Указатели на имена файлов «….dds» в изменяемых данных библиотеки (где именно и какой файл) и проверка «адрес — в её
    /// постоянных данных» (таблицы методов, строки). Так ищутся описания скиллов и состояний (<see cref="BuffCatalog"/>).
    /// </summary>
    internal static (List<(byte[] Bytes, uint Start, int At, string File)> Icons, Func<uint, bool> IsConstant) IconPointers(IMemory memory, uint library)
    {
        var sections = ModuleSections.Read(memory, library)
            .Where(s => !s.IsCode && s.Size > 0)
            .Select(s => (s.Address, s.IsWritable, Bytes: ModuleSections.ReadRegion(memory, s.Address, s.Size)))
            .ToList();
        var constants = sections.Where(s => !s.IsWritable).ToList();

        byte[]? Constant(uint address, out int at)
        {
            foreach (var s in constants)
            {
                if (address >= s.Address && address - s.Address < (uint)s.Bytes.Length)
                {
                    at = (int)(address - s.Address);
                    return s.Bytes;
                }
            }

            at = 0;
            return null;
        }

        string? IconFile(uint pointer)
        {
            if (Constant(pointer, out var at) is not { } text)
                return null;
            var end = Array.IndexOf(text, (byte)0, at, Math.Min(MaxFileName, text.Length - at));
            var file = end > at ? Gbk.GetString(text, at, end - at) : "";
            return file.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) ? file : null;
        }

        var icons = new List<(byte[] Bytes, uint Start, int At, string File)>();
        foreach (var (start, _, bytes) in sections.Where(s => s.IsWritable))
        {
            for (var i = 0; i + 4 <= bytes.Length; i += 4)
            {
                if (IconFile(BitConverter.ToUInt32(bytes, i)) is { } file)
                    icons.Add((bytes, start, i, file));
            }
        }

        return (icons, address => Constant(address, out _) is not null);
    }
}
