using System;
using System.Diagnostics;
using System.Linq;
using Notes.Core.Control;
using Notes.Core.Logging;
using Newtonsoft.Json.Linq;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Control;

/// <summary>Канал управления окном: настоящий именованный канал внутри процесса тестов (PID — свой).</summary>
[Collection("control-pipe")]
public class ControlPipeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    // Канал создаётся в фоне через пул потоков; в полном прогоне его занимают другие тесты
    public ControlPipeTests() => TestThreads.Enough();
    private static readonly int Pid = Process.GetCurrentProcess().Id;

    private sealed class NoLog : ILogger
    {
        public void Log(LogLevel level, string message)
        {
        }
    }

    [Fact]
    public void Answers_with_result()
    {
        using var server = new ControlServer(Pid, r => new JObject { ["echo"] = r["command"] }, new NoLog());

        var reply = ControlPipe.Send(Pid, new JObject { ["command"] = "status" }, Wait);

        Assert.True(reply.Value<bool>("ok"));
        Assert.Equal("status", (string?)reply["result"]!["echo"]);
    }

    [Fact]
    public void Several_requests_one_after_another()
    {
        var count = 0;
        using var server = new ControlServer(Pid, _ => ++count, new NoLog());

        for (var i = 1; i <= 3; i++)
            Assert.Equal(i, (int)ControlPipe.Send(Pid, new JObject { ["command"] = "x" }, Wait)["result"]!);
    }

    [Fact]
    public void Control_exception_becomes_error_text()
    {
        using var server = new ControlServer(Pid, _ => throw new ControlException("Нет такой вкладки: 7"), new NoLog());

        var reply = ControlPipe.Send(Pid, new JObject { ["command"] = "start" }, Wait);

        Assert.False(reply.Value<bool>("ok"));
        Assert.Equal("Нет такой вкладки: 7", (string?)reply["error"]);
    }

    [Fact]
    public void Long_request_does_not_block_next()
    {
        using var release = new System.Threading.ManualResetEventSlim();
        using var server = new ControlServer(Pid, r =>
        {
            if ((string?)r["command"] == "go")
                release.Wait(Wait);
            return r["command"];
        }, new NoLog());

        var going = System.Threading.Tasks.Task.Run(() => ControlPipe.Send(Pid, new JObject { ["command"] = "go" }, Wait));
        System.Threading.Thread.Sleep(200);
        var status = ControlPipe.Send(Pid, new JObject { ["command"] = "status" }, TimeSpan.FromSeconds(2));
        Assert.False(going.IsCompleted);
        release.Set();

        Assert.Equal("status", (string?)status["result"]);
        Assert.Equal("go", (string?)going.Result["result"]);
    }

    [Fact]
    public void Running_lists_window_while_open()
    {
        using (new ControlServer(Pid, _ => null, new NoLog()))
        {
            // Канал создаётся в фоне — дождаться его появления
            var until = DateTime.UtcNow + Wait;
            while (!ControlPipe.Running().Contains(Pid) && DateTime.UtcNow < until)
                System.Threading.Thread.Sleep(20);
            Assert.Contains(Pid, ControlPipe.Running());
        }

        Assert.DoesNotContain(Pid, ControlPipe.Running());
    }
}
