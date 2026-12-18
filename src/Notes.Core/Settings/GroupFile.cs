using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace Notes.Core.Settings;

/// <summary>Группа персонажей: номер, сервер (id профиля), ники (первый — лидер) и «ждать вылетевшего» в минутах.</summary>
public sealed class GroupInfo
{
    public int Id { get; set; }
    public string Server { get; set; } = "";
    public List<string> Members { get; set; } = [];
    public int WaitMinutes { get; set; } = 10;

    /// <summary>Сам возвращать лидерство выбранному лидеру (после вылета игра отдаёт его другому). Выключено — только по «лидером».</summary>
    public bool KeepLeader { get; set; } = true;

    public GroupInfo Copy() => new() { Id = Id, Server = Server, Members = [.. Members], WaitMinutes = WaitMinutes, KeepLeader = KeepLeader };
}

/// <summary>
/// Группы окна (groups.json в папке бота, рядом с tabs.json): пишет только окно. Нет файла или испорчен — групп нет.
/// Группа помнит персонажей (ники), а не вкладки: переживает закрытие окна и вкладки.
/// </summary>
public sealed class GroupFile(string folder)
{
    public const string FileName = "groups.json";

    private sealed class FileData
    {
        public List<GroupInfo> Groups { get; set; } = [];
    }

    public string Path { get; } = System.IO.Path.Combine(folder, FileName);

    public IReadOnlyList<GroupInfo> Load(out string? problem)
    {
        var data = JsonFile.Load(Path, text => JsonConvert.DeserializeObject<FileData>(text) ?? new FileData(), () => new FileData(), out problem);
        // Битая запись (нет ников, меньше двух) группой не считается
        return data.Groups.Where(g => g is { Members.Count: >= 2 } && g.Id > 0 && g.Members.All(m => !string.IsNullOrWhiteSpace(m))).ToList();
    }

    /// <summary>Сохранить; не вышло — причина (окно пишет её в лог и работает дальше).</summary>
    public string? TrySave(IReadOnlyList<GroupInfo> groups)
    {
        try
        {
            JsonFile.Save(Path, JsonConvert.SerializeObject(new FileData { Groups = groups.ToList() }, Formatting.Indented));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }
}
