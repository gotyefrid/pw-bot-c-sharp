using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Notes.Core.Calls;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Session;

namespace Notes.Tests.Fakes;

/// <summary>
/// «Клиент игры» в процессе самих тестов: перс в мире, окно изготовления, которого ни разу не открывали (услуги нет, в рецепте мусор),
/// и функция отправки пакета, которая запоминает рецепт. Подключение и вызовы — настоящие, с теми же правами, что у бота: снимок
/// памяти (<see cref="MemoryImage"/>) прав не проверяет.
/// </summary>
internal sealed class OwnClient : IDisposable
{
    // По блоку на объект: база, игра, связь, перс, менеджеры, окна мира, окно изготовления, его имя, код, записанный рецепт
    private const int Block = 0x4000;

    private readonly IntPtr _memory;
    private readonly GameProcess _game;
    private readonly GameCalls _calls;
    private readonly uint _windowRecipe;

    public OwnClient(string server)
    {
        var data = new ProfileCatalog().Load(server).Data;
        _memory = VirtualAlloc(IntPtr.Zero, new IntPtr(10 * Block), 0x3000, 0x40);
        uint At(int n) => unchecked((uint)_memory.ToInt32()) + (uint)(n * Block);
        void Put(uint at, uint value) => Marshal.WriteInt32(new IntPtr(unchecked((int)at)), unchecked((int)value));
        void Bytes(uint at, byte[] bytes) => Marshal.Copy(bytes, 0, new IntPtr(unchecked((int)at)), bytes.Length);

        var (root, game, session, host, managers, inGame, window, name, code) = (At(0), At(1), At(2), At(3), At(4), At(5), At(6), At(7), At(8));
        // Указатель на базу — в конце её блока
        var pointer = root + Block - 4;
        Put(pointer, root);
        Put(root + data.Base.Game, game);
        Put(root + data.Base.Session, session);
        Put(game + data.Host.Struct, host);
        Put(game + data.Ui.Managers, managers);
        Put(managers + data.Ui.Active, 1);
        Put(managers + data.Ui.InGame, inGame);
        Put(inGame + data.Ui.MakeDialog, window);
        Put(window + data.LoginScreen.DialogName, name);
        Bytes(name, Encoding.ASCII.GetBytes("Win_Produce\0"));
        _windowRecipe = window + data.Ui.MakeDialogRecipe;
        Put(_windowRecipe, 0x360034);

        // sendPacket(…, …, данные): mov eax,[esp+0xC]; mov eax,[eax+14] (рецепт в пакете); mov [At(9)],eax; ret 0xC
        byte[] send = [0x8B, 0x44, 0x24, 0x0C, 0x8B, 0x40, 0x0E, 0xA3, .. BitConverter.GetBytes(At(9)), 0xC2, 0x0C, 0x00];
        Bytes(code, send);

        _game = GameProcess.Open(Process.GetCurrentProcess().Id);
        var real = data.Functions[GameFunctions.SendPacket];
        var profile = new ProfileData
        {
            Base = data.Base, Host = data.Host, Ui = data.Ui, LoginScreen = data.LoginScreen, Packets = data.Packets,
            Functions = new()
            {
                [GameFunctions.SendPacket] = new GameFunction
                {
                    Rva = unchecked(code - _game.MainModuleBase), Signature = Signature.Parse(string.Join(" ", send.Select(b => b.ToString("X2")))),
                    Convention = real.Convention, This = real.This, Args = real.Args,
                },
            },
        };
        _calls = GameCalls.Open(_game, new GameRoots(_game, pointer, profile), profile, CallTransport.Thread, out var problem)
                 ?? throw new InvalidOperationException(problem);
    }

    public GameCaller Caller => _calls.Caller;

    /// <summary>Номер рецепта в окне изготовления.</summary>
    public int WindowRecipe => Marshal.ReadInt32(new IntPtr(unchecked((int)_windowRecipe)));

    /// <summary>Рецепт в последнем отправленном пакете.</summary>
    public int SentRecipe => Marshal.ReadInt32(_memory, 9 * Block);

    public void Dispose()
    {
        _calls.Dispose();
        _game.Dispose();
        VirtualFree(_memory, IntPtr.Zero, 0x8000);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, IntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualFree(IntPtr address, IntPtr size, uint type);
}
