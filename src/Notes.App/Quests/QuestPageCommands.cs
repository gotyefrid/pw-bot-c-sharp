using System.Linq;
using Newtonsoft.Json.Linq;
using Notes.Core.Brain;
using Notes.Core.Control;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.App.Quests;

/// <summary>
/// Команды страницы заданий (кнопки у заданий): выполняются в потоке окна, как нажатия в нём самом. Разбор и правила — в
/// <see cref="QuestRules"/>; здесь — задание по номеру из последнего снимка, правка настроек вкладки и запись в лог окна.
/// </summary>
internal static class QuestPageCommands
{
    public static QuestPageReply Run(CharacterTab tab, JObject command)
    {
        try
        {
            return ControlCommands.OnUi(() =>
            {
                // Ошибку команды (нет такого задания, служебное без названия) ловим здесь: она — «не так», а не «окно занято»
                try
                {
                    var world = tab.Connection?.LastWorld;
                    var result = QuestCommand.Run(command, tab.Settings.Quests, tab.QuestOrders, id => Find(world, id));
                    if (result.SettingsChanged)
                        tab.SettingsChangedOutside();
                    tab.WindowLog.Info($"Страница заданий: {result.Done}");
                    return new QuestPageReply(200, result.Done ?? "");
                }
                catch (ControlException e)
                {
                    return new QuestPageReply(400, e.Message);
                }
            });
        }
        catch (ControlException e)
        {
            return new QuestPageReply(503, e.Message);
        }
    }

    // Задание по номеру: журнал, «Доступные» и кандидаты (те, что игра не даёт сейчас, но на странице они есть)
    private static QuestInfo? Find(WorldState? world, int id)
        => world is null ? null
            : (world.Quests ?? []).Concat(world.AvailableQuests ?? []).Concat(world.QuestCandidates ?? []).FirstOrDefault(q => q.Id == id);
}
