using System;
using System.Collections.Generic;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Custom.Jade;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Xunit;

namespace Notes.Tests.Custom.Jade;

/// <summary>
/// Закрытие лавки: пакет 0x24 и Escape в окно игры. Раньше Probe жал Escape сам —
/// теперь это делает JadeRuntime.Close, иначе после закрытия окно Win_PShop2 висело.
/// </summary>
public class JadeRuntimeTests
{
    [Fact]
    public void CloseSendsPacketThenEscape()
    {
        var keys = new RecordingKeys();
        var packets = new List<byte[]>();
        JadeRuntime runtime = Runtime(packet =>
        {
            packets.Add(packet);
            return CallResult.Done;
        }, keys);

        Assert.True(runtime.Close(out string error));

        Assert.Equal("", error);
        Assert.Equal(new byte[] { 0x24, 0x00, 0x13, 0x00, 0x00, 0x00 }, Assert.Single(packets));
        Assert.Equal(0x1B, Assert.Single(keys.Pressed).Key);
    }

    [Fact]
    public void CloseStillPressesEscapeWhenPacketFails()
    {
        var keys = new RecordingKeys();
        JadeRuntime runtime = Runtime(_ => CallResult.Refused("окно игры занято"), keys);

        Assert.False(runtime.Close(out string error));

        Assert.Contains("окно игры занято", error);
        Assert.Single(keys.Pressed);
    }

    [Fact]
    public void CloseReportsFailedEscape()
    {
        var keys = new RecordingKeys { Result = CallResult.Refused("окно не найдено") };
        JadeRuntime runtime = Runtime(_ => CallResult.Done, keys);

        Assert.False(runtime.Close(out string error));

        Assert.Contains("окно не найдено", error);
        Assert.Single(keys.Pressed);
    }

    [Fact]
    public void CloseWithoutKeysSendsOnlyPacket()
    {
        var packets = new List<byte[]>();
        JadeRuntime runtime = Runtime(packet =>
        {
            packets.Add(packet);
            return CallResult.Done;
        }, null);

        Assert.True(runtime.Close(out string error));

        Assert.Equal("", error);
        Assert.Single(packets);
    }

    [Fact]
    public void ReadDialogTakesOptionsFromRawCdLgNpcList()
    {
        const uint pointer = 0x400000;
        const uint root = 0x10000000;
        const uint game = 0x11000000;
        const uint managers = 0x12000000;
        const uint inGame = 0x13000000;
        const uint dialog = 0x14000000;
        const uint list = 0x15000000;
        const uint array = 0x16000000;
        const uint firstText = 0x17000000;
        const uint secondText = 0x17001000;

        ProfileData profile = ProfileCatalog.Default().Load("pwclassic136").Data;
        var memory = new MemoryImage();
        UInt(memory, pointer, root);
        UInt(memory, root + profile.Base.Game, game);
        UInt(memory, game + profile.Ui.Managers, managers);
        UInt(memory, managers + profile.Ui.Active, 1);
        UInt(memory, managers + profile.Ui.InGame, inGame);
        UInt(memory, inGame + profile.Ui.NpcDialog, dialog);
        UInt(memory, dialog + JadeOffsets.Dialog.Visible, 1);
        UInt(memory, dialog + JadeOffsets.Dialog.List, list);
        UInt(memory, list + JadeOffsets.Dialog.ListCount, 2);
        UInt(memory, list + JadeOffsets.Dialog.ListArray, array);
        UInt(memory, array, firstText);
        UInt(memory, array + JadeOffsets.Dialog.ItemSize, secondText);
        Unicode(memory, firstText + JadeOffsets.Dialog.TextSkip, "^ffffffЦенный камень - ^ffffffЛучшая награда");
        Unicode(memory, secondText + JadeOffsets.Dialog.TextSkip, "До встречи");

        var roots = new GameRoots(memory, pointer, profile);
        var runtime = new JadeRuntime(memory, roots, profile, sendPacket: null,
            moduleBase: 0, moduleSize: 0, nowMs: null, keys: null);

        Assert.True(runtime.ReadDialog(out DialogView view, out string error));

        Assert.Equal("", error);
        Assert.True(view.Open);
        Assert.Equal(dialog, view.WindowId);
        Assert.Equal(2, view.Options.Count);
        Assert.Equal(DialogKind.QuestOrReward, view.Options[0].Kind);
        Assert.Equal(DialogKind.Farewell, view.Options[1].Kind);
        Assert.NotEqual(0UL, view.Fingerprint);
    }

    private static void UInt(MemoryImage memory, uint address, uint value)
        => memory.WriteBytes(address, BitConverter.GetBytes(value));

    private static void Unicode(MemoryImage memory, uint address, string text)
        => memory.WriteBytes(address, System.Text.Encoding.Unicode.GetBytes(text + "\0"));

    private static JadeRuntime Runtime(System.Func<byte[], CallResult> send, IGameKeys? keys)
        => new(new MemoryImage(), null!, null!, send, 0, 0, null, keys);

    private sealed class RecordingKeys : IGameKeys
    {
        public List<KeyStroke> Pressed { get; } = new();
        public CallResult Result { get; set; } = CallResult.Done;

        public CallResult Press(KeyStroke key)
        {
            Pressed.Add(key);
            return Result;
        }
    }
}
