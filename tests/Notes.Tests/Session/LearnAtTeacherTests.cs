using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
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
}
