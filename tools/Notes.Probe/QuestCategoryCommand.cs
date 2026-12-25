using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.GameFiles;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Probe;

/// <summary>
/// Категории заданий (разделы окна «Задания») — сверить с окном игры: все разделы с числом заданий и примерами, принятые и
/// доступные по разделам, карточки по номеру или части названия. questcat [ID... | часть названия]
/// </summary>
internal static class QuestCategoryCommand
{
    public static int Run(ServerProfile profile, GameProcess game, string[] args)
    {
        var q = profile.Data.Quests;
        if (q.Category == 0)
        {
            Console.Error.WriteLine($"❌ {profile.Name}: категории заданий нет в профиле (quests.category)");
            return 1;
        }
        var strings = UiStrings.LoadFromGameDirectory(Path.GetDirectoryName(game.MainModulePath)!, profile.Data.GameFiles.Pck, out var problem);
        if (problem is not null)
            Console.WriteLine("⚠️ " + problem);
        var reader = new WorldReader(game, GameRoots.Find(game, game.MainModuleBase, profile.Data), profile.Data);
        QuestCard? Named(QuestCard? card)
            => card?.Category is { } c ? card with { Category = c.Named(strings, q.CategoryNames, q.CategoryColors) } : card;
        string Text(QuestCategory? c) => c is null ? "—" : $"{c.Id} «{c.Name}» {c.Color}";

        // Все записи: верхние — по разделам; у подзаданий — родитель сходится с деревом и свой номер против номера верхнего
        var templates = reader.QuestTemplates().ToList();
        var top = new List<(int Id, uint Address, int Category)>();
        int parentsOk = 0, parentsBad = 0, ownDiffers = 0;
        foreach (var (id, address, parent) in templates)
        {
            game.TryReadUInt32(address + q.Category, out var own);
            if (parent == 0)
            {
                top.Add((id, address, (int)own));
                continue;
            }
            if (q.Parent != 0 && game.TryReadUInt32(address + q.Parent, out var up) && up == parent) parentsOk++; else parentsBad++;
            if (reader.ReadQuestCard(address)?.Category?.Id is { } inherited && inherited != own)
                ownDiffers++;
        }
        Console.WriteLine($"Записей: {templates.Count}, верхних: {top.Count}; родитель подзадания сходится: {parentsOk}, нет: {parentsBad}; "
                          + $"свой номер подзадания не как у верхнего: {ownDiffers}");
        Console.WriteLine("Разделы по порядку окна (все задания верхнего уровня):");
        foreach (var group in top.GroupBy(t => t.Category).OrderBy(g => g.Key))
        {
            var category = new QuestCategory(group.Key).Named(strings, q.CategoryNames, q.CategoryColors);
            // Название с кодом цвета: сверить, свой ли цвет у задания или раздела
            var colors = group.Select(t => game.ReadUnicodeString(t.Address + q.Name, 32)).Where(n => n.Length >= 7 && n[0] == '^')
                .GroupBy(n => n.Substring(1, 6).ToUpperInvariant()).OrderByDescending(g => g.Count()).Select(g => $"#{g.Key} ×{g.Count()}").ToList();
            var examples = group.Take(3).Select(t => $"{t.Id} «{reader.ReadQuestCard(t.Address)?.Quest.Name}»");
            Console.WriteLine($"  {(category is null ? $"{group.Key} — неизвестный номер" : Text(category))}: {group.Count()}"
                              + (colors.Count > 0 ? $" (свой цвет в названии: {string.Join(", ", colors.Take(4))})" : "") + " — " + string.Join(", ", examples));
        }

        reader.Requests.Quests = true;
        var world = reader.Read();
        void List(string title, IEnumerable<QuestInfo>? quests)
        {
            Console.WriteLine(title);
            foreach (var quest in quests ?? [])
                Console.WriteLine($"  {(quest.ParentId == 0 ? "" : "  ")}{quest.Id} «{quest.Name}» — {Text(Named(reader.ReadQuestCard(quest.Id))?.Category)}");
        }
        List("Принятые:", world.Quests);
        List("Доступные (сохранённый список окна, без сданных):", world.AvailableQuests);

        var clients = Notes.Core.Clients.NativeWindows.FindClientProcesses();
        var ids = args.TakeWhile(a => a != "--server").Select(a => int.TryParse(a, out var n) ? n : 0)
            .Where(n => n > 0 && !clients.Contains(n)).ToList();
        var text = string.Join(" ", args.TakeWhile(a => a != "--server").Where(a => !int.TryParse(a, out _)));
        if (text.Length > 0)
            ids.AddRange(templates.Where(t => reader.ReadQuestCard(t.Address)?.Quest.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(t => t.Id).Distinct());
        foreach (var id in ids)
            Console.WriteLine(Named(reader.ReadQuestCard(id)) is { } card
                ? $"{id} «{card.Quest.Name}» — {Text(card.Category)}; в записи: «{game.ReadUnicodeString(reader.QuestTemplateOf(id)!.Value + q.Name, 32)}»"
                : $"{id}: записи нет");
        return 0;
    }
}
