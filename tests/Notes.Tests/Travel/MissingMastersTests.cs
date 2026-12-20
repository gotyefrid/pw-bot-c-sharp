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
}
