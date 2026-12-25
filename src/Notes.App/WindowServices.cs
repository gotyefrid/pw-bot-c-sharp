using System;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Notify;
using Notes.Core.Settings;

namespace Notes.App;

/// <summary>
/// Одно на окно, общее у всех вкладок: общие настройки (settings.json), группы и очереди персонажей (groups.json) и отправка в Telegram.
/// Освобождается окном после того, как закрыты все вкладки.
/// </summary>
public sealed class WindowServices : IDisposable
{
    public WindowServices(string appDirectory)
    {
        AppDirectory = appDirectory;
        Settings = new AppSettings(appDirectory);
        Groups = new GroupBook(new GroupFile(appDirectory));
        // Состав групп — табло сторожей пати (одно на процесс); правка книги доходит до них сразу
        GroupBoard.Shared.SetGroups(Groups.Groups);
        Groups.Changed += () => GroupBoard.Shared.SetGroups(Groups.Groups);
        // После табло: группу распустили — боты узнают об этом раньше, чем пропадёт её очередь
        QuestQueues.Shared.Keep(Groups);
    }

    /// <summary>Папка бота.</summary>
    public string AppDirectory { get; }

    public AppSettings Settings { get; }

    /// <summary>Группы окна: состав, лидеры, «ждать вылетевшего». Правит окно (в своём потоке), строки очереди — и боты; читают все.</summary>
    public GroupBook Groups { get; }

    public TelegramSender Telegram { get; } = new();

    public void Dispose()
    {
        // Боты уже стоят: последняя правка очереди, не записавшаяся из-за занятого файла
        QuestQueues.Shared.Flush();
        Telegram.Dispose();
    }
}
