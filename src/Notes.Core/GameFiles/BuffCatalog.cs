using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.GameFiles;

/// <summary>Баф или дебаф в справочнике клиента: номер (как в памяти) и название.</summary>
public sealed record BuffInfo(int Id, string Name);

/// <summary>
/// Бафы и дебафы клиента — значки над портретом: номер → название и иконка.
/// <para>
/// Названия — element\configs.pck → configs\buff_str.txt (UTF-16), строки <c>17  "Кровотечение↵Описание…"</c>: первая строка в
/// кавычках — название. У PW Classic файл есть и в configs2.pck — его номера главнее (клиент открывает его первым).
/// </para>
/// <para>
/// Иконки — набор iconlist_state из surfaces.pck (<see cref="IconAtlas"/>). Какая картинка у какого номера, знает библиотека
/// скиллов клиента (elementskill*.dll): там на каждое состояние объект {таблица методов, номер, указатель на название, указатель
/// на «….dds»}, игра заполняет их при загрузке библиотеки — читаем память процесса, как описания скиллов (<see cref="SkillIcons"/>).
/// Объекты состояний — одного класса: у всех одна таблица методов, по ней их и отличаем от прочих указателей на «.dds».
/// </para>
/// </summary>
public sealed class BuffCatalog
{
    private static readonly string[] Archives = ["configs.pck", "configs2.pck"];
    private static readonly Regex Line = new("^\\s*(\\d+)\\s+\"([^\"\\r\\n]*)", RegexOptions.Multiline | RegexOptions.Compiled);
    private const int MaxId = 0xFFFF;
    // Описание состояния от указателя на иконку: таблица методов −12, номер −8, название −4
    private const int TableFromIcon = 12;
    private const int IdFromIcon = 8;
    private const int NameFromIcon = 4;

    private readonly Dictionary<int, string> _names;
    private readonly Dictionary<int, string> _files;
    private readonly IconAtlas _atlas;

    internal BuffCatalog(Dictionary<int, string> names, Dictionary<int, string> files, IconAtlas atlas)
    {
        _names = names;
        _files = files;
        _atlas = atlas;
        All = names.OrderBy(n => n.Key).Select(n => new BuffInfo(n.Key, n.Value)).ToList();
    }

    public static BuffCatalog Empty { get; } = new([], [], IconAtlas.Empty);

    /// <summary>Все бафы и дебафы по номеру.</summary>
    public IReadOnlyList<BuffInfo> All { get; }

    /// <summary>У скольких номеров нашлась картинка.</summary>
    public int IconCount => _files.Count(f => _atlas.Contains(f.Value));

    /// <summary>Название; номера в файле нет — null.</summary>
    public string? Name(int id) => _names.TryGetValue(id, out var name) ? name : null;

    /// <summary>Имя файла иконки из описания состояния («流血.dds»); описания нет — null.</summary>
    public string? FileOf(int id) => _files.TryGetValue(id, out var file) ? file : null;

    /// <summary>Иконка; не нашлась — null.</summary>
    public IconImage? Icon(int id) => FileOf(id) is { } file ? _atlas.Get(file) : null;

    /// <summary>
    /// Названия из папки клиента, иконки — из памяти его библиотеки скиллов и surfaces.pck. Что не получилось — в
    /// <paramref name="problem"/> (без иконок справочник всё равно годен).
    /// </summary>
    public static BuffCatalog Load(GameProcess game, ProfileData profile, out string? problem)
    {
        var directory = Path.GetDirectoryName(game.MainModulePath)!;
        var names = LoadNames(directory, profile.GameFiles.Pck, out problem);
        if (names.Count == 0)
            return Empty;

        var files = new Dictionary<int, string>();
        try
        {
            foreach (var library in game.ModuleBasesStartingWith(SkillIcons.Library))
                foreach (var pair in ReadIconFiles(game, library))
                    if (!files.ContainsKey(pair.Key))
                        files[pair.Key] = pair.Value;
        }
        // Клиент закрылся посреди чтения — справочник и без иконок годен
        catch (Exception e) when (e is MemoryAccessException or InvalidOperationException or Win32Exception)
        {
            problem = "иконки: " + e.Message;
        }

        if (files.Count == 0)
        {
            problem ??= $"иконки: описания состояний в {SkillIcons.Library}*.dll не узнаны";
            return new BuffCatalog(names, files, IconAtlas.Empty);
        }

        var atlas = IconAtlas.LoadFromGameDirectory(directory, "state", profile.GameFiles.Pck, out var atlasProblem);
        if (atlasProblem is not null)
            problem = "иконки: " + atlasProblem;
        return new BuffCatalog(names, files, atlas);
    }

    internal static Dictionary<int, string> LoadNames(string directory, PckFormat format, out string? problem)
    {
        problem = "Не найдены configs.pck/configs2.pck в " + directory;
        var names = new Dictionary<int, string>();
        foreach (var archive in Archives)
        {
            var path = Path.Combine(directory, archive);
            if (!File.Exists(path))
                continue;

            try
            {
                if (PckArchive.ReadFile(path, "\\buff_str.txt", format) is not { } data)
                {
                    if (names.Count == 0)
                        problem = $"В {archive} нет buff_str.txt";
                    continue;
                }

                foreach (var pair in ParseNames(Encoding.Unicode.GetString(data)))
                    names[pair.Key] = pair.Value;
                problem = null;
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                if (names.Count == 0)
                    problem = $"{archive}: {e.Message}";
            }
        }

        return names;
    }

    /// <summary>Номер → название (первая строка в кавычках); пустые названия пропускаем.</summary>
    internal static Dictionary<int, string> ParseNames(string text)
    {
        var names = new Dictionary<int, string>();
        foreach (Match match in Line.Matches(text))
        {
            var name = match.Groups[2].Value.Trim();
            if (int.TryParse(match.Groups[1].Value, out var id) && name.Length > 0)
                names[id] = name;
        }

        return names;
    }

    /// <summary>Номер состояния → имя файла иконки по описаниям в данных библиотеки; не узнали — пусто.</summary>
    internal static Dictionary<int, string> ReadIconFiles(IMemory memory, uint library)
    {
        var (icons, isConstant) = SkillIcons.IconPointers(memory, library);
        var byTable = new Dictionary<uint, Dictionary<int, string>>();
        foreach (var (bytes, _, at, file) in icons)
        {
            if (at < TableFromIcon)
                continue;
            var table = BitConverter.ToUInt32(bytes, at - TableFromIcon);
            var id = BitConverter.ToInt32(bytes, at - IdFromIcon);
            if (id is <= 0 or > MaxId || !isConstant(table) || !isConstant(BitConverter.ToUInt32(bytes, at - NameFromIcon)))
                continue;
            if (!byTable.TryGetValue(table, out var files))
                byTable[table] = files = new Dictionary<int, string>();
            if (!files.ContainsKey(id))
                files[id] = file;
        }

        return byTable.Values.OrderByDescending(f => f.Count).FirstOrDefault() ?? new Dictionary<int, string>();
    }
}
