using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Notes.Core.Brain;
using Notes.Core.Brain.Group;
using Notes.Core.Calls;
using Notes.Core.GameFiles;
using Notes.Core.Session;
using Notes.Core.Settings;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Session;

/// <summary>
/// Весь путь учёбы через настоящее подключение: память клиента → снимок → справочник учителей → мозг → «привет» и пакеты «выучить».
/// </summary>
public class LearnAtTeacherTests
{
    // Учитель из справочника мест, вшитого в бота (файлов игры у процесса тестов нет)
    private const int Teacher = 2240;

    [Theory]
    [InlineData("pwclassic136")]
    [InlineData("comeback136")]
    public void Bot_finds_teacher_and_learns_everything_in_one_talk(string server)
    {
        using var client = new TeacherClient(server, Teacher);
        client.Place(client.Connection.Guide.Everywhere(Teacher).First(m => m.Map == GameMaps.WorldId).Points[0]);
        client.Connection.Start();
        var settings = new BotSettings();
        settings.Develop.AutoSkills = true;

        Assert.Equal(StartStatus.Started, client.Connection.StartBot(BotMode.FarmMobs, settings, 0, CallTransport.Thread).Status);

        var clock = Stopwatch.StartNew();
        while (!client.Asked.Contains("закрыть") && clock.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Sleep(50);
        // Первый скилл нужен второму; третьему (NotTaught) не учит никто
        Assert.True(new[] { "привет", $"учить {TeacherClient.First}", $"учить {TeacherClient.Second}", "закрыть" }.SequenceEqual(client.Asked),
            string.Join("; ", client.Asked) + "\n" + string.Join("\n", client.Log.Snapshot().Select(e => $"{e.Level} {e.Message}")));
    }

    // Двое в группе, «Выполнение квестов»: поход объявляет общее табло, учатся оба, группа заканчивает поход вместе.
    // Номер группы у каждого сервера свой: табло одно на процесс, и «стоп» первой группы (очередь пуста) остановил бы вторую
    [Theory]
    [InlineData("pwclassic136", "7001")]
    [InlineData("comeback136", "7002")]
    public void Group_of_two_learns_together(string server, string group)
    {
        string[] nicks = ["Первый" + server, "Второй" + server];
        using var first = new TeacherClient(server, Teacher, nicks[0]);
        using var second = new TeacherClient(server, Teacher, nicks[1]);
        GroupBoard.Shared.SetGroups([new GroupInfo { Id = int.Parse(group), Server = server, Members = [.. nicks], WaitMinutes = 10 }]);
        try
        {
            var settings = new BotSettings();
            settings.Develop.AutoSkills = true;
            (settings.Potions.UseHp, settings.Potions.UseMp) = (false, false);
            foreach (var client in new[] { first, second })
            {
                client.Place(client.Connection.Guide.Everywhere(Teacher).First(m => m.Map == GameMaps.WorldId).Points[0]);
                client.Connection.Start();
                Assert.Equal(StartStatus.Started, client.Connection.StartBot(BotMode.LevelUp, settings, 0, CallTransport.Thread, queue: _ => new QuestQueue()).Status);
            }

            var clock = Stopwatch.StartNew();
            while (!(first.Asked.Contains("закрыть") && second.Asked.Contains("закрыть")) && clock.Elapsed < TimeSpan.FromSeconds(40))
                Thread.Sleep(50);
            foreach (var client in new[] { first, second })
            {
                var log = string.Join("\n", client.Log.Snapshot().Select(e => $"{e.Level} {e.Message}"));
                Assert.True(new[] { "привет", $"учить {TeacherClient.First}", $"учить {TeacherClient.Second}", "закрыть" }.SequenceEqual(client.Asked),
                    string.Join("; ", client.Asked) + "\n" + log);
                Assert.True(log.Contains($"Группа {group}: учёба — город, где Наставник"), log);
            }
        }
        finally
        {
            GroupBoard.Shared.SetGroups([]);
        }
    }
}
