using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Notes.Core.Clients;
using Notes.Core.Logging;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Xunit;

namespace Notes.Tests.Clients;

public class ClientPatcherTests
{
    // Мини-PE с теми же частями, что клиент Comeback: .text (правки), .mgbase (заголовок контрольной суммы 0x24 +
    // digest 0x20 + пустая зона стабов), .reloc. Движку нужны только заголовки секций, содержимое произвольное.
    private const int TextRaw = 0x200, TextLen = 0x40;
    private const int MgRaw = 0x400, MgLen = 0x200;
    private const int RelocRaw = 0x600, RelocLen = 0x20;

    // ── Сборка изменённого файла: чистое преобразование, без диска ───────────

    [Fact]
    public void BuildAppliesEditsAndRecomputesDigest()
    {
        var (file, recipe, expected) = BuildClient();

        Assert.Equal(expected, ClientPatcher.Build(file, recipe));
    }

    [Fact]
    public void BuildRefusesUnknownBuild()
    {
        var (file, recipe, _) = BuildClient();
        file[TextRaw + 5] ^= 0xFF; // другой билд: байты правок на месте, sha другой

        var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.Build(file, recipe));
        Assert.Contains("не тот билд", e.Message);
    }

    [Fact]
    public void BuildRefusesWrongExpectedBytes()
    {
        var (file, recipe, _) = BuildClient();
        file[0x202] = 0xEE; // байты под правкой не те — след чужой сборки
        Digest(file).CopyTo(file, MgRaw + 0x24); // у чужого билда своя самосогласованная сумма
        var pinned = new ClientPatchRecipe { OriginalSha256 = Sha(file), PatchedSha256 = recipe.PatchedSha256, Edits = recipe.Edits, Digest = recipe.Digest };

        var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.Build(file, pinned));
        Assert.Contains("не те байты", e.Message);
    }

    [Fact]
    public void BuildRefusesWrongDigestFormula()
    {
        var (file, recipe, _) = BuildClient();
        // sha оригинала верный, а формула суммы неверна (хэшируется не та секция)
        var wrong = new ClientPatchRecipe
        {
            OriginalSha256 = Sha(file),
            PatchedSha256 = recipe.PatchedSha256,
            Edits = recipe.Edits,
            Digest = new ImageDigest { Section = ".mgbase", HeaderLength = 0x24, DigestOffset = 0x24, DigestLength = 0x20, HashSections = [".reloc"] },
        };

        var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.Build(file, wrong));
        Assert.Contains("не сходится", e.Message);
    }

    [Fact]
    public void BuildRefusesWhenResultShaMismatches()
    {
        var (file, recipe, _) = BuildClient();
        var broken = new ClientPatchRecipe { OriginalSha256 = recipe.OriginalSha256, PatchedSha256 = new string('0', 64), Edits = recipe.Edits, Digest = recipe.Digest };

        var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.Build(file, broken));
        Assert.Contains("не совпал с эталонным sha256", e.Message);
    }

    [Fact]
    public void BuildWithoutDigestJustChecksEdits()
    {
        // Клиент без контрольной суммы образа: правки применяются как есть, поле суммы в файле не пересчитывается
        var (file, recipe, expected) = BuildClient();

        // Ожидание: правки применены, но поле суммы осталось от исходника (его без digest никто не трогает)
        var noDigestExpected = (byte[])expected.Clone();
        Digest(file).CopyTo(noDigestExpected, MgRaw + 0x24);
        var noDigest = new ClientPatchRecipe { OriginalSha256 = recipe.OriginalSha256, PatchedSha256 = Sha(noDigestExpected), Edits = recipe.Edits };

        Assert.Equal(noDigestExpected, ClientPatcher.Build(file, noDigest));
    }

    // ── Файл: правка, бэкап, откат ────────────────────────────────────────────

    [Fact]
    public void PatchFileWritesBackupAndRestores()
    {
        var (file, recipe, expected) = BuildClient();
        var path = Write(file);
        try
        {
            Assert.Equal(ClientPatchResult.Patched, ClientPatcher.PatchFile(path, recipe, NullLogger.Instance));
            Assert.Equal(expected, File.ReadAllBytes(path));
            Assert.True(File.Exists(ClientPatcher.BackupPath(path)));
            Assert.Equal(file, File.ReadAllBytes(ClientPatcher.BackupPath(path)));
            Assert.Equal(ClientPatchState.Patched, ClientPatcher.Check(path, recipe));

            // Второй раз — не ошибка, а «уже стоит»
            Assert.Equal(ClientPatchResult.AlreadyPatched, ClientPatcher.PatchFile(path, recipe, NullLogger.Instance));

            ClientPatcher.Restore(path, recipe, NullLogger.Instance);
            Assert.Equal(file, File.ReadAllBytes(path));
            Assert.Equal(ClientPatchState.Original, ClientPatcher.Check(path, recipe));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void PatchFileSetsAsideBackupOfPreviousBuild()
    {
        var (file, recipe, expected) = BuildClient();

        // Игра обновилась: exe — оригинал нового билда (как в профиле), а .orig остался от прежней сборки
        var stale = (byte[])file.Clone();
        stale[TextRaw + 0x20] ^= 0xFF;
        var path = Write(file);
        File.WriteAllBytes(ClientPatcher.BackupPath(path), stale);
        var stalePath = ClientPatcher.OldBuildBackupPath(path, Sha(stale));
        try
        {
            Assert.Equal(ClientPatchResult.Patched, ClientPatcher.PatchFile(path, recipe, NullLogger.Instance));

            // Правки встали, свежий бэкап — оригинал этого билда, прежний не пропал, а лежит под именем с отпечатком
            Assert.Equal(expected, File.ReadAllBytes(path));
            Assert.Equal(file, File.ReadAllBytes(ClientPatcher.BackupPath(path)));
            Assert.Equal(stale, File.ReadAllBytes(stalePath));

            // Откат возвращает именно наш оригинал, а не прежний билд
            ClientPatcher.Restore(path, recipe, NullLogger.Instance);
            Assert.Equal(file, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(stalePath);
            Cleanup(path);
        }
    }

    // ── Правки прежней версии бота: узнаём и пересобираем ───────────────────

    /// <summary>
    /// На диске правки прежнего рецепта (другая версия бота, например до смены фильтра окон): файл не совпадает
    /// ни с исходником, ни с эталоном — бот узнаёт его по supersededSha256 и пересобирает из .orig.
    /// </summary>
    [Fact]
    public void PatchFileRebuildsOutdatedPatchFromBackup()
    {
        var (file, recipe, expected) = BuildClient();

        // Прежняя сборка: та же правка .text, но в .mgbase+0x48 другой стаб — так выглядел прошлый рецепт бота
        var old = (byte[])file.Clone();
        old[0x202] = 0xCC;
        old[0x203] = 0xDD;
        for (var i = 0; i < 8; i++)
            old[MgRaw + 0x48 + i] = 0x91;
        Digest(old).CopyTo(old, MgRaw + 0x24);

        var current = new ClientPatchRecipe
        {
            OriginalSha256 = recipe.OriginalSha256,
            PatchedSha256 = recipe.PatchedSha256,
            SupersededSha256 = [Sha(old)],
            Edits = recipe.Edits,
            Digest = recipe.Digest,
        };

        var path = Write(old);
        File.WriteAllBytes(ClientPatcher.BackupPath(path), file);
        try
        {
            Assert.Equal(ClientPatchState.Outdated, ClientPatcher.Check(path, current));

            Assert.Equal(ClientPatchResult.Patched, ClientPatcher.PatchFile(path, current, NullLogger.Instance));
            Assert.Equal(expected, File.ReadAllBytes(path));
            Assert.Equal(ClientPatchState.Patched, ClientPatcher.Check(path, current));

            // Повторный «Пропатчить» ничего не делает, оригинал в .orig не потерян
            Assert.Equal(ClientPatchResult.AlreadyPatched, ClientPatcher.PatchFile(path, current, NullLogger.Instance));
            Assert.Equal(file, File.ReadAllBytes(ClientPatcher.BackupPath(path)));
        }
        finally
        {
            Cleanup(path);
        }
    }

    /// <summary>Устаревшие правки без подходящего .orig пересобрать не из чего — понятная ошибка, файл не тронут.</summary>
    [Fact]
    public void PatchFileRefusesOutdatedPatchWithoutOriginal()
    {
        var (file, recipe, _) = BuildClient();
        var old = (byte[])file.Clone();
        old[0x202] = 0xCC;
        old[0x203] = 0xDD;
        Digest(old).CopyTo(old, MgRaw + 0x24);
        var current = new ClientPatchRecipe
        {
            OriginalSha256 = recipe.OriginalSha256,
            PatchedSha256 = recipe.PatchedSha256,
            SupersededSha256 = [Sha(old)],
            Edits = recipe.Edits,
            Digest = recipe.Digest,
        };

        var path = Write(old);
        try
        {
            var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.PatchFile(path, current, NullLogger.Instance));
            Assert.Contains("оригинала рядом нет", e.Message);
            Assert.Equal(old, File.ReadAllBytes(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    /// <summary>Откат снимает и устаревшие правки: оригинал тот же, что вернул бы прошлый рецепт.</summary>
    [Fact]
    public void RestoreRollsBackOutdatedPatch()
    {
        var (file, recipe, _) = BuildClient();
        var old = (byte[])file.Clone();
        old[0x202] = 0xCC;
        old[0x203] = 0xDD;
        Digest(old).CopyTo(old, MgRaw + 0x24);
        var current = new ClientPatchRecipe
        {
            OriginalSha256 = recipe.OriginalSha256,
            PatchedSha256 = recipe.PatchedSha256,
            SupersededSha256 = [Sha(old)],
            Edits = recipe.Edits,
            Digest = recipe.Digest,
        };

        var path = Write(old);
        File.WriteAllBytes(ClientPatcher.BackupPath(path), file);
        try
        {
            ClientPatcher.Restore(path, current, NullLogger.Instance);
            Assert.Equal(file, File.ReadAllBytes(path));
            Assert.Equal(ClientPatchState.Original, ClientPatcher.Check(path, current));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void PatchFileRefusesWhenFileIsBusy()
    {
        var (file, recipe, _) = BuildClient();
        var path = Write(file);
        try
        {
            // Читать можно, писать нет — как будто клиент запущен и держит exe
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.PatchFile(path, recipe, NullLogger.Instance));
                Assert.Contains("Не удалось записать", e.Message);
            }

            Assert.Equal(file, File.ReadAllBytes(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void RestoreChecksCurrentFileBeforeOverwritingIt()
    {
        var (file, recipe, _) = BuildClient();
        var path = Write(file);
        try
        {
            ClientPatcher.PatchFile(path, recipe, NullLogger.Instance);

            // Клиент обновился поверх наших правок — старый оригинал поверх нового билда не кладём
            var updated = (byte[])file.Clone();
            updated[TextRaw + 9] ^= 0xFF;
            updated[MgRaw + 0x60] ^= 0xFF;
            File.WriteAllBytes(path, updated);
            var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.Restore(path, recipe, NullLogger.Instance));
            Assert.Contains("не наши правки", e.Message);
            Assert.Equal(updated, File.ReadAllBytes(path));

            // Уже исходный — откатывать нечего
            File.WriteAllBytes(path, file);
            Assert.Throws<ClientPatchException>(() => ClientPatcher.Restore(path, recipe, NullLogger.Instance));

            // Файл удалили — оригинал возвращается из бэкапа
            File.Delete(path);
            ClientPatcher.Restore(path, recipe, NullLogger.Instance);
            Assert.Equal(file, File.ReadAllBytes(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void CheckTellsStatesApart()
    {
        var (file, recipe, _) = BuildClient();
        var path = Write(file);
        try
        {
            Assert.Equal(ClientPatchState.Missing, ClientPatcher.Check(null, recipe));
            Assert.Equal(ClientPatchState.Missing, ClientPatcher.Check(Path.Combine(path, "нет такого.exe"), recipe));
            Assert.Equal(ClientPatchState.Original, ClientPatcher.Check(path, recipe));

            ClientPatcher.PatchFile(path, recipe, NullLogger.Instance);
            Assert.Equal(ClientPatchState.Patched, ClientPatcher.Check(path, recipe));

            var updated = (byte[])file.Clone();
            updated[TextRaw + 3] ^= 0xFF;
            File.WriteAllBytes(path, updated);
            Assert.Equal(ClientPatchState.Unknown, ClientPatcher.Check(path, recipe));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void CheckTellsUnreadableFromUnknownBuild()
    {
        var (file, recipe, _) = BuildClient();
        var path = Write(file);
        try
        {
            ClientPatcher.PatchFile(path, recipe, NullLogger.Instance); // бэкап есть — откату есть из чего

            // Файл держат без общего доступа — не прочитали, это не «другой билд»
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(ClientPatchState.Unreadable, ClientPatcher.Check(path, recipe));
                var e = Assert.Throws<ClientPatchException>(() => ClientPatcher.Restore(path, recipe, NullLogger.Instance));
                Assert.Contains("не читается", e.Message);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void CheckReadsFileHeldOpenForWriting()
    {
        var (file, recipe, _) = BuildClient();
        var path = Write(file);
        try
        {
            // Файл держит открытой другая копия бота — чтение всё равно работает (FileShare.ReadWrite, правило проекта)
            using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                Assert.Equal(ClientPatchState.Original, ClientPatcher.Check(path, recipe));
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    // ── Профиль ──────────────────────────────────────────────────────────────

    [Fact]
    public void ComebackProfilesCarryRecipeClassicDoesNot()
    {
        var catalog = new ProfileCatalog();

        // Что именно в рецептах — проверяют сквозные тесты ниже; здесь только проводка профилей
        Assert.NotNull(catalog.Load("comeback146").Data.Patch);
        Assert.NotNull(catalog.Load("comeback136").Data.Patch);
        Assert.Null(catalog.Load("pwclassic136").Data.Patch);
    }

    /// <summary>
    /// Сквозная проверка на настоящем клиенте: патчер из вшитого профиля строит ровно эталонную сборку.
    /// Запускается, только если задана папка element клиента (переменная окружения); на машинах без папки
    /// пропускается.
    /// </summary>
    [Fact]
    public void Comeback146RecipeBuildsReferencePatch()
    {
        Assert.Equal(ClientPatchState.Patched, BuildFromProfile("comeback146", "NOTES_COMEBACK146_DIR"));
    }

    /// <summary>То же для Comeback 1.3.6 — эталон из профиля.</summary>
    [Fact]
    public void Comeback136RecipeBuildsReferencePatch()
    {
        Assert.Equal(ClientPatchState.Patched, BuildFromProfile("comeback136", "NOTES_COMEBACK136_DIR"));
    }

    /// <summary>
    /// Переходы рецепта — обычные rel32 от места правки, а не от «базы − 0x400000»: каждый хук обязан вести
    /// внутрь своего блока кода. Там же проверяется возврат из лога и адрес стоп-листа (фильтр считает его
    /// от edx = база − 0x400000). Так ловится ошибка, которую не видит сверка sha: сборка сходится сама с собой,
    /// но прыгает в середину .text.
    /// </summary>
    [Theory]
    [InlineData("comeback146", "NOTES_COMEBACK146_DIR")]
    [InlineData("comeback136", "NOTES_COMEBACK136_DIR")]
    public void PatchJumpsLeadToRecipeCode(string profileId, string envVariable)
    {
        var directory = Environment.GetEnvironmentVariable(envVariable) ?? "";
        var recipe = new ProfileCatalog().Load(profileId).Data.Patch!;
        var source = new[] { "ElementClient.exe", "ElementClient.exe.orig" }
            .Select(name => Path.Combine(directory, name))
            .Where(File.Exists)
            .FirstOrDefault(path => Same(Sha(File.ReadAllBytes(path)), recipe.OriginalSha256));
        Assert.SkipUnless(source is not null, $"Не задана {envVariable} с оригиналом клиента этого билда");

        var patched = ClientPatcher.Build(File.ReadAllBytes(source!), recipe);
        var sections = PeHeaders.Sections((offset, count) => Slice(patched, (int)offset, count));

        uint Rva(uint fileOffset)
        {
            foreach (var section in sections)
                if (fileOffset >= section.RawOffset && fileOffset < section.RawOffset + section.RawSize)
                    return section.VirtualAddress + (fileOffset - section.RawOffset);
            throw new InvalidOperationException($"Смещение 0x{fileOffset:X} вне секций");
        }

        bool Executable(uint rva)
        {
            foreach (var section in sections)
                if (rva >= section.VirtualAddress && rva < section.VirtualAddress + Math.Max(section.VirtualSize, section.RawSize))
                    return (section.Characteristics & 0x20000000) != 0; // IMAGE_SCN_MEM_EXECUTE
            return false;
        }

        var codeBlobs = recipe.Edits
            .Where(e => e.New.Length >= 64 && Executable(Rva(e.Offset)) && (e.New[0] is 0x55 or 0x60 or 0xE9 or 0xFF))
            .Select(e => (FileOffset: e.Offset, Start: Rva(e.Offset), End: Rva(e.Offset) + (uint)e.New.Length, e.New))
            .ToList();
        Assert.NotEmpty(codeBlobs);

        var hooks = recipe.Edits
            .Where(e => e.New.Length >= 5 && e.New[0] == 0xE9 &&
                        e.Expected.Length >= 3 && e.Expected[0] == 0x55 && e.Expected[1] == 0x8B && e.Expected[2] == 0xEC)
            .ToList();
        Assert.NotEmpty(hooks);

        foreach (var hook in hooks)
        {
            var target = Rva(hook.Offset) + 5 + (uint)BitConverter.ToInt32(hook.New, 1);
            Assert.Contains(codeBlobs, blob => target >= blob.Start && target < blob.End);
        }

        foreach (var blob in codeBlobs)
        {
            for (var i = 0; i + 10 <= blob.New.Length; i++)
            {
                // Вставка лога восстанавливает пролог функции и сразу прыгает обратно на его 5-й байт.
                if (blob.New[i] != 0x55 || blob.New[i + 1] != 0x8B || blob.New[i + 2] != 0xEC ||
                    blob.New[i + 3] != 0x6A || blob.New[i + 4] != 0xFF || blob.New[i + 5] != 0xE9)
                    continue;

                var target = blob.Start + (uint)i + 10 + (uint)BitConverter.ToInt32(blob.New, i + 6);
                Assert.Contains(hooks, hook => Rva(hook.Offset) + 5 == target);
            }
        }

        var stopList = recipe.Edits.First(e => e.Expected.Length > 100 && e.Expected.All(x => x == 0) &&
                                               codeBlobs.All(blob => blob.FileOffset != e.Offset));
        var stopRva = Rva(stopList.Offset);
        var stopPointerFound = false;
        foreach (var blob in codeBlobs)
        {
            for (var i = 0; i + 6 <= blob.New.Length; i++)
            {
                if (blob.New[i] != 0x81 || blob.New[i + 1] != 0xC7) // add edi, imm32
                    continue;

                // edi = база − 0x400000, поэтому imm32 − 0x400000 — это RVA стоп-листа.
                Assert.Equal(stopRva, BitConverter.ToUInt32(blob.New, i + 2) - 0x400000);
                stopPointerFound = true;
            }
        }
        Assert.True(stopPointerFound, "В коде фильтра не найден указатель на стоп-лист");
    }

    /// <summary>
    /// Копирует оригинал клиента из папки element (по переменной окружения) в темп, применяет рецепт из профиля и
    /// проверяет статус. Источник — тот из двух файлов, что совпадает с <c>originalSha256</c> рецепта: exe бывает
    /// уже пропатчен, а .orig после обновления игры — от прежнего билда. Без переменной тест пропускается.
    /// </summary>
    private static ClientPatchState BuildFromProfile(string profileId, string envVariable)
    {
        var directory = Environment.GetEnvironmentVariable(envVariable) ?? "";
        var recipe = new ProfileCatalog().Load(profileId).Data.Patch!;

        var source = new[] { "ElementClient.exe", "ElementClient.exe.orig" }
            .Select(name => Path.Combine(directory, name))
            .Where(File.Exists)
            .FirstOrDefault(path => Same(Sha(File.ReadAllBytes(path)), recipe.OriginalSha256));
        Assert.SkipUnless(source is not null, $"Не задана {envVariable} с оригиналом клиента этого билда");

        var path = Write(File.ReadAllBytes(source!));
        try
        {
            ClientPatcher.PatchFile(path, recipe, NullLogger.Instance);
            return ClientPatcher.Check(path, recipe);
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ── Синтетический клиент ────────────────────────────────────────────────

    /// <summary>
    /// Мини-PE с тремя секциями, правильной контрольной суммой и рецептом на две правки. Третий элемент —
    /// ожидаемый файл после правок.
    /// </summary>
    private static (byte[] File, ClientPatchRecipe Recipe, byte[] Expected) BuildClient()
    {
        var file = new byte[0x640];
        file[0] = 0x4D;
        file[1] = 0x5A;
        Put32(file, 0x3C, 0x40);                                    // e_lfanew
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(file, 0x40);
        Put16(file, 0x46, 3);                                       // NumberOfSections
        Put16(file, 0x54, 0xE0);                                    // SizeOfOptionalHeader
        PutSection(file, 0x138, ".text", TextLen, TextRaw);
        PutSection(file, 0x160, ".mgbase", MgLen, MgRaw);
        PutSection(file, 0x188, ".reloc", RelocLen, RelocRaw);

        for (var i = 0; i < TextLen; i++)
            file[TextRaw + i] = (byte)(i % 251);
        for (var i = 0; i < 0x24; i++)
            file[MgRaw + i] = 0x11;
        for (var i = 0; i < RelocLen; i++)
            file[RelocRaw + i] = 0x33;
        file[0x202] = 0xAA;                                         // маркер под правку .text
        file[0x203] = 0xBB;
        // зона стаба .mgbase+0x48 — нули, как в настоящем клиенте

        Digest(file).CopyTo(file, MgRaw + 0x24);                    // контрольная сумма исходника стоит в файле

        // Ожидание — руками: правки и пересчёт суммы
        var expected = (byte[])file.Clone();
        expected[0x202] = 0xCC;
        expected[0x203] = 0xDD;
        for (var i = 0; i < 8; i++)
            expected[MgRaw + 0x48 + i] = 0x90;
        Digest(expected).CopyTo(expected, MgRaw + 0x24);

        var recipe = new ClientPatchRecipe
        {
            OriginalSha256 = Sha(file),
            PatchedSha256 = Sha(expected),
            Edits =
            [
                new() { Offset = 0x202, Expected = [0xAA, 0xBB], New = [0xCC, 0xDD], Note = "правка .text" },
                new() { Offset = (uint)(MgRaw + 0x48), Expected = new byte[8], New = Bytes(0x90, 8), Note = "стаб" },
            ],
            Digest = new ImageDigest { Section = ".mgbase", HeaderLength = 0x24, DigestOffset = 0x24, DigestLength = 0x20, HashSections = [".text", ".reloc"] },
        };

        return (file, recipe, expected);
    }

    /// <summary>Формула контрольной суммы из кусков файла — независимо от движка.</summary>
    private static byte[] Digest(byte[] file)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(Slice(file, MgRaw, 0x24).Concat(Slice(file, TextRaw, TextLen)).Concat(Slice(file, RelocRaw, RelocLen)).ToArray());
    }

    private static byte[] Bytes(byte value, int count)
    {
        var bytes = new byte[count];
        for (var i = 0; i < count; i++)
            bytes[i] = value;
        return bytes;
    }

    private static byte[] Slice(byte[] file, int at, int length)
    {
        var part = new byte[length];
        Array.Copy(file, at, part, 0, length);
        return part;
    }

    private static void PutSection(byte[] file, int header, string name, int size, int raw)
    {
        Encoding.ASCII.GetBytes(name).CopyTo(file, header);
        Put32(file, header + 8, size);                              // VirtualSize
        Put32(file, header + 12, 0x1000);                           // VirtualAddress
        Put32(file, header + 16, size);                             // SizeOfRawData
        Put32(file, header + 20, raw);                              // PointerToRawData
    }

    private static void Put32(byte[] file, int at, int value)
    {
        file[at] = (byte)value;
        file[at + 1] = (byte)(value >> 8);
        file[at + 2] = (byte)(value >> 16);
        file[at + 3] = (byte)(value >> 24);
    }

    private static void Put16(byte[] file, int at, int value)
    {
        file[at] = (byte)value;
        file[at + 1] = (byte)(value >> 8);
    }

    private static string Sha(byte[] data)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(data);
        var text = new StringBuilder(hash.Length * 2);
        foreach (var b in hash)
            text.Append(b.ToString("x2"));
        return text.ToString();
    }

    private static string Write(byte[] data)
    {
        var path = Path.Combine(Path.GetTempPath(), "notes-patcher-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static void Cleanup(string path)
    {
        File.Delete(path);
        File.Delete(ClientPatcher.BackupPath(path));
        File.Delete(ClientPatcher.BackupPath(path) + ".tmp");
        File.Delete(path + ".patch.tmp");

        // Отложенные бэкапы прежних билдов (имя содержит отпечаток файла)
        var directory = Path.GetDirectoryName(path)!;
        foreach (var stale in Directory.GetFiles(directory, Path.GetFileName(path) + ".*.orig"))
            File.Delete(stale);
    }
}
