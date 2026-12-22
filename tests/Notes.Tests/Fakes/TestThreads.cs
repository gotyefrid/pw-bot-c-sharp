using System;
using System.Threading;

namespace Notes.Tests.Fakes;

/// <summary>
/// Пул потоков для тестов с фоновой работой: в полном прогоне его занимают тесты с ожиданием в потоках пула (Parallel, Task.Run), а
/// .NET Framework добавляет потоки по одному-два в секунду — фоновая задача стартует позже окна ожидания теста.
/// </summary>
internal static class TestThreads
{
    public static void Enough()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(Math.Max(workers, 32), Math.Max(io, 32));
    }
}
