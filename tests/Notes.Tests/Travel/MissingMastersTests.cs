using System;
using System.IO;
using Notes.Core.Travel;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Travel;

/// <summary>Мастера, которых у места из файла клиента нет (<see cref="MissingMasters"/>): общий список сервера в файле.</summary>
public sealed class MissingMastersTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0);
    private static readonly Position Place = new(1372.5f, 234.9f, -3003.9f);

    [Fact]
    public void Added_KnownNearItsPlaceOnly_ForgottenAfterKeep()
    {
        var missing = new MissingMasters();
        missing.Add(33198, Place, Now);

        Assert.True(missing.Has(33198, Place with { X = Place.X + 20 }, Now));
        Assert.False(missing.Has(33198, Place with { X = Place.X + 300 }, Now));
        Assert.False(missing.Has(4000, Place, Now));
        Assert.False(missing.Has(33198, Place, Now + MissingMasters.Keep));
    }

    [Fact]
    public void SeenAgain_Removed()
    {
        var missing = new MissingMasters();
        missing.Add(33198, Place, Now);
        missing.Seen(33198, Place with { Y = Place.Y + 10 });
        Assert.False(missing.Has(33198, Place, Now));
    }

    [Fact]
    public void KeptInFile_ReadByNextRun()
    {
        var file = Path.Combine(Path.GetTempPath(), $"missing-masters-{Guid.NewGuid():N}.txt");
        try
        {
            new MissingMasters(file).Add(33198, Place, Now);
            Assert.True(new MissingMasters(file).Has(33198, Place, Now.AddHours(1)));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void TwoCopiesOfBot_NoEntryLost_SeenNotRevived()
    {
        // Две копии бота на один файл: A — 1, B — 2, A — 3 → в файле все три; B вычеркнул 1 — следующая запись A его не вернёт
        var file = Path.Combine(Path.GetTempPath(), $"missing-masters-{Guid.NewGuid():N}.txt");
        try
        {
            var (a, b) = (new MissingMasters(file), new MissingMasters(file));
            a.Add(1, Place, Now);
            b.Add(2, Place, Now);
            a.Add(3, Place, Now);
            var read = new MissingMasters(file);
            Assert.True(read.Has(1, Place, Now) && read.Has(2, Place, Now) && read.Has(3, Place, Now));

            b.Seen(1, Place);
            a.Add(4, Place, Now);
            read = new MissingMasters(file);
            Assert.False(read.Has(1, Place, Now));
            Assert.True(read.Has(2, Place, Now) && read.Has(3, Place, Now) && read.Has(4, Place, Now));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
